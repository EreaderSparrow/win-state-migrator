using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Universal game &amp; emulator save discovery engine:
/// 1. Official launchers (Steam userdata, Ubisoft savegames, Saved Games, Documents\My Games, publisher folders)
/// 2. Unofficial / standalone / repack / Steam-emulator save stores (Public\Documents, ProgramData, AppData, LocalAppData)
/// 3. 2-stage heuristic drive scanner across user-selected drives (e.g., C:\, D:\, E:\) for portable/in-folder game saves &amp; emulators.
/// </summary>
public sealed class GameSaveDiscoveryService
{
    public const string GameSavesCategory = CategoryMapper.Gaming;
    public const string EmulatorsCategory = CategoryMapper.Gaming;

    private const long MaxSingleSaveFileBytes = 256L * 1024 * 1024; // 256 MB cap prevents accidentally capturing game archives/ISOs
    private const long MaxBytesPerDiscoveredItem = 2L * 1024 * 1024 * 1024; // 2 GB cap per heuristic item
    private const int MaxFilesPerDiscoveredItem = 15_000;

    private static readonly HashSet<string> SkippedDriveRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users",
        "PerfLogs", "Recovery", "$Recycle.Bin", "$WinREAgent", "System Volume Information",
        "Documents and Settings", "Config.Msi", "MSOCache", "Intel", "AMD", "NVIDIA",
        "OneDriveTemp", "Windows.old", "WinStateBackups"
    };

    private static readonly HashSet<string> SkippedSubdirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".venv", "venv", "__pycache__", "downloading", "temp", "tmp",
        "shadercache", "shader_cache", "DXCache", "GLCache", "D3DSCache", "workshop", "redist",
        "_CommonRedist", "DirectX", "DotNet", "VCRedist", "Installer", "Installers", "Logs",
        "logs", "CrashDumps", "Crashpad", "Cache", "WebCache", "GPUCache", "Code Cache",
        "Movies", "Videos", "Cinematics", "Audio", "Sound", "Sounds", "Music", "Textures",
        "Assets", "Content", "Paks", "Bundles", "StreamingAssets", "Data", "Localization",
        "WinStateBackups"
    };

    private static readonly HashSet<string> KnownGameLibraryRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Games", "PC Games", "Game", "SteamLibrary", "Steam", "Epic Games", "GOG Games",
        "GOG Galaxy", "XboxGames", "Origin Games", "EA Games", "Ubisoft", "Battle.net",
        "Riot Games", "Emulators", "Emulation", "ROMS", "Repacks", "FitGirl", "ElAmigos",
        "Installed Games", "Portable Games", "Cracked Games", "Standalone Games"
    };

    private static readonly HashSet<string> PortableEmulatorExeMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "rpcs3.exe", "pcsx2.exe", "pcsx2-qt.exe", "dolphin.exe", "ryujinx.exe", "yuzu.exe",
        "suyu.exe", "sudachi.exe", "citron.exe", "citra-qt.exe", "azahar.exe", "cemu.exe",
        "xenia.exe", "xenia_canary.exe", "ppssppwindows64.exe", "ppssppwindows.exe",
        "retroarch.exe", "duckstation-qt-x64-ReleaseLTCG.exe", "duckstation-nogui-x64-ReleaseLTCG.exe",
        "melonDS.exe", "mGBA.exe", "vita3k.exe", "shadPS4.exe", "Project64.exe", "snes9x-x64.exe",
        "Mesen.exe", "flycast.exe"
    };

    private static readonly HashSet<string> SteamEmuMarkerFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam_emu.ini", "codex.ini", "rune.ini", "tenoke.ini", "SmartSteamEmu.ini",
        "flt.ini", "ALI213.ini", "3DMGAME.ini", "local_save.txt", "OnlineFix.ini",
        "goldberg_emulator.dll", "steam_api64.cdx", "steam_api.cdx", "CPY.ini",
        "skidrow.ini", "hoodlum.ini", "empress.ini", "valve.ini", "rld.ini", "portable.txt",
        "retroarch.cfg"
    };

    private static readonly HashSet<string> SaveDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "saves", "savedata", "save_data", "savegame", "savegames", "save_games",
        "savedgames", "saved_games", "userdata", "remote",
        "steam_settings", "GSE Saves", "Goldberg SteamEmu Saves", "CODEX", "RUNE",
        "EMPRESS", "OnlineFix", "SmartSteamEmu", "FLT", "TENOKE", "CPY_SAVES",
        "ALI213", "3DMGAME", "RLD!", "SKIDROW", "HOODLUM", "RAZOR1911", "PLAZA",
        "Chronos", "OfflineStorage", "UserData"
    };

    private static readonly HashSet<string> EmulatorOnlySaveDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "slot", "slots", "memcards", "sstates", "states", "savestates", "battery", "profile", "profiles"
    };

    private static readonly HashSet<string> NonGameAppFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thunderbird", "Mozilla", "Firefox", "Waterfox", "Chrome", "Chromium", "Edge", "Brave",
        "Vivaldi", "Opera", "Discord", "Telegram", "Slack", "OBS", "obs-studio", "VLC",
        "HandBrake", "LibreOffice", "OpenOffice", "Blender", "GIMP", "7-Zip", "WinRAR",
        "VS Code", "Visual Studio", "Docker", "VMware", "VirtualBox", "Backups", "Backup",
        "Drivers", "WinStateBackups"
    };

    private static readonly HashSet<string> NonGameExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup.exe", "install.exe", "uninstall.exe", "unins000.exe", "unins001.exe",
        "updater.exe", "update.exe", "crashreporter.exe", "crashpad_handler.exe",
        "thunderbird.exe", "firefox.exe", "chrome.exe", "msedge.exe", "brave.exe",
        "opera.exe", "vlc.exe", "7z.exe", "7zfm.exe", "winrar.exe", "obs64.exe",
        "discord.exe", "telegram.exe", "code.exe", "notepad++.exe"
    };

    private static readonly HashSet<string> RejectedNonGameFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "places.sqlite", "cert9.db", "key4.db", "prefs.js", "cookies.sqlite",
        "favicons.sqlite", "abook.mab", "history.mab", "global-messages-db.sqlite"
    };

    private static readonly HashSet<string> ExplicitSaveFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sav", ".save", ".sl2", ".srm", ".mcr", ".mcd", ".ps2", ".gci", ".dsv",
        ".ess", ".fos", ".skse", ".f4se", ".sav0", ".sav1", ".sav2", ".sav3",
        ".slot", ".sstate", ".state", ".eep", ".fla", ".sra", ".mpk", ".vmu",
        ".dat", ".json", ".ini", ".cfg", ".xml", ".toml", ".yaml", ".yml", ".txt", ".bin"
    };

    private static readonly HashSet<string> StandaloneSaveExtensionsOutsideSaveDir = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sav", ".save", ".sl2", ".srm", ".mcr", ".mcd", ".ps2", ".gci", ".dsv",
        ".ess", ".fos", ".skse", ".f4se"
    };

    private static readonly HashSet<string> RejectedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".pdb", ".msi", ".msix", ".so", ".dylib",
        ".pak", ".vpk", ".bsa", ".ba2", ".rpf", ".forge", ".cas", ".ucas", ".utoc",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".bik", ".bk2", ".webm",
        ".wem", ".bnk", ".fsb", ".pck", ".ogg", ".wav", ".mp3", ".flac",
        ".iso", ".cso", ".chd", ".nsp", ".xci", ".rvz", ".cia", ".3ds", ".nds", ".gba", ".gbc", ".gb", ".nes", ".sfc", ".smc", ".z64", ".n64", ".v64", ".pbp", ".wua", ".wux", ".wud",
        ".dds", ".tga", ".png", ".jpg", ".jpeg", ".bmp", ".psd", ".hdr", ".exr",
        ".uasset", ".umap", ".unity3d", ".resS", ".assets", ".resource",
        ".7z", ".rar", ".zip", ".tar", ".gz", ".cab", ".vdf", ".log", ".dmp", ".mdmp",
        ".msf", ".mab", ".eml", ".mbox", ".pst", ".ost"
    };

    private static readonly (string TokenPath, string Label, string SourceTag, bool SplitChildren)[] KnownGameSaveRoots =
    [
        // Unofficial / Repack / Steam-Emulator Save Roots (FitGirl, ElAmigos, CODEX, RUNE, Goldberg, OnlineFix, EMPRESS, etc.)
        ("%PUBLICDOCUMENTS%\\Steam\\CODEX", "CODEX SteamEmu Saves (Public)", "Steam Emu", true),
        ("%PUBLICDOCUMENTS%\\Steam\\RUNE", "RUNE SteamEmu Saves (Public)", "Steam Emu", true),
        ("%PUBLICDOCUMENTS%\\OnlineFix", "OnlineFix Game Saves (Public)", "OnlineFix", true),
        ("%PUBLICDOCUMENTS%\\EMPRESS", "EMPRESS Game Saves (Public)", "Steam Emu", true),
        ("%PUBLICDOCUMENTS%\\uPlay", "Ubisoft / uPlay Repack Saves (Public)", "Repack", true),
        ("%PUBLICDOCUMENTS%\\Social Club", "Rockstar Social Club Saves (Public)", "Repack", true),
        ("%PUBLICDOCUMENTS%\\CPY_SAVES", "CPY Game Saves (Public)", "Steam Emu", true),
        ("%PUBLICDOCUMENTS%\\Goldberg SteamEmu Saves", "Goldberg SteamEmu Saves (Public)", "Steam Emu", true),

        ("%PROGRAMDATA%\\Steam", "ProgramData SteamEmu Saves", "Steam Emu", true),
        ("%PROGRAMDATA%\\Socialclub", "ProgramData SocialClub Saves", "Repack", true),
        ("%PROGRAMDATA%\\Orbit", "ProgramData Orbit / Ubisoft Saves", "Repack", true),
        ("%PROGRAMDATA%\\Goldberg SteamEmu Saves", "ProgramData Goldberg Saves", "Steam Emu", true),
        ("%PROGRAMDATA%\\EMPRESS", "ProgramData EMPRESS Saves", "Steam Emu", true),

        ("%APPDATA%\\Goldberg SteamEmu Saves", "Goldberg SteamEmu Saves", "Steam Emu", true),
        ("%APPDATA%\\GSE Saves", "GSE (Goldberg Fork) Saves", "Steam Emu", true),
        ("%APPDATA%\\SmartSteamEmu", "SmartSteamEmu Saves", "Steam Emu", true),
        ("%APPDATA%\\Steam\\CODEX", "CODEX Saves (AppData)", "Steam Emu", true),
        ("%APPDATA%\\EMPRESS", "EMPRESS Saves (AppData)", "Steam Emu", true),
        ("%APPDATA%\\SKIDROW", "SKIDROW Saves (AppData)", "Steam Emu", true),
        ("%APPDATA%\\CPY_SAVES", "CPY Saves (AppData)", "Steam Emu", true),
        ("%APPDATA%\\FLT", "FLT (Fairlight) Saves", "Steam Emu", true),
        ("%APPDATA%\\TENOKE", "TENOKE Saves", "Steam Emu", true),
        ("%APPDATA%\\HOODLUM", "HOODLUM Saves", "Steam Emu", true),
        ("%APPDATA%\\RAZOR1911", "RAZOR1911 Saves", "Steam Emu", true),
        ("%APPDATA%\\3DMGAME", "3DMGAME Saves", "Steam Emu", true),
        ("%APPDATA%\\ALI213", "ALI213 Saves", "Steam Emu", true),
        ("%APPDATA%\\RLD!", "RELOADED Saves", "Steam Emu", true),

        ("%LOCALAPPDATA%\\SKIDROW", "SKIDROW Saves (LocalAppData)", "Steam Emu", true),
        ("%LOCALAPPDATA%\\FLT", "FLT Saves (LocalAppData)", "Steam Emu", true),
        ("%LOCALAPPDATA%\\TENOKE", "TENOKE Saves (LocalAppData)", "Steam Emu", true),
        ("%LOCALAPPDATA%\\Goldberg SteamEmu Saves", "Goldberg Saves (LocalAppData)", "Steam Emu", true),
        ("%LOCALAPPDATA%\\GSE Saves", "GSE Saves (LocalAppData)", "Steam Emu", true),

        // Official & Standard Windows Game Save Folders
        ("%SAVEDGAMES%", "Saved Games", "Saved Games", true),
        ("%DOCUMENTS%\\My Games", "My Games", "Documents", true),
        ("%DOCUMENTS%\\Rockstar Games", "Rockstar Games", "Publisher", true),
        ("%DOCUMENTS%\\Electronic Arts", "Electronic Arts", "Publisher", true),
        ("%DOCUMENTS%\\EA Games", "EA Games", "Publisher", true),
        ("%DOCUMENTS%\\Paradox Interactive", "Paradox Interactive", "Publisher", true),
        ("%DOCUMENTS%\\Sports Interactive", "Sports Interactive", "Publisher", true),
        ("%DOCUMENTS%\\KoeiTecmo", "Koei Tecmo", "Publisher", true),
        ("%DOCUMENTS%\\Capcom", "Capcom", "Publisher", true),
        ("%DOCUMENTS%\\Bandai Namco", "Bandai Namco", "Publisher", true),
        ("%DOCUMENTS%\\Square Enix", "Square Enix", "Publisher", true),
        ("%DOCUMENTS%\\Ubisoft", "Ubisoft", "Publisher", true),
        ("%DOCUMENTS%\\WB Games", "WB Games", "Publisher", true),
        ("%DOCUMENTS%\\2K", "2K Games", "Publisher", true),

        // Official Launchers (Steam userdata & Ubisoft Connect)
        ("%PROGRAMFILESX86%\\Steam\\userdata", "Steam Userdata Saves", "Steam", false),
        ("%PROGRAMFILES%\\Steam\\userdata", "Steam Userdata Saves (64-bit)", "Steam", false),
        ("%PROGRAMFILESX86%\\Ubisoft\\Ubisoft Game Launcher\\savegames", "Ubisoft Connect Savegames", "Ubisoft", false)
    ];

    private readonly PathTokenizer _tokenizer;
    private readonly IReadOnlyDictionary<int, string> _steamAppNames;
    private readonly LudusaviDiscoveryService _ludusaviService;
    private readonly string? _sourceContextId;
    private readonly string? _sourceTagSuffix;

    public GameSaveDiscoveryService(
        PathTokenizer tokenizer,
        IReadOnlyDictionary<int, string>? steamAppNames = null,
        string? sourceContextId = null,
        string? sourceTagSuffix = null)
    {
        _tokenizer = tokenizer;
        _steamAppNames = steamAppNames ?? new Dictionary<int, string>();
        _sourceContextId = sourceContextId;
        _sourceTagSuffix = sourceTagSuffix;
        _ludusaviService = new LudusaviDiscoveryService(tokenizer, sourceContextId: sourceContextId, sourceTagSuffix: sourceTagSuffix);
    }

    public static IReadOnlyList<string> GetAvailableFixedAndRemovableDrives()
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
                .Select(d => d.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [@"C:\"];
        }
    }

    public void ScanUniversalGameSaves(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        // Phase A: Known system-wide game save roots (official, Steam-emu, repacks, My Games, Saved Games, Public\Documents, ProgramData)
        statusProgress?.Report("Scanning official, repack & Steam-emulator game save roots...");
        ScanKnownSaveRoots(options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);

        // Phase B: Multi-drive heuristic scanner across user-selected drives (e.g. C:\, D:\, E:\)
        var drivesToScan = options.SelectedGameDrives ?? GetDefaultGameScanDrives();

        foreach (var rawDrive in drivesToScan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawDrive))
            {
                continue;
            }

            var driveRoot = EnsureTrailingSlash(rawDrive.Trim());
            if (!Directory.Exists(driveRoot))
            {
                continue;
            }

            statusProgress?.Report($"Scanning drive {driveRoot} for portable game & emulator saves...");
            ScanDriveForPortableSaves(driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
        }
    }

    public void ScanKnownSaveRootsOnly(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        ScanKnownSaveRoots(options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
    }

    private IReadOnlyList<string> GetDefaultGameScanDrives()
    {
        var sysDrive = _tokenizer.Detokenize("%SYSTEMDRIVE%") + Path.DirectorySeparatorChar;
        return [sysDrive];
    }

    private void ScanKnownSaveRoots(
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        foreach (var (tokenPath, label, sourceTag, splitChildren) in KnownGameSaveRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_tokenizer.TryDetokenize(tokenPath, out var resolved) || !Directory.Exists(resolved))
            {
                continue;
            }

            var normalizedRoot = PathTokenizer.NormalizePath(resolved);
            if (IsUnderAnyRoot(normalizedRoot, claimedRoots))
            {
                continue;
            }

            var effectiveTag = string.IsNullOrWhiteSpace(_sourceTagSuffix)
                ? sourceTag
                : $"{sourceTag} • {_sourceTagSuffix}";

            if (splitChildren)
            {
                var subDirs = SafeEnumerateDirectories(normalizedRoot);
                var looseSigId = $"gamesave:{SanitizeId(label)}";
                var looseFiles = CollectSaveFilesInDirectory(
                    normalizedRoot,
                    recursive: false,
                    filterEngine,
                    options.ExcludeCaches,
                    claimedFiles,
                    GameSavesCategory,
                    looseSigId,
                    requireExplicitSaveExt: false,
                    cancellationToken);

                if (looseFiles.Count > 0)
                {
                    var itemId = string.IsNullOrWhiteSpace(_sourceContextId)
                        ? $"gamesave:{SanitizeId(label)}:root"
                        : $"{_sourceContextId}:gamesave:{SanitizeId(label)}:root";
                    addItem(new DiscoveredItem(
                        Id: itemId,
                        DisplayName: $"{label} [{effectiveTag}]",
                        Category: GameSavesCategory,
                        SourceKind: DiscoverySourceKind.GameSaveHeuristic,
                        SignatureId: looseSigId,
                        TokenizedDisplayPath: tokenPath,
                        DefaultSelected: true,
                        Files: looseFiles,
                        RegistryTargets: [],
                        SourceContextId: _sourceContextId));
                }

                foreach (var childDir in subDirs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var childName = Path.GetFileName(childDir);
                    if (SkippedSubdirNames.Contains(childName) || IsUnderAnyRoot(childDir, claimedRoots))
                    {
                        continue;
                    }

                    var sigId = $"gamesave:{SanitizeId(sourceTag)}:{SanitizeId(childName)}";
                    var childFiles = CollectSaveFilesInDirectory(
                        childDir,
                        recursive: true,
                        filterEngine,
                        options.ExcludeCaches,
                        claimedFiles,
                        GameSavesCategory,
                        sigId,
                        requireExplicitSaveExt: false,
                        cancellationToken);

                    if (childFiles.Count > 0)
                    {
                        claimedRoots.Add(PathTokenizer.NormalizePath(childDir));
                        var resolvedLabel = ResolveAppIdDisplayName(childName, effectiveTag);
                        var itemId = string.IsNullOrWhiteSpace(_sourceContextId) ? sigId : $"{_sourceContextId}:{sigId}";
                        addItem(new DiscoveredItem(
                            Id: itemId,
                            DisplayName: resolvedLabel,
                            Category: GameSavesCategory,
                            SourceKind: DiscoverySourceKind.GameSaveHeuristic,
                            SignatureId: sigId,
                            TokenizedDisplayPath: _tokenizer.Tokenize(childDir),
                            DefaultSelected: true,
                            Files: childFiles,
                            RegistryTargets: [],
                            SourceContextId: _sourceContextId));
                    }
                }

                claimedRoots.Add(normalizedRoot);
            }
            else
            {
                claimedRoots.Add(normalizedRoot);
                var sigId = $"gamesave:{SanitizeId(label)}";
                var files = CollectSaveFilesInDirectory(
                    normalizedRoot,
                    recursive: true,
                    filterEngine,
                    options.ExcludeCaches,
                    claimedFiles,
                    GameSavesCategory,
                    sigId,
                    requireExplicitSaveExt: false,
                    cancellationToken);

                if (files.Count > 0)
                {
                    var itemId = string.IsNullOrWhiteSpace(_sourceContextId) ? sigId : $"{_sourceContextId}:{sigId}";
                    addItem(new DiscoveredItem(
                        Id: itemId,
                        DisplayName: $"{label} [{effectiveTag}]",
                        Category: GameSavesCategory,
                        SourceKind: DiscoverySourceKind.GameSaveHeuristic,
                        SignatureId: sigId,
                        TokenizedDisplayPath: tokenPath,
                        DefaultSelected: true,
                        Files: files,
                        RegistryTargets: [],
                        SourceContextId: _sourceContextId));
                }
            }
        }
    }

    private void ScanDriveForPortableSaves(
        string driveRoot,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        // Stage 1: Inspect top-level folders on the drive (skip OS/system folders)
        foreach (var topDir in SafeEnumerateDirectories(driveRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(topDir);
            if (SkippedDriveRootFolders.Contains(name) ||
                SkippedSubdirNames.Contains(name) ||
                name.StartsWith('$') ||
                name.StartsWith('.'))
            {
                continue;
            }

            // Special case: SteamLibrary on a secondary drive (e.g. D:\SteamLibrary\steamapps\common)
            var steamCommon = Path.Combine(topDir, "steamapps", "common");
            if (Directory.Exists(steamCommon))
            {
                foreach (var gameDir in SafeEnumerateDirectories(steamCommon))
                {
                    InspectCandidateGameOrEmulatorDir(gameDir, driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
                }
                continue;
            }

            // If this looks like a games/emulators library folder (or any user folder on non-system drive), scan up to depth 2 inside it
            var maxSubDepth = KnownGameLibraryRootNames.Contains(name) ? 2 : 1;
            DiscoverCandidateRoots(topDir, currentDepth: 0, maxDepth: maxSubDepth, driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
        }
    }

    private void DiscoverCandidateRoots(
        string dir,
        int currentDepth,
        int maxDepth,
        string driveRoot,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dirName = Path.GetFileName(dir);
        if (SkippedSubdirNames.Contains(dirName) ||
            NonGameAppFolderNames.Contains(dirName) ||
            BackupEngine.IsBackupRootDirectory(dir) ||
            IsUnderAnyRoot(dir, claimedRoots))
        {
            return;
        }

        if (LooksLikeGameOrEmulatorRoot(dir, out var isEmulator, out var detectedSourceTag))
        {
            // Check for per-game .ludusavi.yaml secondary manifest first
            _ludusaviService.TryScanSecondaryManifest(dir, options, filterEngine, claimedFiles, addItem, cancellationToken);
            ExtractSavesFromCandidateRoot(dir, isEmulator, detectedSourceTag, driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
            return;
        }

        if (currentDepth >= maxDepth)
        {
            return;
        }

        foreach (var child in SafeEnumerateDirectories(dir))
        {
            DiscoverCandidateRoots(child, currentDepth + 1, maxDepth, driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
        }
    }

    private void InspectCandidateGameOrEmulatorDir(
        string dir,
        string driveRoot,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        if (LooksLikeGameOrEmulatorRoot(dir, out var isEmulator, out var sourceTag))
        {
            ExtractSavesFromCandidateRoot(dir, isEmulator, sourceTag, driveRoot, options, filterEngine, claimedFiles, claimedRoots, addItem, cancellationToken);
        }
    }

    private static bool LooksLikeGameOrEmulatorRoot(string dir, out bool isEmulator, out string sourceTag)
    {
        isEmulator = false;
        sourceTag = "Portable";

        var dirName = Path.GetFileName(dir);
        if (NonGameAppFolderNames.Contains(dirName))
        {
            return false;
        }

        try
        {
            var hasGameExe = false;
            var hasStandaloneSave = false;
            foreach (var file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { IgnoreInaccessible = true }))
            {
                var fileName = Path.GetFileName(file);
                if (PortableEmulatorExeMarkers.Contains(fileName) ||
                    fileName.Equals("retroarch.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    isEmulator = true;
                    sourceTag = "Portable Emulator";
                    return true;
                }

                if (SteamEmuMarkerFiles.Contains(fileName) ||
                    fileName.Equals(".ludusavi.yaml", StringComparison.OrdinalIgnoreCase))
                {
                    sourceTag = "Steam Emu / Repack";
                    return true;
                }

                if (StandaloneSaveExtensionsOutsideSaveDir.Contains(Path.GetExtension(fileName)))
                {
                    hasStandaloneSave = true;
                }

                if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !NonGameExeNames.Contains(fileName))
                {
                    hasGameExe = true;
                }
            }

            if (hasStandaloneSave)
            {
                sourceTag = "In-Folder Save";
                return true;
            }

            // Check immediate subdirectories (and 1 level deeper for Unreal/Unity Binaries or Saved\SaveGames)
            foreach (var subDir in SafeEnumerateDirectories(dir))
            {
                var subName = Path.GetFileName(subDir);
                if (NonGameAppFolderNames.Contains(subName))
                {
                    continue;
                }

                if (subName.Equals("dev_hdd0", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("memcards", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("sstates", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("nand", StringComparison.OrdinalIgnoreCase))
                {
                    isEmulator = true;
                    sourceTag = "Portable Emulator";
                    return true;
                }

                if (hasGameExe && SaveDirectoryNames.Contains(subName))
                {
                    sourceTag = "In-Folder Save";
                    return true;
                }

                if (hasGameExe && !SkippedSubdirNames.Contains(subName))
                {
                    foreach (var grandChild in SafeEnumerateDirectories(subDir))
                    {
                        var gcName = Path.GetFileName(grandChild);
                        if (SaveDirectoryNames.Contains(gcName) ||
                            IsSaveDirectoryMatch(gcName, grandChild, isEmulator: false))
                        {
                            sourceTag = "In-Folder Save";
                            return true;
                        }
                    }
                }
            }

            // Never treat an arbitrary folder as a game just because it contains an .exe
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void ExtractSavesFromCandidateRoot(
        string candidateRoot,
        bool isEmulator,
        string sourceTag,
        string driveRoot,
        ScanOptions options,
        GlobFilterEngine filterEngine,
        HashSet<string> claimedFiles,
        List<string> claimedRoots,
        Action<DiscoveredItem> addItem,
        CancellationToken cancellationToken)
    {
        var category = isEmulator ? EmulatorsCategory : GameSavesCategory;
        var gameName = Path.GetFileName(candidateRoot);
        var driveLetter = driveRoot.TrimEnd('\\', '/');
        var sigId = $"{(isEmulator ? "emu" : "gamesave")}:{driveLetter.TrimEnd(':').ToLowerInvariant()}:{SanitizeId(gameName)}";

        var discoveredFiles = new List<DiscoveredFileEntry>();
        long totalBytes = 0;

        // 1. Check root-level standalone save files (e.g. .sav, .sl2, .srm) & Steam-emu marker .ini files
        try
        {
            foreach (var file in Directory.EnumerateFiles(candidateRoot, "*", new EnumerationOptions { IgnoreInaccessible = true }))
            {
                var ext = Path.GetExtension(file);
                var name = Path.GetFileName(file);
                if (StandaloneSaveExtensionsOutsideSaveDir.Contains(ext) || SteamEmuMarkerFiles.Contains(name))
                {
                    if (TryAddSaveFile(file, category, sigId, claimedFiles, ref totalBytes, discoveredFiles))
                    {
                        if (discoveredFiles.Count >= MaxFilesPerDiscoveredItem || totalBytes >= MaxBytesPerDiscoveredItem)
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore inaccessible files
        }

        // 2. Recurse up to depth 5 looking ONLY for save-named subdirectories
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((candidateRoot, 0));

        while (stack.Count > 0 && discoveredFiles.Count < MaxFilesPerDiscoveredItem && totalBytes < MaxBytesPerDiscoveredItem)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, depth) = stack.Pop();
            if (depth >= 5)
            {
                continue;
            }

            foreach (var subDir in SafeEnumerateDirectories(current))
            {
                var subName = Path.GetFileName(subDir);
                if (SkippedSubdirNames.Contains(subName) ||
                    NonGameAppFolderNames.Contains(subName) ||
                    filterEngine.ShouldSkipDirectory(subDir, options.ExcludeCaches))
                {
                    continue;
                }

                if (IsSaveDirectoryMatch(subName, subDir, isEmulator))
                {
                    var saveFiles = CollectSaveFilesInDirectory(
                        subDir,
                        recursive: true,
                        filterEngine,
                        options.ExcludeCaches,
                        claimedFiles,
                        category,
                        sigId,
                        requireExplicitSaveExt: false,
                        cancellationToken,
                        maxFiles: MaxFilesPerDiscoveredItem - discoveredFiles.Count,
                        maxBytes: MaxBytesPerDiscoveredItem - totalBytes);

                    foreach (var sf in saveFiles)
                    {
                        discoveredFiles.Add(sf);
                        totalBytes += sf.SizeBytes;
                    }
                }
                else if (depth + 1 < 4)
                {
                    // Continue searching shallow game engine subdirs (e.g. Binaries\Win64\steam_settings or Engine\Saved)
                    stack.Push((subDir, depth + 1));
                }
            }
        }

        if (discoveredFiles.Count == 0)
        {
            return;
        }

        addItem(new DiscoveredItem(
            Id: sigId,
            DisplayName: $"{gameName} [{sourceTag} • {driveLetter}]",
            Category: category,
            SourceKind: isEmulator ? DiscoverySourceKind.EmulatorPortable : DiscoverySourceKind.GameSaveHeuristic,
            SignatureId: sigId,
            TokenizedDisplayPath: _tokenizer.Tokenize(candidateRoot),
            DefaultSelected: true,
            Files: discoveredFiles,
            RegistryTargets: []));
    }

    private static bool IsSaveDirectoryMatch(string dirName, string fullPath, bool isEmulator = false)
    {
        if (SaveDirectoryNames.Contains(dirName))
        {
            return true;
        }

        if (isEmulator && EmulatorOnlySaveDirectoryNames.Contains(dirName))
        {
            return true;
        }

        var normalized = fullPath.Replace('/', '\\');
        return normalized.EndsWith("\\dev_hdd0\\home", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("\\nand\\user\\save", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("\\bis\\user\\save", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("\\Saved\\SaveGames", StringComparison.OrdinalIgnoreCase);
    }

    private List<DiscoveredFileEntry> CollectSaveFilesInDirectory(
        string rootDir,
        bool recursive,
        GlobFilterEngine filterEngine,
        bool excludeCaches,
        HashSet<string> claimedFiles,
        string category,
        string signatureId,
        bool requireExplicitSaveExt,
        CancellationToken cancellationToken,
        int maxFiles = MaxFilesPerDiscoveredItem,
        long maxBytes = MaxBytesPerDiscoveredItem)
    {
        var results = new List<DiscoveredFileEntry>();
        long runningBytes = 0;

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0 && results.Count < maxFiles && runningBytes < maxBytes)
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

            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                if (RejectedNonGameFileNames.Contains(fileName))
                {
                    continue;
                }

                var ext = Path.GetExtension(file);
                if (RejectedAssetExtensions.Contains(ext))
                {
                    continue;
                }

                if (requireExplicitSaveExt && !ExplicitSaveFileExtensions.Contains(ext))
                {
                    continue;
                }

                if (TryAddSaveFile(file, category, signatureId, claimedFiles, ref runningBytes, results))
                {
                    if (results.Count >= maxFiles || runningBytes >= maxBytes)
                    {
                        break;
                    }
                }
            }

            if (recursive)
            {
                foreach (var sub in SafeEnumerateDirectories(current))
                {
                    var subName = Path.GetFileName(sub);
                    if (!SkippedSubdirNames.Contains(subName))
                    {
                        stack.Push(sub);
                    }
                }
            }
        }

        return results;
    }

    private bool TryAddSaveFile(
        string filePath,
        string category,
        string signatureId,
        HashSet<string> claimedFiles,
        ref long runningBytes,
        List<DiscoveredFileEntry> targetList)
    {
        var normalized = PathTokenizer.NormalizePath(filePath);
        try
        {
            var info = new FileInfo(normalized);
            if (!info.Exists || info.Length > MaxSingleSaveFileBytes)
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

            targetList.Add(new DiscoveredFileEntry(
                SourceAbsolutePath: normalized,
                TokenizedDestination: tokenized,
                RelativeArchivePath: archiveRel,
                Category: category,
                SignatureId: signatureId,
                SizeBytes: info.Length,
                LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                RepathEligible: repathEligible,
                SourceInstanceId: _sourceContextId));

            runningBytes += info.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            });
        }
        catch
        {
            return [];
        }
    }

    private static bool IsUnderAnyRoot(string candidatePath, IReadOnlyList<string> roots)
    {
        var normalized = PathTokenizer.NormalizePath(candidatePath);
        foreach (var root in roots)
        {
            if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private string ResolveAppIdDisplayName(string folderName, string sourceTag)
    {
        if (int.TryParse(folderName, out var appId) && _steamAppNames.TryGetValue(appId, out var gameTitle))
        {
            return $"{gameTitle} ({appId}) [{sourceTag}]";
        }

        return $"{folderName} [{sourceTag}]";
    }

    private static string EnsureTrailingSlash(string drive)
    {
        if (drive.Length == 1 && char.IsLetter(drive[0]))
        {
            return $"{char.ToUpperInvariant(drive[0])}:\\";
        }

        if (drive.Length == 2 && char.IsLetter(drive[0]) && drive[1] == ':')
        {
            return $"{char.ToUpperInvariant(drive[0])}:\\";
        }

        return drive.EndsWith(Path.DirectorySeparatorChar) ? drive : drive + Path.DirectorySeparatorChar;
    }

    private static string SanitizeId(string value)
    {
        var chars = value.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var joined = new string(chars);
        while (joined.Contains("--", StringComparison.Ordinal))
        {
            joined = joined.Replace("--", "-", StringComparison.Ordinal);
        }

        return joined.Trim('-');
    }
}
