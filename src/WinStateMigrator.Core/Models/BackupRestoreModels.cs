namespace WinStateMigrator.Core.Models;

public enum SnapshotMode
{
    NewTimestampedSnapshot,
    IncrementalUpdateExisting,
    MergeKeepLatest
}

public enum CompressionKind
{
    None,
    Zstd
}

public enum ConflictResolutionMode
{
    BackupExistingToBak,
    OverwriteExisting,
    KeepNewer,
    SkipIfExists
}

public enum AuditSeverity
{
    Info,
    Success,
    Repathed,
    VssRead,
    Warning,
    Error
}

public sealed record AuditLogEntry(
    DateTimeOffset Timestamp,
    AuditSeverity Severity,
    string Stage,
    string Message,
    string? TargetPath = null);

public sealed record OperationProgress(
    string Phase,
    string CurrentItem,
    int ProcessedFiles,
    int TotalFiles,
    long ProcessedBytes,
    long TotalBytes,
    double ThroughputMegabytesPerSec,
    int VssFilesRead,
    int SkippedLockedFiles,
    AuditLogEntry? LatestLog = null);

public sealed record BackupOptions(
    string DestinationPath,
    SnapshotMode SnapshotMode = SnapshotMode.NewTimestampedSnapshot,
    CompressionKind Compression = CompressionKind.Zstd,
    bool IncludeRegistry = true,
    bool ExportInstalledApps = true,
    bool VerifyIntegrityAfterBackup = true,
    SourceDriveContext? SourceContext = null,
    MergeDuplicatePolicy DuplicateDestinationPolicy = MergeDuplicatePolicy.KeepLatestOnly);

public sealed record BackupSummary(
    bool Succeeded,
    string SnapshotDirectory,
    string ManifestPath,
    int TotalFilesBackedUp,
    int ReusedIncrementalFiles,
    int VssFilesRead,
    int SkippedLockedFiles,
    int RegistryKeysExported,
    long TotalUncompressedBytes,
    long TotalWrittenArchiveBytes,
    TimeSpan Elapsed,
    IReadOnlyList<AuditLogEntry> AuditLog);

public enum TargetInstallStatus
{
    Installed,
    NotDetected,
    UserProfile
}

public enum DryRunActionKind
{
    CreateNew,
    OverwriteExisting,
    BackupToBakAndOverwrite,
    SkippedKeepNewer,
    SkippedAlreadyExists,
    SkippedBinaryOverlay,
    SkippedMissingArchivePayload
}

public sealed record RestoreOptions(
    string SnapshotDirectory,
    bool ConfigOnlyOverlay = true,
    bool EnableFileRepathing = true,
    bool IncludeRegistry = true,
    ConflictResolutionMode GlobalConflictMode = ConflictResolutionMode.BackupExistingToBak,
    IReadOnlyDictionary<string, ConflictResolutionMode>? CategoryConflictOverrides = null,
    IReadOnlySet<string>? SelectedItemKeys = null,
    IDictionary<string, string>? CustomTargetTokens = null,
    IReadOnlySet<string>? SelectedCategories = null);

public sealed record SnapshotGroupInfo(
    string GroupKey,
    string DisplayName,
    string Category,
    string? SignatureId,
    TargetInstallStatus InstallStatus,
    string SampleDestinationPath,
    int FileCount,
    int RegistryKeyCount,
    long TotalBytes);

public sealed record DryRunFileItem(
    ManifestFileEntry Entry,
    string ResolvedDestinationPath,
    DryRunActionKind Action,
    bool WillRepathContent,
    string Reason);

public enum DryRunRegistryActionKind
{
    CreateKeyOrValues,
    UpdateExistingValues,
    Unchanged
}

public sealed record DryRunRegistryItem(
    string KeyPath,
    string? SignatureId,
    DryRunRegistryActionKind Action,
    int ValueCount,
    int RepathedValueCount,
    IReadOnlyList<string> PreviewChanges);

public sealed record DryRunPlan(
    string SnapshotDirectory,
    BackupManifest Manifest,
    IReadOnlyDictionary<string, string> ResolvedTargetTokens,
    IReadOnlyList<DryRunFileItem> FileActions,
    IReadOnlyList<DryRunRegistryItem> RegistryActions)
{
    public int FilesToWrite => FileActions.Count(f =>
        f.Action is DryRunActionKind.CreateNew
            or DryRunActionKind.OverwriteExisting
            or DryRunActionKind.BackupToBakAndOverwrite);

    public int FilesSkipped => FileActions.Count - FilesToWrite;

    public int FilesToRepath => FileActions.Count(f =>
        f.WillRepathContent &&
        f.Action is DryRunActionKind.CreateNew
            or DryRunActionKind.OverwriteExisting
            or DryRunActionKind.BackupToBakAndOverwrite);

    public long TotalBytesToWrite => FileActions
        .Where(f => f.Action is DryRunActionKind.CreateNew
            or DryRunActionKind.OverwriteExisting
            or DryRunActionKind.BackupToBakAndOverwrite)
        .Sum(f => f.Entry.SizeBytes);

    public int RegistryKeysToModify => RegistryActions.Count(r => r.Action != DryRunRegistryActionKind.Unchanged);
}

public sealed record RestoreSummary(
    bool Succeeded,
    string SnapshotDirectory,
    string ReportLogPath,
    int FilesRestored,
    int FilesBackedUpToBak,
    int FilesRepathed,
    int FilesSkipped,
    int RegistryKeysRestored,
    int RegistryValuesRepathed,
    long BytesRestored,
    TimeSpan Elapsed,
    IReadOnlyList<AuditLogEntry> AuditLog);
