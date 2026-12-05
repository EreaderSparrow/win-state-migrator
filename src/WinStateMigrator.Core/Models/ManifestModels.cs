namespace WinStateMigrator.Core.Models;

public sealed record BackupManifest(
    string SchemaVersion,
    string SnapshotId,
    DateTimeOffset CreatedUtc,
    SourceMachineInfo SourceMachine,
    string Compression,
    string? InstalledAppsFile,
    List<ManifestFileEntry> Files,
    List<ManifestRegistryKey> RegistryKeys);

public sealed record SourceMachineInfo(
    string MachineName,
    string UserName,
    string OsVersion,
    Dictionary<string, string> Tokens);

public sealed record ManifestFileEntry(
    string RelativeArchivePath,
    string TokenizedDestination,
    string? SignatureId,
    string Category,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    string Sha256,
    bool UsedVss = false,
    bool RepathEligible = false);

public sealed record ManifestRegistryKey(
    string KeyPath,
    string? SignatureId,
    List<ManifestRegistryValue> Values);

public sealed record ManifestRegistryValue(
    string Name,
    string Kind,
    string Data);
