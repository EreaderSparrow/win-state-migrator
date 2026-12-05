using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class DiscoveryScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public DiscoveryScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_scan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ScanSystemAsync_DeduplicatesCuratedSignaturesFromAppDataAndPrunesCaches()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "DevUser");
        var roaming = Path.Combine(userProfile, "AppData", "Roaming");
        var local = Path.Combine(userProfile, "AppData", "Local");
        var localLow = Path.Combine(userProfile, "AppData", "LocalLow");
        var docs = Path.Combine(userProfile, "Documents");
        var savedGames = Path.Combine(userProfile, "Saved Games");

        // 1. Curated signature target: OBS Studio (must NOT be duplicated in AppData Configs)
        var obsBasic = Path.Combine(roaming, "obs-studio", "basic", "profiles", "Streaming");
        var obsCache = Path.Combine(roaming, "obs-studio", "plugin_config", "obs-browser", "Cache");
        Directory.CreateDirectory(obsBasic);
        Directory.CreateDirectory(obsCache);
        await File.WriteAllTextAsync(Path.Combine(roaming, "obs-studio", "global.ini"), "[General]\nName=Main");
        await File.WriteAllTextAsync(Path.Combine(obsBasic, "basic.ini"), "[Video]\nFPSCommon=60");
        await File.WriteAllTextAsync(Path.Combine(obsCache, "ephemeral.bin"), "CACHE_JUNK");

        // 2. Unclaimed AppData app with both real config and GPUCache
        var customVendor = Path.Combine(roaming, "MyCustomApp");
        var customVendorCache = Path.Combine(customVendor, "GPUCache");
        Directory.CreateDirectory(customVendorCache);
        await File.WriteAllTextAsync(Path.Combine(customVendor, "preferences.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(customVendorCache, "data_0"), "GPU_CACHE_JUNK");

        // 3. Pinned custom folder
        var pinnedDir = Path.Combine(_tempRoot, "PinnedMods");
        Directory.CreateDirectory(pinnedDir);
        await File.WriteAllTextAsync(Path.Combine(pinnedDir, "modlist.txt"), "+AwesomeMod");

        var tokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = roaming,
            ["%LOCALAPPDATA%"] = local,
            ["%LOCALLOW%"] = localLow,
            ["%DOCUMENTS%"] = docs,
            ["%SAVEDGAMES%"] = savedGames,
            ["%DESKTOP%"] = Path.Combine(userProfile, "Desktop"),
            ["%DOWNLOADS%"] = Path.Combine(userProfile, "Downloads"),
            ["%PICTURES%"] = Path.Combine(userProfile, "Pictures"),
            ["%VIDEOS%"] = Path.Combine(userProfile, "Videos"),
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var scanner = new DiscoveryScanner(new PathTokenizer(tokens));
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: true,
            IncludeAppDataHarvester: true,
            IncludeRootDriveFolders: false,
            CustomPaths: [pinnedDir],
            SelectedGameDrives: []));

        var allItems = result.Categories.SelectMany(c => c.Items).ToList();

        // OBS matched once under Creative & Streaming, without Cache
        var obsItem = Assert.Single(allItems, i => i.SignatureId == "obs-studio");
        Assert.Equal(2, obsItem.Files.Count);
        Assert.DoesNotContain(obsItem.Files, f => f.SourceAbsolutePath.Contains("Cache", StringComparison.OrdinalIgnoreCase));

        // AppData harvester found MyCustomApp (excluding GPUCache) and did NOT duplicate obs-studio
        Assert.DoesNotContain(allItems, i => i.SourceKind == DiscoverySourceKind.AppDataHarvester &&
                                             i.DisplayName.Contains("obs-studio", StringComparison.OrdinalIgnoreCase));
        var myCustomItem = Assert.Single(allItems, i => i.DisplayName.StartsWith("MyCustomApp", StringComparison.OrdinalIgnoreCase));
        Assert.Single(myCustomItem.Files);
        Assert.EndsWith("preferences.json", myCustomItem.Files[0].SourceAbsolutePath);

        // Custom pinned folder included
        var customPinnedItem = Assert.Single(allItems, i => i.SourceKind == DiscoverySourceKind.CustomFolder);
        Assert.Single(customPinnedItem.Files);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
