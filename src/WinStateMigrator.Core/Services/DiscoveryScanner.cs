using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Scans user profile folders, dotfiles, curated signatures, AppData directories,
/// and non-system root drive folders into a categorized, deduplicated checklist.
/// </summary>
public sealed class DiscoveryScanner
{
    private static readonly HashSet<string> StandardSystemRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "Program Files",
        "Program Files (x86)",
        "ProgramData",
        "Users",
        "PerfLogs",
        "Recovery",
        "$Recycle.Bin",
        "$WinREAgent",
        "System Volume Information",
        "Documents and Settings",
        "Config.Msi",
        "MSOCache",
        "Intel",
        "AMD",
        "NVIDIA",
        "OneDriveTemp"
    };

    private static readonly HashSet<string> NoisyAppDataVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp",
        "ConnectedDevicesPlatform",
        "Comms",
        "D3DSCache",
        "CrashDumps",
        "SquirrelTemp",
        "Package Cache",
        "Diagnostics"
    };

    private readonly PathTokenizer _tokenizer;

    public DiscoveryScanner(PathTokenizer? tokenizer = null)
    {
        _tokenizer = tokenizer ?? new PathTokenizer();
    }

    public async Task<DiscoveryResult> ScanSystemAsync(
        ScanOptions? options = null,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ScanOptions();
        return await Task.Run(() => ExecuteScan(options, statusProgress, cancellationToken), cancellationToken);
    }

    private DiscoveryResult ExecuteScan(
        ScanOptions options,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        var signatureDb = SignatureDatabaseLoader.Load(options.CustomSignaturesPath);
        var filterEngine = new GlobFilterEngine(signatureDb.GlobalIgnore);

        // Track claimed paths and directories so generic scans don't duplicate curated signature files.
        var claimedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedRoots = new List<string>();
        var itemsByCategory = new Dictionary<string, List<DiscoveredItem>>(StringComparer.OrdinalIgnoreCase);

        void AddItem(DiscoveredItem item)
        {
            if (item.Files.Count == 0 && item.RegistryTargets.Count == 0)
            {
                return;
            }

            if (!itemsByCategory.TryGetValue(item.Category, out var bucket))
            {
                bucket = [];
                itemsByCategory[item.Category] = bucket;
            }

            bucket.Add(item);
        }

        // 1. Scan Curated App, Game, Emulator & Dev Signatures
        statusProgress?.Report("Scanning curated app, game & emulator signatures...");
        foreach (var sig in signatureDb.Signatures)
        {
            if (!MatchesCategoryFilter(options.FilterCategory, sig.Category))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var discoveredFiles = new List<DiscoveredFileEntry>();
            var matcher = GlobFilterEngine.BuildSignatureMatcher(sig);

            foreach (var rawTokenPath in sig.Paths)
            {
                var resolvedPath = _tokenizer.Detokenize(rawTokenPath);
                if (File.Exists(resolvedPath))
                {
                    var normalizedFile = PathTokenizer.NormalizePath(resolvedPath);
                    if (TryBuildFileEntry(normalizedFile, sig.Category, sig.Id, sig.RepathExtensions, claimedFiles, out var singleEntry))
                    {
                        discoveredFiles.Add(singleEntry);
                    }
                }
                else if (Directory.Exists(resolvedPath))
                {
                    var normalizedRoot = PathTokenizer.NormalizePath(resolvedPath);
                    claimedRoots.Add(normalizedRoot);

                    foreach (var file in EnumerateDirectorySafe(normalizedRoot, filterEngine, options.ExcludeCaches, cancellationToken))
                    {
                        var relPath = Path.GetRelativePath(normalizedRoot, file);
                        if (!GlobFilterEngine.MatchesSignature(matcher, relPath))
                        {
                            continue;
                        }

                        if (TryBuildFileEntry(file, sig.Category, sig.Id, sig.RepathExtensions, claimedFiles, out var entry))
                        {
                            discoveredFiles.Add(entry);
                        }
                    }
                }
            }

            var registryTargets = new List<DiscoveredRegistryTarget>();
            if (options.IncludeRegistry)
            {
                foreach (var regKeyPath in sig.RegistryKeys)
                {
                    var count = CountHkcuValuesSafe(regKeyPath);
                    if (count >= 0)
                    {
                        registryTargets.Add(new DiscoveredRegistryTarget(regKeyPath, sig.Id, count));
                    }
                }
            }

            var displayTokenPath = sig.Paths.FirstOrDefault()
                ?? sig.RegistryKeys.FirstOrDefault()
                ?? sig.Id;

            AddItem(new DiscoveredItem(
                Id: $"sig:{sig.Id}",
                DisplayName: sig.Name,
                Category: sig.Category,
                SourceKind: DiscoverySourceKind.Signature,
                SignatureId: sig.Id,
                TokenizedDisplayPath: displayTokenPath,
                DefaultSelected: true,
                Files: discoveredFiles,
                RegistryTargets: registryTargets));
        }

        // 1.5. Universal Game & Emulator Save Discovery (Ludusavi 20,000+ PCGamingWiki DB + Steam-Emu/Repacks + Multi-Drive)
        if (options.IncludeUniversalGameSaveScan &&
            (string.IsNullOrWhiteSpace(options.FilterCategory) ||
             options.FilterCategory.Equals(GameSaveDiscoveryService.GameSavesCategory, StringComparison.OrdinalIgnoreCase) ||
             options.FilterCategory.Equals(GameSaveDiscoveryService.EmulatorsCategory, StringComparison.OrdinalIgnoreCase)))
        {
            var ludusaviDb = options.LudusaviManifest ?? LudusaviManifestParser.LoadIfCached();
            if (ludusaviDb.IsLoaded && MatchesCategoryFilter(options.FilterCategory, GameSaveDiscoveryService.GameSavesCategory))
            {
                var ludusaviService = new LudusaviDiscoveryService(_tokenizer);
                ludusaviService.ScanManifestGames(
                    ludusaviDb,
                    options,
                    filterEngine,
                    claimedFiles,
                    claimedRoots,
                    AddItem,
                    statusProgress,
                    cancellationToken);
            }

            var gameSaveService = new GameSaveDiscoveryService(_tokenizer, ludusaviDb.SteamAppNames);
            gameSaveService.ScanUniversalGameSaves(
                options,
                filterEngine,
                claimedFiles,
                claimedRoots,
                item =>
                {
                    if (MatchesCategoryFilter(options.FilterCategory, item.Category))
                    {
                        AddItem(item);
                    }
                },
                statusProgress,
                cancellationToken);
        }

        // 2. Scan Standard User Profile Folders & Unclaimed Root Dotfiles
        if (options.IncludeStandardProfileFolders &&
            (string.IsNullOrWhiteSpace(options.FilterCategory) ||
             options.FilterCategory.Equals("AppData & Profile", StringComparison.OrdinalIgnoreCase) ||
             options.FilterCategory.Equals("Developer Tools", StringComparison.OrdinalIgnoreCase)))
        {
            statusProgress?.Report("Scanning user profile folders & dotfiles...");
            ScanUserProfileAndDotfiles(options, filterEngine, claimedFiles, claimedRoots, item =>
            {
                if (MatchesCategoryFilter(options.FilterCategory, item.Category))
                {
                    AddItem(item);
                }
            }, cancellationToken);
        }

        // 3. Smart AppData Harvester (Roaming, Local, LocalLow)
        if (options.IncludeAppDataHarvester &&
            MatchesCategoryFilter(options.FilterCategory, "AppData & Profile"))
        {
            statusProgress?.Report("Harvesting AppData configurations (pruning caches)...");
            ScanAppDataHarvester(options, filterEngine, claimedFiles, claimedRoots, AddItem, cancellationToken);
        }

        // 4. Root-Drive Non-Standard User Folders (e.g., C:\Games, C:\Dev, C:\Tools)
        if (options.IncludeRootDriveFolders &&
            MatchesCategoryFilter(options.FilterCategory, "AppData & Profile"))
        {
            statusProgress?.Report("Checking root drive for custom folders...");
            ScanRootDriveFolders(options, filterEngine, claimedFiles, claimedRoots, AddItem, cancellationToken);
        }

        // 5. User-Pinned Custom Paths
        if (options.CustomPaths is { Count: > 0 })
        {
            statusProgress?.Report("Scanning pinned custom folders...");
            foreach (var customPath in options.CustomPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(customPath))
                {
                    continue;
                }

                var customCategory = string.IsNullOrWhiteSpace(options.FilterCategory)
                    ? "AppData & Profile"
                    : options.FilterCategory;
                ScanCustomPath(customPath, options, filterEngine, claimedFiles, AddItem, cancellationToken, customCategory);
            }
        }

        var categoryDescriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Game Saves"] = "Official, Steam, Epic, Ubisoft, repack (FitGirl/ElAmigos/CODEX/RUNE/Goldberg/OnlineFix) & portable in-folder game saves",
            ["Emulators"] = "Console emulator saves, memory cards, save states, BIOS & controller configs (AppData + portable drives)",
            ["Mods & Gaming Tools"] = "BakkesMod, Vortex, Mod Organizer 2, ReShade & MSI Afterburner profiles",
            ["Developer Tools"] = "VS Code, Cursor, Windows Terminal, PowerShell profiles, SSH/GPG/Git dotfiles & Notepad++",
            ["Browsers & Comms"] = "Chrome, Edge, Brave, Firefox bookmarks/preferences & Discord settings",
            ["Creative & Utilities"] = "OBS Studio, ShareX, PuTTY, 7-Zip, Voidtools Everything & WinSCP",
            ["AppData & Profile"] = "Remaining AppData configs, User Profile folders (Documents, Desktop, Pictures...) & custom folders"
        };

        var categoryOrder = new[]
        {
            "Game Saves",
            "Emulators",
            "Mods & Gaming Tools",
            "Developer Tools",
            "Browsers & Comms",
            "Creative & Utilities",
            "AppData & Profile"
        };

        var orderedCategories = itemsByCategory
            .OrderBy(kv =>
            {
                var idx = Array.FindIndex(categoryOrder, c => c.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 999;
            })
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var desc = categoryDescriptions.TryGetValue(kv.Key, out var d) ? d : "Discovered user state & configuration items";
                var sortedItems = kv.Value
                    .OrderByDescending(i => i.DefaultSelected)
                    .ThenByDescending(i => i.TotalBytes)
                    .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return new DiscoveredCategory(kv.Key, desc, sortedItems);
            })
            .ToList();

        return new DiscoveryResult(
            ScannedUtc: DateTimeOffset.UtcNow,
            Categories: orderedCategories,
            TotalBytes: orderedCategories.Sum(c => c.TotalBytes),
            TotalFiles: orderedCategories.Sum(c => c.TotalFiles),
            TotalRegistryKeys: orderedCategories.Sum(c => c.TotalRegistryKeys),
            LoadedSignatures: signatureDb);
    }

    private void ScanUserProfileAndDotfiles(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var profileTargets = new (string Token, string Label, bool SelectByDefault)[]
        {
            ("%SAVEDGAMES%", "Saved Games", true),
            ("%DOCUMENTS%", "Documents", false),
            ("%DESKTOP%", "Desktop", false),
            ("%PICTURES%", "Pictures", false),
            ("%DOWNLOADS%", "Downloads", false),
            ("%VIDEOS%", "Videos", false)
        };

        foreach (var (token, label, selectByDefault) in profileTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dirPath = _tokenizer.Detokenize(token);
            if (!Directory.Exists(dirPath))
            {
                continue;
            }

            var files = new List<DiscoveredFileEntry>();
            foreach (var file in EnumerateDirectorySafe(dirPath, filterEngine, options.ExcludeCaches, cancellationToken, claimedRoots))
            {
                if (TryBuildFileEntry(file, "AppData & Profile", null, null, claimedFiles, out var entry))
                {
                    files.Add(entry);
                }
            }

            addItem(new DiscoveredItem(
                Id: $"profile:{token.Trim('%').ToLowerInvariant()}",
                DisplayName: label,
                Category: "AppData & Profile",
                SourceKind: DiscoverySourceKind.ProfileFolder,
                SignatureId: null,
                TokenizedDisplayPath: token,
                DefaultSelected: selectByDefault,
                Files: files,
                RegistryTargets: []));
        }

        // Unclaimed dotfiles and dot-directories directly inside %USERPROFILE%
        var userProfile = _tokenizer.Detokenize("%USERPROFILE%");
        if (!Directory.Exists(userProfile))
        {
            return;
        }

        var extraDotfiles = new List<DiscoveredFileEntry>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(userProfile, ".*", new EnumerationOptions { IgnoreInaccessible = true }))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("NTUSER.DAT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryBuildFileEntry(file, "Developer Tools", null, null, claimedFiles, out var entry))
                {
                    extraDotfiles.Add(entry);
                }
            }

            foreach (var dotDir in Directory.EnumerateDirectories(userProfile, ".*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                var dirName = Path.GetFileName(dotDir);
                // Skip massive package-manager/SDK caches in user home (.nuget, .gradle, .cargo/registry, .vscode extensions binary cache, .gemini)
                if (dirName.Equals(".nuget", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(".gradle", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(".m2", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(".cache", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(".cursor", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsUnderAnyClaimedRoot(dotDir, claimedRoots))
                {
                    continue;
                }

                foreach (var file in EnumerateDirectorySafe(dotDir, filterEngine, options.ExcludeCaches, cancellationToken, claimedRoots))
                {
                    if (TryBuildFileEntry(file, "Developer Tools", null, null, claimedFiles, out var entry))
                    {
                        extraDotfiles.Add(entry);
                    }
                }
            }
        }
        catch
        {
            // Ignore inaccessible profile root entries
        }

        if (extraDotfiles.Count > 0)
        {
            addItem(new DiscoveredItem(
                Id: "dotfiles:extra",
                DisplayName: "Additional Home Dotfiles",
                Category: "Developer Tools",
                SourceKind: DiscoverySourceKind.Dotfile,
                SignatureId: null,
                TokenizedDisplayPath: "%USERPROFILE%\\.*",
                DefaultSelected: true,
                Files: extraDotfiles,
                RegistryTargets: []));
        }
    }

    private void ScanAppDataHarvester(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var hives = new (string Token, string HiveLabel)[]
        {
            ("%APPDATA%", "Roaming"),
            ("%LOCALAPPDATA%", "Local"),
            ("%LOCALLOW%", "LocalLow")
        };

        foreach (var (token, hiveLabel) in hives)
        {
            var rootPath = _tokenizer.Detokenize(token);
            if (!Directory.Exists(rootPath))
            {
                continue;
            }

            IEnumerable<string> topDirs;
            try
            {
                topDirs = Directory.EnumerateDirectories(rootPath, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
            }
            catch
            {
                continue;
            }

            foreach (var vendorDir in topDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vendorName = Path.GetFileName(vendorDir);

                if (NoisyAppDataVendors.Contains(vendorName) ||
                    vendorName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                    vendorName.Equals("Packages", StringComparison.OrdinalIgnoreCase) ||
                    vendorName.Equals("Programs", StringComparison.OrdinalIgnoreCase) ||
                    filterEngine.ShouldSkipDirectory(vendorDir, options.ExcludeCaches) ||
                    IsUnderAnyClaimedRoot(vendorDir, claimedRoots))
                {
                    continue;
                }

                var files = new List<DiscoveredFileEntry>();
                foreach (var file in EnumerateDirectorySafe(
                             vendorDir,
                             filterEngine,
                             options.ExcludeCaches,
                             cancellationToken,
                             claimedRoots,
                             maxFilesPerItem: 4000))
                {
                    if (options.ExcludeCaches && filterEngine.IsBinaryExtension(file))
                    {
                        continue;
                    }

                    if (TryBuildFileEntry(file, "AppData & Profile", null, null, claimedFiles, out var entry))
                    {
                        files.Add(entry);
                    }
                }

                if (files.Count > 0)
                {
                    var tokenizedVendor = _tokenizer.Tokenize(vendorDir);
                    addItem(new DiscoveredItem(
                        Id: $"appdata:{hiveLabel.ToLowerInvariant()}:{vendorName.ToLowerInvariant()}",
                        DisplayName: $"{vendorName} ({hiveLabel})",
                        Category: "AppData & Profile",
                        SourceKind: DiscoverySourceKind.AppDataHarvester,
                        SignatureId: null,
                        TokenizedDisplayPath: tokenizedVendor,
                        DefaultSelected: hiveLabel == "Roaming" && files.Sum(f => f.SizeBytes) <= 50 * 1024 * 1024,
                        Files: files,
                        RegistryTargets: []));
                }
            }
        }
    }

    private void ScanRootDriveFolders(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var sysDrive = _tokenizer.Detokenize("%SYSTEMDRIVE%") + Path.DirectorySeparatorChar;
        if (!Directory.Exists(sysDrive))
        {
            return;
        }

        IEnumerable<string> rootDirs;
        try
        {
            rootDirs = Directory.EnumerateDirectories(sysDrive, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
            });
        }
        catch
        {
            return;
        }

        foreach (var dir in rootDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (StandardSystemRootFolders.Contains(name) || name.StartsWith('$') || name.StartsWith('.'))
            {
                continue;
            }

            var files = new List<DiscoveredFileEntry>();
            foreach (var file in EnumerateDirectorySafe(dir, filterEngine, options.ExcludeCaches, cancellationToken, claimedRoots, maxFilesPerItem: 10000))
            {
                if (TryBuildFileEntry(file, "AppData & Profile", null, null, claimedFiles, out var entry))
                {
                    files.Add(entry);
                }
            }

            if (files.Count > 0)
            {
                addItem(new DiscoveredItem(
                    Id: $"root:{name.ToLowerInvariant()}",
                    DisplayName: $"{sysDrive}{name}",
                    Category: "AppData & Profile",
                    SourceKind: DiscoverySourceKind.RootDriveFolder,
                    SignatureId: null,
                    TokenizedDisplayPath: _tokenizer.Tokenize(dir),
                    DefaultSelected: false,
                    Files: files,
                    RegistryTargets: []));
            }
        }
    }

    public DiscoveredItem? ScanCustomPath(
        string customPath,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string>? claimedFiles = null,
        Action<DiscoveredItem>? addItem = null,
        CancellationToken cancellationToken = default,
        string targetCategory = "AppData & Profile")
    {
        claimedFiles ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = PathTokenizer.NormalizePath(customPath);
        var files = new List<DiscoveredFileEntry>();

        if (File.Exists(normalized))
        {
            if (TryBuildFileEntry(normalized, targetCategory, null, null, claimedFiles, out var single))
            {
                files.Add(single);
            }
        }
        else if (Directory.Exists(normalized))
        {
            foreach (var file in EnumerateDirectorySafe(normalized, filterEngine, options.ExcludeCaches, cancellationToken))
            {
                if (TryBuildFileEntry(file, targetCategory, null, null, claimedFiles, out var entry))
                {
                    files.Add(entry);
                }
            }
        }

        if (files.Count == 0)
        {
            return null;
        }

        var item = new DiscoveredItem(
            Id: $"custom:{normalized.ToLowerInvariant()}",
            DisplayName: $"Custom: {Path.GetFileName(normalized)}",
            Category: targetCategory,
            SourceKind: DiscoverySourceKind.CustomFolder,
            SignatureId: null,
            TokenizedDisplayPath: _tokenizer.Tokenize(normalized),
            DefaultSelected: true,
            Files: files,
            RegistryTargets: []);

        addItem?.Invoke(item);
        return item;
    }

    private static bool MatchesCategoryFilter(string? filterCategory, string itemCategory) =>
        string.IsNullOrWhiteSpace(filterCategory) ||
        filterCategory.Equals(itemCategory, StringComparison.OrdinalIgnoreCase);

    private bool TryBuildFileEntry(
        string filePath,
        string category,
        string? signatureId,
        IReadOnlyCollection<string>? signatureRepathExts,
        HashSet<string> claimedFiles,
        out DiscoveredFileEntry entry)
    {
        entry = default!;
        var normalized = PathTokenizer.NormalizePath(filePath);
        if (!claimedFiles.Add(normalized))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(normalized);
            if (!info.Exists)
            {
                return false;
            }

            var tokenized = _tokenizer.Tokenize(normalized);
            var archiveRel = PathTokenizer.ToArchiveRelativePath(tokenized, zstdCompressed: false);
            var repathEligible = GlobFilterEngine.IsRepathEligible(normalized, signatureRepathExts);

            entry = new DiscoveredFileEntry(
                SourceAbsolutePath: normalized,
                TokenizedDestination: tokenized,
                RelativeArchivePath: archiveRel,
                Category: category,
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

    private static IEnumerable<string> EnumerateDirectorySafe(
        string rootDirectory,
        GlobFilterEngine filterEngine,
        bool excludeCaches,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? skipClaimedRoots = null,
        int maxFilesPerItem = int.MaxValue)
    {
        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        var dirOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var fileOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var yielded = 0;

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDir = stack.Pop();

            if (!string.Equals(currentDir, rootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                if (filterEngine.ShouldSkipDirectory(currentDir, excludeCaches))
                {
                    continue;
                }

                if (skipClaimedRoots is not null && IsUnderAnyClaimedRoot(currentDir, skipClaimedRoots))
                {
                    continue;
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir, "*", fileOptions);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
                yielded++;
                if (yielded >= maxFilesPerItem)
                {
                    yield break;
                }
            }

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(currentDir, "*", dirOptions))
                {
                    stack.Push(subDir);
                }
            }
            catch
            {
                // Ignore inaccessible subdirectories
            }
        }
    }

    private static bool IsUnderAnyClaimedRoot(string candidatePath, IReadOnlyList<string> claimedRoots)
    {
        var normalized = PathTokenizer.NormalizePath(candidatePath);
        foreach (var root in claimedRoots)
        {
            if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountHkcuValuesSafe(string rawKeyPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return -1;
        }

        var subPath = TrimHkcuPrefix(rawKeyPath);
        try
        {
            using var rootKey = Registry.CurrentUser.OpenSubKey(subPath, writable: false);
            if (rootKey is null)
            {
                return -1;
            }

            return CountSubTreeValues(rootKey);
        }
        catch
        {
            return -1;
        }
    }

    private static int CountSubTreeValues(RegistryKey key)
    {
        var count = key.ValueCount;
        foreach (var subName in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(subName, writable: false);
                if (child is not null)
                {
                    count += CountSubTreeValues(child);
                }
            }
            catch
            {
                // Ignore inaccessible subkeys
            }
        }

        return count;
    }

    internal static string TrimHkcuPrefix(string keyPath)
    {
        var normalized = keyPath.Replace('/', '\\').Trim('\\');
        if (normalized.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
        {
            return normalized["HKEY_CURRENT_USER\\".Length..];
        }

        if (normalized.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
        {
            return normalized["HKCU\\".Length..];
        }

        return normalized;
    }
}
