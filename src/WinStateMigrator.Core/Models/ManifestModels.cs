using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinStateMigrator.Core.Models;

public sealed record BackupManifest(
    string SchemaVersion,
    string SnapshotId,
    DateTimeOffset CreatedUtc,
    SourceMachineInfo SourceMachine,
    string Compression,
    string? InstalledAppsFile,
    List<ManifestFileEntry> Files,
    List<ManifestRegistryKey> RegistryKeys,
    List<SourceMachineInfo>? MergedSources = null)
{
    public const string CurrentSchemaVersion = "1.0.0";

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };
}

public sealed record SourceMachineInfo(
    string MachineName,
    string UserName,
    string OsVersion,
    Dictionary<string, string> Tokens,
    string? InstanceId = null,
    string? InstanceLabel = null,
    string? DriveRoot = null,
    bool IsActiveWindows = true);

public sealed record ManifestFileEntry(
    string RelativeArchivePath,
    string TokenizedDestination,
    string? SignatureId,
    string Category,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    string Sha256,
    bool UsedVss = false,
    bool RepathEligible = false,
    string? SourceInstanceId = null);

public sealed record ManifestRegistryKey(
    string KeyPath,
    string? SignatureId,
    List<ManifestRegistryValue> Values);

public sealed record ManifestRegistryValue(
    string Name,
    string Kind,
    string Data);
