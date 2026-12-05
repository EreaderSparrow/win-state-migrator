using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// High-performance Ludusavi / PCGamingWiki manifest scanner.
/// Uses an O(roots) static-prefix index so scanning 20,000+ games checks only top-level
/// folders that actually exist on disk (~7 directory enumerations instead of 50,000 syscalls).
/// Also supports per-folder .ludusavi.yaml secondary manifests.
/// </summary>
public sealed class LudusaviDiscoveryService
{
    private const long MaxLudusaviFileBytes = 64L * 1024 * 1024;
    private const int MaxFilesPerGame = 2000;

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

    public LudusaviDiscoveryService(PathTokenizer tokenizer)
    {
        _tokenizer = tokenizer;
    }

    public void ScanManifestGames(
        LudusaviManifestDatabase manifest,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        if (!manifest.IsLoaded)
        {
            return;
        }

        statusProgress?.Report($"Indexing {manifest.Games.Count:N0} Ludusavi / PCGamingWiki game entries...");

        // 1. Enumerate top-level entries for each physical root ONCE (O(roots) syscalls)
        var existingTopEntriesByRoot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, appToken) in TokenMappings)
        {
            var resolvedRoot = _tokenizer.Detokenize(appToken);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(resolvedRoot))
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

        foreach (var game in candidateGames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sigId = $"ludusavi:{SanitizeId(game.Name)}";
            var discoveredFiles = new List<DiscoveredFileEntry>();
            var displayTokenPath = string.Empty;

            foreach (var rule in game.WindowsFiles)
            {
                var expandedPaths = ExpandWindowsRulePaths(rule.RawPath);
                foreach (var resolvedPath in expandedPaths)
                {
                    if (discoveredFiles.Count >= MaxFilesPerGame)
                    {
                        break;
                    }

                    if (File.Exists(resolvedPath))
                    {
                        if (TryBuildEntry(resolvedPath, sigId, claimedFiles, out var fileEntry))
                        {
                            discoveredFiles.Add(fileEntry);
                            if (string.IsNullOrEmpty(displayTokenPath))
                            {
                                displayTokenPath = fileEntry.TokenizedDestination;
                            }
                        }
                    }
                    else if (Directory.Exists(resolvedPath))
                    {
                        var normalizedRoot = PathTokenizer.NormalizePath(resolvedPath);
                        if (IsUnderAnyRoot(normalizedRoot, claimedRoots))
                        {
                            continue;
                        }

                        var addedAny = false;
                        foreach (var file in EnumerateSafe(normalizedRoot, filterEngine, options.ExcludeCaches, cancellationToken))
                        {
                            if (discoveredFiles.Count >= MaxFilesPerGame)
                            {
                                break;
                            }

                            if (TryBuildEntry(file, sigId, claimedFiles, out var fileEntry))
                            {
                                discoveredFiles.Add(fileEntry);
                                addedAny = true;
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

            var displayName = game.SteamAppId.HasValue
                ? $"{game.Name} [PCGamingWiki]"
                : $"{game.Name} [PCGamingWiki]";

            addItem(new DiscoveredItem(
                Id: sigId,
                DisplayName: displayName,
                Category: GameSaveDiscoveryService.GameSavesCategory,
                SourceKind: DiscoverySourceKind.Signature,
                SignatureId: sigId,
                TokenizedDisplayPath: string.IsNullOrEmpty(displayTokenPath) ? discoveredFiles[0].TokenizedDestination : displayTokenPath,
                DefaultSelected: true,
                Files: discoveredFiles,
                RegistryTargets: []));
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

        try
        {
            var db = LudusaviManifestParser.ParseFile(manifestPath);
            var addedAny = false;
            foreach (var game in db.Games)
            {
                var sigId = $"ludusavi-local:{SanitizeId(game.Name)}";
                var files = new List<DiscoveredFileEntry>();

                foreach (var rule in game.WindowsFiles)
                {
                    var resolved = rule.RawPath
                        .Replace("<base>", gameDirectory, StringComparison.OrdinalIgnoreCase)
                        .Replace("<game>", gameDirectory, StringComparison.OrdinalIgnoreCase)
                        .Replace('/', Path.DirectorySeparatorChar);

                    resolved = ReplaceStandardTokens(resolved);

                    if (File.Exists(resolved))
                    {
                        if (TryBuildEntry(resolved, sigId, claimedFiles, out var entry))
                        {
                            files.Add(entry);
                        }
                    }
                    else if (Directory.Exists(resolved))
                    {
                        foreach (var f in EnumerateSafe(resolved, filterEngine, options.ExcludeCaches, cancellationToken))
                        {
                            if (files.Count >= MaxFilesPerGame)
                            {
                                break;
                            }

                            if (TryBuildEntry(f, sigId, claimedFiles, out var entry))
                            {
                                files.Add(entry);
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
                        RegistryTargets: []));
                }
            }

            return addedAny;
        }
        catch
        {
            return false;
        }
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

    private IEnumerable<string> ExpandWindowsRulePaths(string rawPath)
    {
        // Skip <base>/<game>/<root> here (those are evaluated inside discovered game directories)
        if (rawPath.StartsWith("<base>", StringComparison.OrdinalIgnoreCase) ||
            rawPath.StartsWith("<game>", StringComparison.OrdinalIgnoreCase) ||
            rawPath.StartsWith("<root>", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var normalized = ReplaceStandardTokens(rawPath.Replace('/', Path.DirectorySeparatorChar));

        // Handle wildcard or <storeUserId> by expanding parent directory if present
        if (normalized.Contains("<storeUserId>", StringComparison.OrdinalIgnoreCase))
        {
            var idx = normalized.IndexOf("<storeUserId>", StringComparison.OrdinalIgnoreCase);
            var prefix = normalized[..idx].TrimEnd(Path.DirectorySeparatorChar);
            var suffix = normalized[(idx + "<storeUserId>".Length)..].TrimStart(Path.DirectorySeparatorChar);
            if (Directory.Exists(prefix))
            {
                IEnumerable<string> userDirs;
                try
                {
                    userDirs = Directory.EnumerateDirectories(prefix, "*", new EnumerationOptions { IgnoreInaccessible = true });
                }
                catch
                {
                    yield break;
                }

                foreach (var userDir in userDirs)
                {
                    var candidate = string.IsNullOrEmpty(suffix) ? userDir : Path.Combine(userDir, suffix);
                    if (!candidate.Contains('*') && !candidate.Contains('?') && !candidate.Contains('<'))
                    {
                        yield return candidate;
                    }
                }
            }
            yield break;
        }

        // If path has a trailing wildcard like "...\*.sav", resolve parent directory
        if (normalized.Contains('*') || normalized.Contains('?') || normalized.Contains('<'))
        {
            var wildIdx = normalized.IndexOfAny(['*', '?', '<']);
            var beforeWild = normalized[..wildIdx];
            var lastSep = beforeWild.LastIndexOf(Path.DirectorySeparatorChar);
            if (lastSep > 2)
            {
                var staticParent = beforeWild[..lastSep];
                if (Directory.Exists(staticParent))
                {
                    yield return staticParent;
                }
            }
            yield break;
        }

        yield return normalized;
    }

    private string ReplaceStandardTokens(string path)
    {
        var result = path.Replace("<osUserName>", Environment.UserName, StringComparison.OrdinalIgnoreCase);
        foreach (var (ludusaviToken, appToken) in TokenMappings)
        {
            if (result.Contains(ludusaviToken, StringComparison.OrdinalIgnoreCase))
            {
                result = result.Replace(ludusaviToken, _tokenizer.Detokenize(appToken), StringComparison.OrdinalIgnoreCase);
            }
        }
        return result;
    }

    private bool TryBuildEntry(
        string filePath,
        string signatureId,
        HashSet<string> claimedFiles,
        out DiscoveredFileEntry entry)
    {
        entry = default!;
        var normalized = PathTokenizer.NormalizePath(filePath);
        try
        {
            var info = new FileInfo(normalized);
            if (!info.Exists || info.Length > MaxLudusaviFileBytes)
            {
                return false;
            }

            if (!claimedFiles.Add(normalized))
            {
                return false;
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
                RepathEligible: repathEligible);
            return true;
        }
        catch
        {
            return false;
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
