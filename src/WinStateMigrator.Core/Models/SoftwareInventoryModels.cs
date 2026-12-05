namespace WinStateMigrator.Core.Models;

public sealed record InstalledAppsInventory(
    DateTimeOffset ExportedUtc,
    string SourceMachineName,
    string SourceUserName,
    List<PackageManagerEntry> Packages,
    List<StandaloneAppEntry> StandaloneApps);

public sealed record PackageManagerEntry(
    string Manager,
    string PackageId,
    string Name,
    string Version,
    string? Source = null);

public sealed record StandaloneAppEntry(
    string DisplayName,
    string? Publisher,
    string? DisplayVersion,
    string? InstallLocation,
    string? ExecutablePath);
