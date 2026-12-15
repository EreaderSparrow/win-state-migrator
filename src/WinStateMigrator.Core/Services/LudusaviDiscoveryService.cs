using System.Text.RegularExpressions;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// High-performance Ludusavi / PCGamingWiki manifest scanner.
/// Uses an O(roots) static-prefix index so scanning 20,000+ games checks only top-level
/// folders that actually exist on disk (~7 directory enumerations instead of 50,000 syscalls).
/// Performs exact segment-by-segment wildcard expansion and protects shared Windows containers
/// (e.g. %LOCALAPPDATA%\Packages, %DOCUMENTS%\My Games) from ever being swept wholesale.
/// Also supports per-folder .ludusavi.yaml secondary manifests.
/// </summary>
public sealed class LudusaviDiscoveryService
{
    public const long DefaultMaxLudusaviFileBytes = 512L * 1024 * 1024; // 512 MB per save file
    public const int DefaultMaxFilesPerGame = 25_000; // Covers Project Zomboid / Minecraft chunk saves
    public const long DefaultMaxBytesPerGame = 4L * 1024 * 1024 * 1024; // 4 GB safety ceiling per game

    private static readonly (string LudusaviToken, string AppToken)[] TokenMappings =
    [
        ("<winLocalAppDataLow>", "%LOCALLOW%"),
        ("<winLocalAppData>", "%LOCALAPPDATA%"),
        ("<winAppData>", "%APPDATA%"),
        ("<winDocuments>", "%DOCUMENTS%"),
        ("<winPublic>", "%PUBLIC%"),
        ("<winProgramData>", "%PROGRAMDATA%"),
        ("<home>", "%USERPROFILE%")
    ];

    private readonly PathTokenizer _tokenizer;
    private readonly string _osUserName;
    private readonly string? _sourceContextId;
    private readonly string? _sourceTagSuffix;

    public LudusaviDiscoveryService(
        PathTokenizer tokenizer,
        string? osUserName = null,
        string? sourceContextId = null,
        string? sourceTagSuffix = null)
    {
        _tokenizer = tokenizer;
        _osUserName = !string.IsNullOrWhiteSpace(osUserName)
            ? osUserName
            : (tokenizer.TryDetokenize("%USERPROFILE%", out var profilePath) && !string.IsNullOrWhiteSpace(profilePath)
                ? Path.GetFileName(profilePath)
                : Environment.UserName);
        _sourceContextId = sourceContextId;
        _sourceTagSuffix = sourceTagSuffix;
    }

