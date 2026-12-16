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
        "OneDriveTemp",
        "WinStateBackups"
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

        var activeContext = options.TargetDriveContext;
        var effectiveTokenizer = activeContext is not null
            ? new PathTokenizer(activeContext.EffectiveTokens)
            : _tokenizer;
        var sourceContextId = activeContext?.ContextId;
        var isActiveOs = activeContext?.IsActiveWindows ?? true;
        var protectedSharedRoots = effectiveTokenizer.BuildProtectedSharedRoots();

        // Track claimed paths and directories so generic scans don't duplicate curated signature files.
        var claimedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedRoots = new List<string>();
        var itemsByCategory = new Dictionary<string, List<DiscoveredItem>>(StringComparer.OrdinalIgnoreCase);
        var missingFolders = new List<MissingFolderPrompt>();
        var warnings = new List<AuditLogEntry>();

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
        ScanCuratedSignatures(
            signatureDb,
            effectiveTokenizer,
            protectedSharedRoots,
            options,
            filterEngine,
            claimedFiles,
            claimedRoots,
            AddItem,
            includeRegistry: options.IncludeRegistry && isActiveOs,
            filterCategory: options.FilterCategory,
            sourceContextId: sourceContextId,
            sourceTagSuffix: null,
            cancellationToken: cancellationToken);

        // 1.5. Universal Game & Emulator Save Discovery (Ludusavi 20,000+ PCGamingWiki DB + Steam-Emu/Repacks + Multi-Drive + Secondary Windows SSDs)
        if (options.IncludeUniversalGameSaveScan &&
            MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Gaming))
        {
            var ludusaviDb = options.LudusaviManifest ?? LudusaviManifestParser.LoadIfCached();
            if (ludusaviDb.IsLoaded)
            {
                var ludusaviService = new LudusaviDiscoveryService(
                    effectiveTokenizer,
                    osUserName: activeContext?.UserName,
                    sourceContextId: sourceContextId);
                ludusaviService.ScanManifestGames(
                    ludusaviDb,
                    options,
                    filterEngine,
                    claimedFiles,
                    claimedRoots,
                    AddItem,
                    statusProgress,
                    cancellationToken,
                    warnings);
            }

            var gameSaveService = new GameSaveDiscoveryService(effectiveTokenizer, ludusaviDb.SteamAppNames, sourceContextId);
            gameSaveService.ScanUniversalGameSaves(
                options,
                filterEngine,
                claimedFiles,
                claimedRoots,
                item =>
                {
                    var normalizedCat = CategoryMapper.Normalize(item.Category);
                    if (MatchesCategoryFilter(options.FilterCategory, normalizedCat))
                    {
                        AddItem(item with { Category = normalizedCat });
                    }
                },
                statusProgress,
                cancellationToken);

            // Also scan secondary Windows user profiles on any checked game drives (e.g. E:\Users\user\...)
            if (isActiveOs && options.SelectedGameDrives is { Count: > 0 })
            {
                ScanSecondaryWindowsGameSaves(
                    options,
                    signatureDb,
                    ludusaviDb,
                    filterEngine,
                    claimedFiles,
                    claimedRoots,
                    AddItem,
                    warnings,
                    statusProgress,
                    cancellationToken);
            }
        }

        // 1.75. User-Pinned Custom Paths (files or folders explicitly marked '+ Keep' take priority over broad Profile/Downloads buckets)
        if (options.CustomPaths is { Count: > 0 })
        {
            statusProgress?.Report("Scanning pinned files & custom folders...");
            foreach (var customPath in options.CustomPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(customPath))
                {
                    continue;
                }

                var customCategory = string.IsNullOrWhiteSpace(options.FilterCategory)
                    ? CategoryMapper.UserData
                    : CategoryMapper.Normalize(options.FilterCategory);
                ScanCustomPath(customPath, options, filterEngine, claimedFiles, AddItem, cancellationToken, customCategory, effectiveTokenizer, sourceContextId);
            }
        }

        if (options.ScopedCustomPaths is { Count: > 0 })
        {
            statusProgress?.Report("Scanning pinned drive folders...");
            foreach (var scoped in options.ScopedCustomPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(scoped.Path))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(sourceContextId) &&
                    !scoped.ContextId.Equals(sourceContextId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var normalizedCat = CategoryMapper.Normalize(scoped.Category);
                if (!MatchesCategoryFilter(options.FilterCategory, normalizedCat))
                {
                    continue;
                }

                ScanCustomPath(scoped.Path, options, filterEngine, claimedFiles, AddItem, cancellationToken, normalizedCat, effectiveTokenizer, sourceContextId);
            }
        }

        // 2. Scan Standard User Profile Folders (Profile & Downloads) & Unclaimed Root Dotfiles (Software)
        if (options.IncludeStandardProfileFolders &&
            (string.IsNullOrWhiteSpace(options.FilterCategory) ||
             MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Profile) ||
             MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Downloads) ||
             MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Software)))
        {
            statusProgress?.Report("Scanning profile folders, downloads & dotfiles...");
            ScanUserProfileAndDotfiles(
                effectiveTokenizer,
                activeContext,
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
                missingFolders,
                cancellationToken);
        }

        // 3. Smart AppData Harvester (Roaming, Local, LocalLow -> Software)
        if (options.IncludeAppDataHarvester &&
            MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Software))
        {
            statusProgress?.Report("Harvesting Software AppData configs (Discord, Chrome, Vegas Pro, etc.)...");
            ScanAppDataHarvester(effectiveTokenizer, activeContext, options, filterEngine, claimedFiles, claimedRoots, AddItem, missingFolders, cancellationToken);
        }

        // 4. Root-Drive Non-Standard User Folders (e.g., C:\Dev, D:\Projects -> User Data)
        if (options.IncludeRootDriveFolders &&
            MatchesCategoryFilter(options.FilterCategory, CategoryMapper.UserData))
        {
            statusProgress?.Report("Checking drive root for user data folders...");
            ScanRootDriveFolders(effectiveTokenizer, activeContext, options, filterEngine, claimedFiles, claimedRoots, AddItem, cancellationToken);
        }

        var categoryDescriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CategoryMapper.Gaming] = "Game saves (official, repacks, Steam-emu, PCGamingWiki 20k+ DB), emulators & mod managers",
            [CategoryMapper.Software] = "Installed apps & AppData configs (Discord, Chrome, Vegas Pro, OBS, VS Code, terminals & utilities)",
            [CategoryMapper.Downloads] = "Your Downloads folder — sort by absolute size, inspect contents, backup or move",
            [CategoryMapper.Profile] = "User profile folders (Documents, Pictures, Videos, Desktop & Saved Games)",
            [CategoryMapper.UserData] = "Custom folders pinned from exploring C:\\ and other drives"
        };

        var categoryOrder = CategoryMapper.OrderedCategories.ToArray();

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
            LoadedSignatures: signatureDb,
            MissingFolders: missingFolders.Count > 0 ? missingFolders : null,
            Warnings: warnings.Count > 0 ? warnings : null);
    }

    private void ScanCuratedSignatures(
        SignatureDatabase signatureDb,
        PathTokenizer tokenizer,
        HashSet<string> protectedSharedRoots,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        bool includeRegistry,
        string? filterCategory,
        string? sourceContextId,
        string? sourceTagSuffix,
        CancellationToken cancellationToken)
    {
        foreach (var sig in signatureDb.Signatures)
        {
            var canonicalCat = CategoryMapper.Normalize(sig.Category);
            if (!MatchesCategoryFilter(filterCategory, canonicalCat))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var discoveredFiles = new List<DiscoveredFileEntry>();
            var matcher = GlobFilterEngine.BuildSignatureMatcher(sig);

            foreach (var rawTokenPath in sig.Paths)
            {
                if (!tokenizer.TryDetokenize(rawTokenPath, out var resolvedPath))
                {
                    continue;
                }

                if (File.Exists(resolvedPath))
                {
                    var normalizedFile = PathTokenizer.NormalizePath(resolvedPath);
                    if (TryBuildFileEntry(tokenizer, normalizedFile, canonicalCat, sig.Id, sig.RepathExtensions, claimedFiles, sourceContextId, out var singleEntry))
                    {
                        discoveredFiles.Add(singleEntry);
                    }
                }
                else if (Directory.Exists(resolvedPath))
                {
                    var normalizedRoot = PathTokenizer.NormalizePath(resolvedPath);
                    if (protectedSharedRoots.Contains(normalizedRoot))
                    {
                        continue;
                    }

                    var addedAny = false;
                    foreach (var file in EnumerateDirectorySafe(normalizedRoot, filterEngine, options.ExcludeCaches, cancellationToken))
                    {
                        var relPath = Path.GetRelativePath(normalizedRoot, file);
                        if (!GlobFilterEngine.MatchesSignature(matcher, relPath))
                        {
                            continue;
                        }

                        if (TryBuildFileEntry(tokenizer, file, canonicalCat, sig.Id, sig.RepathExtensions, claimedFiles, sourceContextId, out var entry))
                        {
                            discoveredFiles.Add(entry);
                            addedAny = true;
                        }
                    }

                    // Only claim the entire root if this signature actually matched files without a narrow include_globs filter;
                    // individual matched files are already deduplicated via claimedFiles.
                    if (addedAny && sig.IncludeGlobs.Count == 0)
                    {
                        claimedRoots.Add(normalizedRoot);
                    }
                }
            }

            var registryTargets = new List<DiscoveredRegistryTarget>();
            if (includeRegistry)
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

            var itemId = string.IsNullOrWhiteSpace(sourceContextId) ? $"sig:{sig.Id}" : $"{sourceContextId}:sig:{sig.Id}";
            var displayName = string.IsNullOrWhiteSpace(sourceTagSuffix) ? sig.Name : $"{sig.Name} [{sourceTagSuffix}]";

            addItem(new DiscoveredItem(
                Id: itemId,
                DisplayName: displayName,
                Category: canonicalCat,
                SourceKind: DiscoverySourceKind.Signature,
                SignatureId: sig.Id,
                TokenizedDisplayPath: displayTokenPath,
                DefaultSelected: true,
                Files: discoveredFiles,
                RegistryTargets: registryTargets,
                SourceContextId: sourceContextId));
        }
    }

    private void ScanSecondaryWindowsGameSaves(
        ScanOptions options,
        SignatureDatabase signatureDb,
        LudusaviManifestDatabase ludusaviDb,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        List<AuditLogEntry> warnings,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        var selectedDrives = options.SelectedGameDrives;
        if (selectedDrives is null || selectedDrives.Count == 0)
        {
            return;
        }

        var secondaryInstances = WindowsInstallationDetector
            .DetectWindowsInstances(selectedDrives)
            .Where(w => !w.IsActiveWindows)
            .ToList();

        foreach (var secWin in secondaryInstances)
        {
            cancellationToken.ThrowIfCancellationRequested();
            statusProgress?.Report($"Scanning game saves in secondary Windows {secWin.DriveLetter} ({secWin.UserName})...");

            var secTokenizer = new PathTokenizer(secWin.DetectedTokens);
            var secProtectedRoots = secTokenizer.BuildProtectedSharedRoots();
            var tagSuffix = $"{secWin.DriveLetter} {secWin.UserName}";

            // 1. Curated Gaming signatures inside secondary Windows profile
            ScanCuratedSignatures(
                signatureDb,
                secTokenizer,
                secProtectedRoots,
                options,
                filterEngine,
                claimedFiles,
                claimedRoots,
                addItem,
                includeRegistry: false,
                filterCategory: CategoryMapper.Gaming,
                sourceContextId: secWin.InstanceId,
                sourceTagSuffix: tagSuffix,
                cancellationToken: cancellationToken);

            // 2. Ludusavi PCGamingWiki saves inside secondary Windows profile
            if (ludusaviDb.IsLoaded)
            {
                var secLudusavi = new LudusaviDiscoveryService(
                    secTokenizer,
                    osUserName: secWin.UserName,
                    sourceContextId: secWin.InstanceId,
                    sourceTagSuffix: tagSuffix);
                secLudusavi.ScanManifestGames(
                    ludusaviDb,
                    options,
                    filterEngine,
                    claimedFiles,
                    claimedRoots,
                    addItem,
                    statusProgress,
                    cancellationToken,
                    warnings);
            }

            // 3. Known Windows game save roots (My Games, Saved Games, Steam userdata, Repacks) on secondary Windows SSD
            var secGameSaveService = new GameSaveDiscoveryService(
                secTokenizer,
                ludusaviDb.SteamAppNames,
                sourceContextId: secWin.InstanceId,
                sourceTagSuffix: tagSuffix);
            secGameSaveService.ScanKnownSaveRootsOnly(
                options,
                filterEngine,
                claimedFiles,
                claimedRoots,
                addItem,
                cancellationToken);
        }
    }

    private void ScanUserProfileAndDotfiles(
        PathTokenizer tokenizer,
        SourceDriveContext? context,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        List<MissingFolderPrompt> missingFolders,
        CancellationToken cancellationToken)
    {
        var sourceContextId = context?.ContextId;
        var driveRoot = context?.DriveRoot ?? (tokenizer.Detokenize("%SYSTEMDRIVE%") + Path.DirectorySeparatorChar);
        var profileTargets = new (string Token, string Label, string Category, bool SelectByDefault)[]
        {
            ("%DOWNLOADS%", "Downloads", CategoryMapper.Downloads, false),
            ("%SAVEDGAMES%", "Saved Games", CategoryMapper.Profile, true),
            ("%DOCUMENTS%", "Documents", CategoryMapper.Profile, false),
            ("%DESKTOP%", "Desktop", CategoryMapper.Profile, false),
            ("%PICTURES%", "Pictures", CategoryMapper.Profile, false),
            ("%VIDEOS%", "Videos", CategoryMapper.Profile, false)
        };

        var foundAnyProfileFolder = false;

        foreach (var (token, label, targetCat, selectByDefault) in profileTargets)
        {
            if (!MatchesCategoryFilter(options.FilterCategory, targetCat))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!tokenizer.TryDetokenize(token, out var dirPath) || !Directory.Exists(dirPath))
            {
                if (targetCat.Equals(CategoryMapper.Downloads, StringComparison.OrdinalIgnoreCase))
                {
                    var checkedSummary = context?.Kind == DriveContextKind.DataDrive
                        ? $"Checked {driveRoot}Downloads and {driveRoot}Users\\*\\Downloads"
                        : $"Checked {(string.IsNullOrWhiteSpace(dirPath) ? $"{driveRoot}Users\\*\\Downloads" : dirPath)}";
                    missingFolders.Add(new MissingFolderPrompt(
                        Category: CategoryMapper.Downloads,
                        TokenName: "%DOWNLOADS%",
                        DisplayName: "Downloads",
                        DriveRoot: driveRoot,
                        CheckedPathsSummary: checkedSummary));
                }
                continue;
            }

            if (targetCat.Equals(CategoryMapper.Profile, StringComparison.OrdinalIgnoreCase))
            {
                foundAnyProfileFolder = true;
            }

            // 1. Loose files directly in the root of Downloads / Documents / Desktop / Pictures / Videos
            var looseFiles = new List<DiscoveredFileEntry>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dirPath, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }))
                {
                    if (TryBuildFileEntry(tokenizer, file, targetCat, null, null, claimedFiles, sourceContextId, out var entry))
                    {
                        looseFiles.Add(entry);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible root files
            }

            if (looseFiles.Count > 0)
            {
                addItem(new DiscoveredItem(
                    Id: $"profile:{token.Trim('%').ToLowerInvariant()}:loose",
                    DisplayName: $"{label} (Loose Files)",
                    Category: targetCat,
                    SourceKind: DiscoverySourceKind.ProfileFolder,
                    SignatureId: null,
                    TokenizedDisplayPath: token,
                    DefaultSelected: selectByDefault,
                    Files: looseFiles,
                    RegistryTargets: [],
                    SourceContextId: sourceContextId));
            }

            // 2. Break out each top-level subfolder so the user can cherry-pick exact folders in Downloads/Documents/etc.
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dirPath, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                });
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var subName = Path.GetFileName(subDir);
                if (filterEngine.ShouldSkipDirectory(subDir, options.ExcludeCaches) ||
                    BackupEngine.IsBackupRootDirectory(subDir) ||
                    IsUnderAnyClaimedRoot(subDir, claimedRoots))
                {
                    continue;
                }

                var subFiles = new List<DiscoveredFileEntry>();
                foreach (var file in EnumerateDirectorySafe(subDir, filterEngine, options.ExcludeCaches, cancellationToken, claimedRoots))
                {
                    if (TryBuildFileEntry(tokenizer, file, targetCat, null, null, claimedFiles, sourceContextId, out var entry))
                    {
                        subFiles.Add(entry);
                    }
                }

                if (subFiles.Count > 0)
                {
                    addItem(new DiscoveredItem(
                        Id: $"profile:{token.Trim('%').ToLowerInvariant()}:{subName.ToLowerInvariant()}",
                        DisplayName: $"{label} / {subName}",
                        Category: targetCat,
                        SourceKind: DiscoverySourceKind.ProfileFolder,
                        SignatureId: null,
                        TokenizedDisplayPath: tokenizer.Tokenize(subDir),
                        DefaultSelected: selectByDefault,
                        Files: subFiles,
                        RegistryTargets: [],
                        SourceContextId: sourceContextId));
                }
            }
        }

        if (!foundAnyProfileFolder &&
            MatchesCategoryFilter(options.FilterCategory, CategoryMapper.Profile))
        {
            missingFolders.Add(new MissingFolderPrompt(
                Category: CategoryMapper.Profile,
                TokenName: "%DOCUMENTS%",
                DisplayName: "Documents / Profile Folder",
                DriveRoot: driveRoot,
                CheckedPathsSummary: $"No Documents, Pictures, Videos, Desktop, or Saved Games folders found on {driveRoot}"));
        }

        // Unclaimed dotfiles and dot-directories directly inside %USERPROFILE%
        if (!tokenizer.TryDetokenize("%USERPROFILE%", out var userProfile) || !Directory.Exists(userProfile))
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

                if (TryBuildFileEntry(tokenizer, file, CategoryMapper.Software, null, null, claimedFiles, sourceContextId, out var entry))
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
                    if (TryBuildFileEntry(tokenizer, file, CategoryMapper.Software, null, null, claimedFiles, sourceContextId, out var entry))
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
                Category: CategoryMapper.Software,
                SourceKind: DiscoverySourceKind.Dotfile,
                SignatureId: null,
                TokenizedDisplayPath: "%USERPROFILE%\\.*",
                DefaultSelected: true,
                Files: extraDotfiles,
                RegistryTargets: [],
                SourceContextId: sourceContextId));
        }
    }

    private void ScanAppDataHarvester(
        PathTokenizer tokenizer,
        SourceDriveContext? context,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        List<MissingFolderPrompt> missingFolders,
        CancellationToken cancellationToken)
    {
        var sourceContextId = context?.ContextId;
        var hives = new (string Token, string HiveLabel)[]
        {
            ("%APPDATA%", "Roaming"),
            ("%LOCALAPPDATA%", "Local"),
            ("%LOCALLOW%", "LocalLow")
        };

        var foundAnyHive = false;
        foreach (var (token, hiveLabel) in hives)
        {
            if (!tokenizer.TryDetokenize(token, out var rootPath) || !Directory.Exists(rootPath))
            {
                continue;
            }

            foundAnyHive = true;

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

                    if (TryBuildFileEntry(tokenizer, file, CategoryMapper.Software, null, null, claimedFiles, sourceContextId, out var entry))
                    {
                        files.Add(entry);
                    }
                }

                if (files.Count > 0)
                {
                    var tokenizedVendor = tokenizer.Tokenize(vendorDir);
                    addItem(new DiscoveredItem(
                        Id: $"appdata:{hiveLabel.ToLowerInvariant()}:{vendorName.ToLowerInvariant()}",
                        DisplayName: $"{vendorName} ({hiveLabel})",
                        Category: CategoryMapper.Software,
                        SourceKind: DiscoverySourceKind.AppDataHarvester,
                        SignatureId: null,
                        TokenizedDisplayPath: tokenizedVendor,
                        DefaultSelected: hiveLabel == "Roaming" && files.Sum(f => f.SizeBytes) <= 50 * 1024 * 1024,
                        Files: files,
                        RegistryTargets: [],
                        SourceContextId: sourceContextId));
                }
            }
        }

        if (!foundAnyHive && context is not null)
        {
            missingFolders.Add(new MissingFolderPrompt(
                Category: CategoryMapper.Software,
                TokenName: "%APPDATA%",
                DisplayName: "AppData / Software Configs",
                DriveRoot: context.DriveRoot,
                CheckedPathsSummary: $"No Windows AppData folders found on {context.DriveRoot}. Point to a portable apps or AppData folder if stored here."));
        }
    }

    private void ScanRootDriveFolders(
        PathTokenizer tokenizer,
        SourceDriveContext? context,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var sourceContextId = context?.ContextId;
        string rootDrive;
        if (context is not null)
        {
            rootDrive = context.DriveRoot;
        }
        else if (tokenizer.TryDetokenize("%SYSTEMDRIVE%", out var sysDriveToken))
        {
            rootDrive = sysDriveToken + Path.DirectorySeparatorChar;
        }
        else
        {
            return;
        }

        if (!Directory.Exists(rootDrive))
        {
            return;
        }

        IEnumerable<string> rootDirs;
        try
        {
            rootDirs = Directory.EnumerateDirectories(rootDrive, "*", new EnumerationOptions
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
            if (StandardSystemRootFolders.Contains(name) ||
                name.StartsWith('$') ||
                name.StartsWith('.') ||
                BackupEngine.IsBackupRootDirectory(dir))
            {
                continue;
            }

            var files = new List<DiscoveredFileEntry>();
            foreach (var file in EnumerateDirectorySafe(dir, filterEngine, options.ExcludeCaches, cancellationToken, claimedRoots, maxFilesPerItem: 10000))
            {
                if (TryBuildFileEntry(tokenizer, file, CategoryMapper.UserData, null, null, claimedFiles, sourceContextId, out var entry))
                {
                    files.Add(entry);
                }
            }

            if (files.Count > 0)
            {
                addItem(new DiscoveredItem(
                    Id: $"root:{rootDrive.TrimEnd('\\', ':').ToLowerInvariant()}:{name.ToLowerInvariant()}",
                    DisplayName: $"{rootDrive}{name}",
                    Category: CategoryMapper.UserData,
                    SourceKind: DiscoverySourceKind.RootDriveFolder,
                    SignatureId: null,
                    TokenizedDisplayPath: tokenizer.Tokenize(dir),
                    DefaultSelected: false,
                    Files: files,
                    RegistryTargets: [],
                    SourceContextId: sourceContextId));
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
        string targetCategory = "AppData & Profile",
        PathTokenizer? tokenizerOverride = null,
        string? sourceContextId = null)
    {
        var tokenizer = tokenizerOverride ?? _tokenizer;
        claimedFiles ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = PathTokenizer.NormalizePath(customPath);
        var files = new List<DiscoveredFileEntry>();

        if (File.Exists(normalized))
        {
            if (TryBuildFileEntry(tokenizer, normalized, targetCategory, null, null, claimedFiles, sourceContextId, out var single))
            {
                files.Add(single);
            }
        }
        else if (Directory.Exists(normalized))
        {
            foreach (var file in EnumerateDirectorySafe(normalized, filterEngine, options.ExcludeCaches, cancellationToken))
            {
                if (TryBuildFileEntry(tokenizer, file, targetCategory, null, null, claimedFiles, sourceContextId, out var entry))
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
            TokenizedDisplayPath: tokenizer.Tokenize(normalized),
            DefaultSelected: true,
            Files: files,
            RegistryTargets: [],
            SourceContextId: sourceContextId);

        addItem?.Invoke(item);
        return item;
    }

    private static bool MatchesCategoryFilter(string? filterCategory, string itemCategory) =>
        string.IsNullOrWhiteSpace(filterCategory) ||
        CategoryMapper.Normalize(filterCategory).Equals(CategoryMapper.Normalize(itemCategory), StringComparison.OrdinalIgnoreCase);

    private static bool TryBuildFileEntry(
        PathTokenizer tokenizer,
        string filePath,
        string category,
        string? signatureId,
        IReadOnlyCollection<string>? signatureRepathExts,
        HashSet<string> claimedFiles,
        string? sourceContextId,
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

            var tokenized = tokenizer.Tokenize(normalized);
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
                RepathEligible: repathEligible,
                SourceInstanceId: sourceContextId);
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

            if (BackupEngine.IsBackupRootDirectory(currentDir))
            {
                continue;
            }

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
