namespace WinStateMigrator.Core.Models;

public sealed record ScanOptions(
    bool ExcludeCaches = true,
    bool IncludeRegistry = true,
    bool IncludeStandardProfileFolders = true,
    bool IncludeAppDataHarvester = true,
    bool IncludeRootDriveFolders = true,
    IReadOnlyList<string>? CustomPaths = null,
    string? CustomSignaturesPath = null,
    IReadOnlyList<string>? SelectedGameDrives = null,
    bool IncludeUniversalGameSaveScan = true,
    string? FilterCategory = null,
    LudusaviManifestDatabase? LudusaviManifest = null);

public sealed record DiscoveryResult(
    DateTimeOffset ScannedUtc,
    IReadOnlyList<DiscoveredCategory> Categories,
    long TotalBytes,
    int TotalFiles,
    int TotalRegistryKeys,
    SignatureDatabase LoadedSignatures);

public sealed record DiscoveredCategory(
    string Name,
    string Description,
    IReadOnlyList<DiscoveredItem> Items)
{
    public long TotalBytes => Items.Sum(i => i.TotalBytes);
    public int TotalFiles => Items.Sum(i => i.Files.Count);
    public int TotalRegistryKeys => Items.Sum(i => i.RegistryTargets.Count);
}

public enum DiscoverySourceKind
{
    Signature,
    ProfileFolder,
    Dotfile,
    AppDataHarvester,
    RootDriveFolder,
    CustomFolder,
    GameSaveHeuristic,
    EmulatorPortable
}

public sealed record DiscoveredItem(
    string Id,
    string DisplayName,
    string Category,
    DiscoverySourceKind SourceKind,
    string? SignatureId,
    string TokenizedDisplayPath,
    bool DefaultSelected,
    IReadOnlyList<DiscoveredFileEntry> Files,
    IReadOnlyList<DiscoveredRegistryTarget> RegistryTargets)
{
    public long TotalBytes => Files.Sum(f => f.SizeBytes);
}

public sealed record DiscoveredFileEntry(
    string SourceAbsolutePath,
    string TokenizedDestination,
    string RelativeArchivePath,
    string Category,
    string? SignatureId,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    bool RepathEligible);

public sealed record DiscoveredRegistryTarget(
    string KeyPath,
    string? SignatureId,
    int EstimatedValueCount);