    public void ScanManifestGames(
        LudusaviManifestDatabase manifest,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken,
        List<AuditLogEntry>? warnings = null)
    {
        if (!manifest.IsLoaded)
        {
            return;
        }

        statusProgress?.Report($"Indexing {manifest.Games.Count:N0} Ludusavi / PCGamingWiki game entries...");

        var maxFilesPerGame = options.MaxFilesPerGame > 0 ? options.MaxFilesPerGame : DefaultMaxFilesPerGame;
        var maxFileBytes = options.MaxGameSaveFileBytes > 0 ? options.MaxGameSaveFileBytes : DefaultMaxLudusaviFileBytes;
        var protectedSharedRoots = _tokenizer.BuildProtectedSharedRoots();

        // 1. Enumerate top-level entries for each physical root ONCE (O(roots) syscalls)
        var existingTopEntriesByRoot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, appToken) in TokenMappings)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_tokenizer.TryDetokenize(appToken, out var resolvedRoot) && Directory.Exists(resolvedRoot))
            {
                try
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(resolvedRoot, "*", new EnumerationOptions { IgnoreInaccessible = true }))
                    {
                        var name = Path.GetFileName(entry);
                        if (!string.IsNullOrEmpty(name))
                        {
                            set.Add(name);
                        }
                    }
                }
                catch
                {
                    // Ignore inaccessible root
                }
            }
            existingTopEntriesByRoot[appToken] = set;
        }

        // 2. Build static-prefix index: (AppToken, FirstStaticSegment) -> games
        var candidateGames = new HashSet<LudusaviGameEntry>();
        foreach (var game in manifest.Games)
        {
            foreach (var rule in game.WindowsFiles)
            {
                if (TryResolveStaticPrefix(rule.RawPath, out var appToken, out var firstSegment))
                {
                    if (existingTopEntriesByRoot.TryGetValue(appToken, out var topEntries) &&
                        topEntries.Contains(firstSegment))
                    {
                        candidateGames.Add(game);
                        break;
                    }
                }
            }
        }

        if (candidateGames.Count == 0)
        {
            return;
        }

        statusProgress?.Report($"Inspecting {candidateGames.Count:N0} matched PCGamingWiki game save locations...");

        // Cache child directory listings per container (e.g. %LOCALAPPDATA%\Packages, %DOCUMENTS%\My Games)
        // so hundreds of UWP / My Games rules match in memory instead of re-enumerating NTFS.
        var subDirCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var fileCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in candidateGames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var baseSigId = $"ludusavi:{SanitizeId(game.Name)}";
            var itemId = string.IsNullOrWhiteSpace(_sourceContextId) ? baseSigId : $"{_sourceContextId}:{baseSigId}";
            var discoveredFiles = new List<DiscoveredFileEntry>();
            long totalBytes = 0;
            var displayTokenPath = string.Empty;
            var hitFileCountCap = false;
            var hitByteCap = false;
            var skippedOversizedFiles = 0;

            foreach (var rule in game.WindowsFiles)
            {
                var expandedTargets = ExpandWindowsRulePaths(rule.RawPath, subDirCache, fileCache);
                foreach (var target in expandedTargets)
                {
                    if (discoveredFiles.Count >= maxFilesPerGame)
                    {
                        hitFileCountCap = true;
                        break;
                    }

                    if (totalBytes >= DefaultMaxBytesPerGame)
                    {
                        hitByteCap = true;
                        break;
                    }

                    if (target.IsFile)
                    {
                        var addResult = TryBuildEntry(target.Path, baseSigId, maxFileBytes, claimedFiles, out var fileEntry);
                        if (addResult == EntryBuildOutcome.Added)
                        {
                            discoveredFiles.Add(fileEntry);
                            totalBytes += fileEntry.SizeBytes;
                            if (string.IsNullOrEmpty(displayTokenPath))
                            {
                                displayTokenPath = fileEntry.TokenizedDestination;
                            }
                        }
                        else if (addResult == EntryBuildOutcome.Oversized)
                        {
                            skippedOversizedFiles++;
                        }
                    }
                    else if (Directory.Exists(target.Path))
                    {
                        var normalizedRoot = PathTokenizer.NormalizePath(target.Path);

                        // CRITICAL GUARD: Never sweep a shared Windows container root wholesale
                        // (e.g. %LOCALAPPDATA%\Packages or %DOCUMENTS%\My Games) or claim it in claimedRoots.
                        if (protectedSharedRoots.Contains(normalizedRoot))
                        {
                            continue;
                        }

                        if (IsUnderAnyRoot(normalizedRoot, claimedRoots))
                        {
                            continue;
                        }

                        var addedAny = false;
                        foreach (var file in EnumerateSafe(normalizedRoot, filterEngine, options.ExcludeCaches, cancellationToken))
                        {
                            if (discoveredFiles.Count >= maxFilesPerGame)
                            {
                                hitFileCountCap = true;
                                break;
                            }

                            if (totalBytes >= DefaultMaxBytesPerGame)
                            {
                                hitByteCap = true;
                                break;
                            }

                            var addResult = TryBuildEntry(file, baseSigId, maxFileBytes, claimedFiles, out var fileEntry);
                            if (addResult == EntryBuildOutcome.Added)
                            {
                                discoveredFiles.Add(fileEntry);
                                totalBytes += fileEntry.SizeBytes;
                                addedAny = true;
                            }
                            else if (addResult == EntryBuildOutcome.Oversized)
                            {
                                skippedOversizedFiles++;
                            }
                        }

                        if (addedAny)
                        {
                            claimedRoots.Add(normalizedRoot);
                            if (string.IsNullOrEmpty(displayTokenPath))
                            {
                                displayTokenPath = _tokenizer.Tokenize(normalizedRoot);
                            }
                        }
                    }
                }
            }

            if (discoveredFiles.Count == 0)
            {
                continue;
            }

            string? truncationWarning = null;
            var isTruncated = hitFileCountCap || hitByteCap || skippedOversizedFiles > 0;
            if (isTruncated)
            {
                var reasons = new List<string>();
                if (hitFileCountCap) reasons.Add($"reached {maxFilesPerGame:N0}-file cap");
                if (hitByteCap) reasons.Add($"reached {DefaultMaxBytesPerGame / (1024 * 1024 * 1024)} GB cap");
                if (skippedOversizedFiles > 0) reasons.Add($"skipped {skippedOversizedFiles} file(s) > {maxFileBytes / (1024 * 1024)} MB");
                truncationWarning = $"{game.Name}: {string.Join(", ", reasons)}";
                warnings?.Add(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Warning,
                    "Scanner",
                    truncationWarning,
                    displayTokenPath));
            }

            var displayName = string.IsNullOrWhiteSpace(_sourceTagSuffix)
                ? $"{game.Name} [PCGamingWiki]"
                : $"{game.Name} [PCGamingWiki • {_sourceTagSuffix}]";

            addItem(new DiscoveredItem(
                Id: itemId,
                DisplayName: displayName,
                Category: GameSaveDiscoveryService.GameSavesCategory,
                SourceKind: DiscoverySourceKind.Signature,
                SignatureId: baseSigId,
                TokenizedDisplayPath: string.IsNullOrEmpty(displayTokenPath) ? discoveredFiles[0].TokenizedDestination : displayTokenPath,
                DefaultSelected: true,
                Files: discoveredFiles,
                RegistryTargets: [],
                SourceContextId: _sourceContextId,
                IsTruncated: isTruncated,
                TruncationWarning: truncationWarning));
        }
    }

    /// <summary>
    /// Scans a per-game .ludusavi.yaml secondary manifest dropped inside a game directory.
    /// </summary>
    public bool TryScanSecondaryManifest(
        string gameDirectory,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(gameDirectory, ".ludusavi.yaml");
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        var maxFilesPerGame = options.MaxFilesPerGame > 0 ? options.MaxFilesPerGame : DefaultMaxFilesPerGame;
        var maxFileBytes = options.MaxGameSaveFileBytes > 0 ? options.MaxGameSaveFileBytes : DefaultMaxLudusaviFileBytes;
        var protectedSharedRoots = _tokenizer.BuildProtectedSharedRoots();

        try
        {
            var db = LudusaviManifestParser.ParseFile(manifestPath);
            var addedAny = false;
            var subDirCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var fileCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            foreach (var game in db.Games)
            {
                var sigId = $"ludusavi-local:{SanitizeId(game.Name)}";
                var files = new List<DiscoveredFileEntry>();

                foreach (var rule in game.WindowsFiles)
                {
                    var preExpanded = rule.RawPath
                        .Replace("<base>", gameDirectory, StringComparison.OrdinalIgnoreCase)
                        .Replace("<game>", gameDirectory, StringComparison.OrdinalIgnoreCase);

                    foreach (var target in ExpandWindowsRulePaths(preExpanded, subDirCache, fileCache, allowAbsolute: true))
                    {
                        if (files.Count >= maxFilesPerGame)
                        {
                            break;
                        }

                        if (target.IsFile)
                        {
                            if (TryBuildEntry(target.Path, sigId, maxFileBytes, claimedFiles, out var entry) == EntryBuildOutcome.Added)
                            {
                                files.Add(entry);
                            }
                        }
                        else if (Directory.Exists(target.Path))
                        {
                            var normalizedRoot = PathTokenizer.NormalizePath(target.Path);
                            if (protectedSharedRoots.Contains(normalizedRoot))
                            {
                                continue;
                            }

                            foreach (var f in EnumerateSafe(normalizedRoot, filterEngine, options.ExcludeCaches, cancellationToken))
                            {
                                if (files.Count >= maxFilesPerGame)
                                {
                                    break;
                                }

                                if (TryBuildEntry(f, sigId, maxFileBytes, claimedFiles, out var entry) == EntryBuildOutcome.Added)
                                {
                                    files.Add(entry);
                                }
                            }
                        }
                    }
                }

                if (files.Count > 0)
                {
                    addedAny = true;
                    addItem(new DiscoveredItem(
                        Id: sigId,
                        DisplayName: $"{game.Name} [.ludusavi.yaml]",
                        Category: GameSaveDiscoveryService.GameSavesCategory,
                        SourceKind: DiscoverySourceKind.Signature,
                        SignatureId: sigId,
                        TokenizedDisplayPath: _tokenizer.Tokenize(gameDirectory),
                        DefaultSelected: true,
                        Files: files,
                        RegistryTargets: [],
                        SourceContextId: _sourceContextId));
                }
            }

            return addedAny;
        }
        catch
        {
            return false;
        }
    }

    private readonly record struct ExpandedRuleTarget(string Path, bool IsFile);

    private enum EntryBuildOutcome
    {
        Skipped,
        Oversized,
        Added
    }

    private static bool TryResolveStaticPrefix(string rawPath, out string appToken, out string firstSegment)
    {
        appToken = string.Empty;
        firstSegment = string.Empty;

        foreach (var (ludusaviToken, mappedToken) in TokenMappings)
        {
            if (rawPath.StartsWith(ludusaviToken + "/", StringComparison.OrdinalIgnoreCase) ||
                rawPath.StartsWith(ludusaviToken + "\\", StringComparison.OrdinalIgnoreCase))
            {
                var remainder = rawPath[(ludusaviToken.Length + 1)..];
                var sepIdx = remainder.IndexOfAny(['/', '\\']);
                var seg = sepIdx >= 0 ? remainder[..sepIdx] : remainder;
                if (string.IsNullOrWhiteSpace(seg) || seg.Contains('*') || seg.Contains('?') || seg.Contains('<'))
                {
                    return false;
                }

                appToken = mappedToken;
                firstSegment = seg;
                return true;
            }
        }

        return false;
    }

    private IEnumerable<ExpandedRuleTarget> ExpandWindowsRulePaths(
        string rawPath,
        Dictionary<string, string[]> subDirCache,
        Dictionary<string, string[]> fileCache,
        bool allowAbsolute = false)
    {
        if (!allowAbsolute &&
            (rawPath.StartsWith("<base>", StringComparison.OrdinalIgnoreCase) ||
             rawPath.StartsWith("<game>", StringComparison.OrdinalIgnoreCase) ||
             rawPath.StartsWith("<root>", StringComparison.OrdinalIgnoreCase)))
        {
            yield break;
        }

        if (!TryReplaceStandardTokens(rawPath.Replace('/', Path.DirectorySeparatorChar), out var normalized))
        {
            yield break;
        }

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrWhiteSpace(root))
        {
            yield break;
        }

        var remainder = normalized[root.Length..];
        var segments = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            yield break;
        }

        var frontier = new List<string> { root };

        for (var i = 0; i < segments.Length; i++)
        {
            var rawSeg = segments[i].Replace("<storeUserId>", "*", StringComparison.OrdinalIgnoreCase);
            var isLast = i == segments.Length - 1;

            // Abort rule if an unknown placeholder like <winDir> or <40000> remains
            if (rawSeg.Contains('<') || rawSeg.Contains('>'))
            {
                yield break;
            }

            var hasWildcard = rawSeg.IndexOfAny(['*', '?']) >= 0;

            if (!hasWildcard)
            {
                var nextFrontier = new List<string>(frontier.Count);
                foreach (var dir in frontier)
                {
                    var candidate = Path.Combine(dir, rawSeg);
                    if (!isLast)
                    {
                        if (Directory.Exists(candidate))
                        {
                            nextFrontier.Add(candidate);
                        }
                    }
                    else
                    {
                        if (File.Exists(candidate))
                        {
                            yield return new ExpandedRuleTarget(candidate, IsFile: true);
                        }
                        else if (Directory.Exists(candidate))
                        {
                            yield return new ExpandedRuleTarget(candidate, IsFile: false);
                        }
                    }
                }

                if (!isLast)
                {
                    if (nextFrontier.Count == 0)
                    {
                        yield break;
                    }
                    frontier = nextFrontier;
                }
            }
            else
            {
                // Compile exact wildcard regex to defeat Windows 8.3 short-name false matches
                var regex = WildcardToRegex(rawSeg);
                var nextFrontier = new List<string>();

                foreach (var dir in frontier)
                {
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    var childDirs = GetCachedSubDirectories(dir, subDirCache);
                    foreach (var childDir in childDirs)
                    {
                        var name = Path.GetFileName(childDir);
                        if (!regex.IsMatch(name))
                        {
                            continue;
                        }

                        if (isLast)
                        {
                            yield return new ExpandedRuleTarget(childDir, IsFile: false);
                        }
                        else
                        {
                            nextFrontier.Add(childDir);
                        }
                    }

                    if (isLast)
                    {
                        var childFiles = GetCachedFiles(dir, fileCache);
                        foreach (var childFile in childFiles)
                        {
                            var name = Path.GetFileName(childFile);
                            if (regex.IsMatch(name))
                            {
                                yield return new ExpandedRuleTarget(childFile, IsFile: true);
                            }
                        }
                    }
                }

                if (!isLast)
                {
                    if (nextFrontier.Count == 0)
                    {
                        yield break;
                    }
                    frontier = nextFrontier;
                }
            }
        }
    }

    private static Regex WildcardToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".");
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string[] GetCachedSubDirectories(string dir, Dictionary<string, string[]> cache)
    {
        if (cache.TryGetValue(dir, out var cached))
        {
            return cached;
        }

        try
        {
            cached = Directory.EnumerateDirectories(dir, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToArray();
        }
        catch
        {
            cached = [];
        }

        cache[dir] = cached;
        return cached;
    }

    private static string[] GetCachedFiles(string dir, Dictionary<string, string[]> cache)
    {
        if (cache.TryGetValue(dir, out var cached))
        {
            return cached;
        }

        try
        {
            cached = Directory.EnumerateFiles(dir, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToArray();
        }
        catch
        {
            cached = [];
        }

        cache[dir] = cached;
        return cached;
    }

    private bool TryReplaceStandardTokens(string path, out string result)
    {
        result = path.Replace("<osUserName>", _osUserName, StringComparison.OrdinalIgnoreCase);
        foreach (var (ludusaviToken, appToken) in TokenMappings)
        {
            if (result.Contains(ludusaviToken, StringComparison.OrdinalIgnoreCase))
            {
                if (!_tokenizer.TryDetokenize(appToken, out var resolved) || string.IsNullOrWhiteSpace(resolved))
                {
                    result = string.Empty;
                    return false;
                }

                result = result.Replace(ludusaviToken, resolved, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (result.Contains("<winDir>", StringComparison.OrdinalIgnoreCase))
        {
            if (!_tokenizer.TryDetokenize("%SYSTEMDRIVE%", out var sysDrive) || string.IsNullOrWhiteSpace(sysDrive))
            {
                result = string.Empty;
                return false;
            }

            result = result.Replace("<winDir>", Path.Combine(sysDrive + Path.DirectorySeparatorChar, "Windows"), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private EntryBuildOutcome TryBuildEntry(
        string filePath,
        string signatureId,
        long maxFileBytes,
        HashSet<string> claimedFiles,
        out DiscoveredFileEntry entry)
    {
        entry = default!;
        var normalized = PathTokenizer.NormalizePath(filePath);
        try
        {
            var info = new FileInfo(normalized);
            if (!info.Exists)
            {
                return EntryBuildOutcome.Skipped;
            }

            if (info.Length > maxFileBytes)
            {
                return EntryBuildOutcome.Oversized;
            }

            if (!claimedFiles.Add(normalized))
            {
                return EntryBuildOutcome.Skipped;
            }

            var tokenized = _tokenizer.Tokenize(normalized);
            var archiveRel = PathTokenizer.ToArchiveRelativePath(tokenized, zstdCompressed: false);
            var repathEligible = GlobFilterEngine.IsRepathEligible(normalized, null);

            entry = new DiscoveredFileEntry(
                SourceAbsolutePath: normalized,
                TokenizedDestination: tokenized,
                RelativeArchivePath: archiveRel,
                Category: GameSaveDiscoveryService.GameSavesCategory,
                SignatureId: signatureId,
                SizeBytes: info.Length,
                LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                RepathEligible: repathEligible,
                SourceInstanceId: _sourceContextId);
            return EntryBuildOutcome.Added;
        }
        catch
        {
            return EntryBuildOutcome.Skipped;
        }
    }

    private static IEnumerable<string> EnumerateSafe(
        string rootDir,
        GlobFilterEngine filterEngine,
        bool excludeCaches,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();
            if (!string.Equals(current, rootDir, StringComparison.OrdinalIgnoreCase) &&
                filterEngine.ShouldSkipDirectory(current, excludeCaches))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                yield return f;
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                }))
                {
                    stack.Push(sub);
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }
    }

    private static bool IsUnderAnyRoot(string candidate, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string SanitizeId(string value)
    {
        var chars = value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var s = new string(chars);
        while (s.Contains("--", StringComparison.Ordinal))
        {
            s = s.Replace("--", "-", StringComparison.Ordinal);
        }
        return s.Trim('-');
    }
}
