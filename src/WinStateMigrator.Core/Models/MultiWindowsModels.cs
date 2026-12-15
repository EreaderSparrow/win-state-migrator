namespace WinStateMigrator.Core.Models;

public enum DriveContextKind
{
    ActiveWindows,
    SecondaryWindows,
    DataDrive
}

public enum MergeDuplicatePolicy
{
    KeepLatestOnly,
    KeepBothIfContentDiffers
}

public sealed record WindowsInstanceInfo(
    string InstanceId,
    string DriveRoot,
    string DriveLetter,
    string UserName,
    string UserProfilePath,
    string WindowsDirectory,
    bool IsActiveWindows,
    string DisplayLabel,
    IReadOnlyDictionary<string, string> DetectedTokens);

public sealed record SourceDriveContext(
    string ContextId,
    DriveContextKind Kind,
    string DriveRoot,
    string DriveLabel,
    string? VolumeLabel,
    string? UserName,
    bool IsActiveWindows,
    IReadOnlyDictionary<string, string> BaseTokens,
    IReadOnlyDictionary<string, string> CustomTokenOverrides)
{
    public IReadOnlyDictionary<string, string> EffectiveTokens
    {
        get
        {
            var merged = new Dictionary<string, string>(BaseTokens, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in CustomTokenOverrides)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    merged[k] = v;
                }
            }
            return merged;
        }
    }
}

public sealed record CustomPathEntry(
    string Path,
    string Category,
    string ContextId);

public sealed record MissingFolderPrompt(
    string Category,
    string TokenName,
    string DisplayName,
    string DriveRoot,
    string CheckedPathsSummary);
