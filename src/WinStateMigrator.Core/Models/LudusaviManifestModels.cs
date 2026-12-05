namespace WinStateMigrator.Core.Models;

public sealed record LudusaviFileRule(
    string RawPath,
    bool HasSaveTag,
    bool HasConfigTag);

public sealed record LudusaviGameEntry(
    string Name,
    int? SteamAppId,
    IReadOnlyList<string> InstallDirs,
    IReadOnlyList<LudusaviFileRule> WindowsFiles,
    IReadOnlyList<string> WindowsRegistryKeys);

public sealed class LudusaviManifestDatabase
{
    public static LudusaviManifestDatabase Empty { get; } = new([], new Dictionary<int, string>(), null);

    public LudusaviManifestDatabase(
        IReadOnlyList<LudusaviGameEntry> games,
        IReadOnlyDictionary<int, string> steamAppNames,
        string? sourcePath)
    {
        Games = games;
        SteamAppNames = steamAppNames;
        SourcePath = sourcePath;
    }

    public IReadOnlyList<LudusaviGameEntry> Games { get; }
    public IReadOnlyDictionary<int, string> SteamAppNames { get; }
    public string? SourcePath { get; }
    public bool IsLoaded => Games.Count > 0 || SteamAppNames.Count > 0;
}
