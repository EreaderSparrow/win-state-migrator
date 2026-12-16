using WinStateMigrator.Core.Services;

namespace WinStateMigrator.Core.Models;

public enum GitHubAutoUpdateMode
{
    AutoInstallOnLaunch,
    PromptBeforeInstall,
    ManualOnly
}

public sealed record AppSettings
{
    // 1. Startup & Window
    public bool LaunchWithWindows { get; init; } = false;
    public bool StartMinimizedOnBoot { get; init; } = false;
    public bool RunHeadlessTrayOnStartup { get; init; } = true;
    public bool CloseButtonMinimizesToTray { get; init; } = false;
    public bool AlwaysPromoteNewTrayIcons { get; init; } = false;
    public string DefaultStartupSectionKey { get; init; } = CategoryMapper.Gaming;
    public bool ShowTerminalOnStartup { get; init; } = true;
    public int MaxTerminalLines { get; init; } = 600;

    // 2. GitHub Auto-Updates
    public GitHubAutoUpdateMode AutoUpdateMode { get; init; } = GitHubAutoUpdateMode.AutoInstallOnLaunch;
    public string GitHubRepository { get; init; } = "EreaderSparrow/win-state-migrator";

    // 3. Backup & Migration Defaults
    public string DefaultBackupFolder { get; init; } = string.Empty;
    public bool UseZstdByDefault { get; init; } = true;
    public bool VerifyHashesByDefault { get; init; } = true;
    public ConflictResolutionMode DefaultConflictMode { get; init; } = ConflictResolutionMode.KeepNewer;

    // 4. Hardware, RGB, AIO LCD & Drivers
    public bool AutoScanDriversAndRgbOnTabOpen { get; init; } = true;
    public bool CreateRestorePointBeforeDrivers { get; init; } = true;
    public bool ApplyStartupRgbProfile { get; init; } = false;
    public bool ApplySavedRgbZoneSizesOnLaunch { get; init; } = true;
    public bool RgbLightsOutOnShutdown { get; init; } = true;
    public bool KeepAioVideoAliveInBackground { get; init; } = true;
    public string StartupRgbProfileName { get; init; } = string.Empty;
    public bool AutoStartAioLcdOnLaunch { get; init; } = false;
    public string StartupAioLcdPresetId { get; init; } = string.Empty;
    public string StartupAioLcdPresetName { get; init; } = string.Empty;
    public string DefaultAioLcdMediaPath { get; init; } = string.Empty;
    public int AioLcdRefreshIntervalMs { get; init; } = 450;
    public bool UseFahrenheitTemps { get; init; } = false;

    // 5. File Explorer Preferences
    public bool ExplorerShowHiddenItems { get; init; } = true;

    // 6. Per-Drive / Multi-Windows Custom Folder Overrides (ContextId -> { Token -> FolderPath })
    public Dictionary<string, Dictionary<string, string>> DriveTokenOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record GitHubReleaseCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersionText,
    string LatestVersionText,
    string ReleaseTitle,
    string ReleaseHtmlUrl,
    string? AssetDownloadUrl,
    long AssetSizeBytes,
    string? ExpectedSha256Hex,
    string StatusMessage);
