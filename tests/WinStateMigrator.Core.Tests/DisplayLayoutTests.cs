using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class DisplayLayoutTests : IDisposable
{
    private readonly string _tempRoot;

    public DisplayLayoutTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_disp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void FindBestMatchingProfile_PrioritizesExactTopologyThenResolutionThenMonitorCount()
    {
        var mon1 = new DisplayMonitorInfo(1, @"\\.\DISPLAY1", true, 0, 0, 2560, 1440, 0, 0, 2560, 1400);
        var mon2 = new DisplayMonitorInfo(2, @"\\.\DISPLAY2", false, 2560, 0, 1920, 1080, 2560, 0, 1920, 1040);
        var mon3 = new DisplayMonitorInfo(3, @"\\.\DISPLAY3", false, -1920, 0, 1920, 1080, -1920, 0, 1920, 1040);

        var threeMonitors = new[] { mon3, mon1, mon2 };
        var twoMonitors = new[] { mon1, mon2 };

        var profile3 = new DisplayLayoutProfile(
            "p3", "3 Monitors Setup", 3,
            DisplayLayoutService.BuildExactTopologySignature(threeMonitors),
            DisplayLayoutService.BuildResolutionSignature(threeMonitors),
            IconPlacementMode.ExactSavedPositions, 1, true, true, [], [], DateTimeOffset.UtcNow);

        var profile2 = new DisplayLayoutProfile(
            "p2", "2 Monitors Setup", 2,
            DisplayLayoutService.BuildExactTopologySignature(twoMonitors),
            DisplayLayoutService.BuildResolutionSignature(twoMonitors),
            IconPlacementMode.ArrangeOnTargetMonitor, 2, true, true, [], [], DateTimeOffset.UtcNow);

        var profiles = new[] { profile3, profile2 };

        // Exact 3-monitor match
        var match3 = DisplayLayoutService.FindBestMatchingProfile(profiles, threeMonitors);
        Assert.NotNull(match3);
        Assert.Equal("p3", match3.Id);

        // Unplug 3rd monitor -> automatically matches 2-monitor profile!
        var match2 = DisplayLayoutService.FindBestMatchingProfile(profiles, twoMonitors);
        Assert.NotNull(match2);
        Assert.Equal("p2", match2.Id);
        Assert.Equal(IconPlacementMode.ArrangeOnTargetMonitor, match2.IconPlacementMode);
        Assert.Equal(2, match2.TargetMonitorIndex);
    }

    [Fact]
    public void SaveAndLoadProfiles_RoundTripsCleanly()
    {
        var filePath = Path.Combine(_tempRoot, "display_layouts.json");
        var profile = new DisplayLayoutProfile(
            "test-1",
            "Dual Monitor Gaming",
            2,
            "2|2560x1440@0,0:P;1920x1080@2560,0:S",
            "2|2560x1440;1920x1080",
            IconPlacementMode.ArrangeOnTargetMonitor,
            2,
            true,
            true,
            [new DesktopIconPosition("Recycle Bin", 24, 20), new DesktopIconPosition("Steam", 24, 100)],
            [new AppWindowLayoutEntry("Discord", "Discord", 2560, 0, 3840, 1040, 1)],
            DateTimeOffset.UtcNow);

        DisplayLayoutService.SaveProfiles([profile], filePath);
        var loaded = DisplayLayoutService.LoadProfiles(filePath);

        var restored = Assert.Single(loaded);
        Assert.Equal("Dual Monitor Gaming", restored.Name);
        Assert.Equal(2, restored.Icons.Count);
        Assert.Single(restored.Windows);
    }

    [Fact]
    public void DesktopIconClassifier_OrdersLaunchersGamesBrowsersSocialCreativeDevUtilities()
    {
        var steam = DesktopIconClassifier.Classify("Steam");
        var cp2077 = DesktopIconClassifier.Classify("Cyberpunk 2077");
        var chrome = DesktopIconClassifier.Classify("Google Chrome");
        var discord = DesktopIconClassifier.Classify("Discord");
        var obs = DesktopIconClassifier.Classify("OBS Studio");
        var vscode = DesktopIconClassifier.Classify("Visual Studio Code");
        var afterburner = DesktopIconClassifier.Classify("MSI Afterburner");

        Assert.Equal("Game Launchers", steam.CategoryName);
        Assert.Equal("Games", cp2077.CategoryName);
        Assert.Equal("Browsers", chrome.CategoryName);
        Assert.Equal("Social & Comms", discord.CategoryName);
        Assert.Equal("Creative & Media", obs.CategoryName);
        Assert.Equal("Dev & Productivity", vscode.CategoryName);
        Assert.Equal("Hardware & Utilities", afterburner.CategoryName);

        Assert.True(steam.CategoryOrder < cp2077.CategoryOrder);
        Assert.True(cp2077.CategoryOrder < chrome.CategoryOrder);
        Assert.True(chrome.CategoryOrder < discord.CategoryOrder);
        Assert.True(discord.CategoryOrder < obs.CategoryOrder);
        Assert.True(obs.CategoryOrder < vscode.CategoryOrder);
        Assert.True(vscode.CategoryOrder < afterburner.CategoryOrder);

        // Regression: Surfshark, SIMSONN Manager, UserBenchmark must NEVER misclassify as Games!
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.Classify("Surfshark").CategoryName);
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.Classify("SIMSONN Manager").CategoryName);
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.Classify("UserBenchmark").CategoryName);
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.Classify("BleachBit").CategoryName);
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.Classify("Winaero Tweaker").CategoryName);
        Assert.Equal("Dev & Productivity", DesktopIconClassifier.Classify("Unity Hub").CategoryName);
        Assert.Equal("Games", DesktopIconClassifier.Classify("Poly Bridge 2").CategoryName);
        Assert.Equal("Games", DesktopIconClassifier.Classify("Rocket League").CategoryName);

        // Description inference used by online lookup
        Assert.Equal("Hardware & Utilities", DesktopIconClassifier.InferCategoryFromDescription("Surfshark is a virtual private network (VPN) service."));
        Assert.Equal("Games", DesktopIconClassifier.InferCategoryFromDescription("Poly Bridge 2 is a simulation-puzzle video game developed by Dry Cactus."));
    }

    [Fact]
    public void ComputeArrangedIconGrid_UsesFullHeightWhenTaskbarHiddenAndStartsNewColumnPerCategory()
    {
        var mon4k = new DisplayMonitorInfo(1, @"\\.\DISPLAY1", true, 0, 0, 3840, 2160, 0, 0, 3840, 2088);
        var indices = Enumerable.Range(0, 25).ToList();
        var sameCats = Enumerable.Repeat(2, 25).ToList();

        var withTaskbar = DisplayLayoutService.ComputeArrangedIconGrid(indices, sameCats, mon4k, 100, 100, taskbarAutoHidden: false, newColumnPerCategory: false);
        var hiddenTaskbar = DisplayLayoutService.ComputeArrangedIconGrid(indices, sameCats, mon4k, 100, 100, taskbarAutoHidden: true, newColumnPerCategory: false);

        // With auto-hidden taskbar, icons reach closer to y=2160 than when taskbar reserves bottom 72px
        Assert.True(hiddenTaskbar.Max(p => p.ScreenY) > withTaskbar.Max(p => p.ScreenY));

        // Column-per-category places category 3 in column 2 (ScreenX > column 1)
        var twoCats = DisplayLayoutService.ComputeArrangedIconGrid([0, 1, 2], [2, 2, 3], mon4k, 100, 100, taskbarAutoHidden: true, newColumnPerCategory: true);
        Assert.Equal(twoCats[0].ScreenX, twoCats[1].ScreenX);
        Assert.True(twoCats[2].ScreenX > twoCats[0].ScreenX);
    }

    [Fact]
    public void FindBestMatchingProfile_ExplicitMonitorCountRuleTakesPriorityOverTopology()
    {
        var mon1 = new DisplayMonitorInfo(1, @"\\.\DISPLAY1", true, 0, 0, 2560, 1440, 0, 0, 2560, 1400);
        var mon2 = new DisplayMonitorInfo(2, @"\\.\DISPLAY2", false, 2560, 0, 1920, 1080, 2560, 0, 1920, 1040);
        var twoMonitors = new[] { mon1, mon2 };

        var autoMatch = new DisplayLayoutProfile(
            "auto-2", "Auto 2", 2,
            DisplayLayoutService.BuildExactTopologySignature(twoMonitors),
            DisplayLayoutService.BuildResolutionSignature(twoMonitors),
            IconPlacementMode.ExactSavedPositions, 1, true, true, [], [], DateTimeOffset.UtcNow);

        var preferredCustom = new DisplayLayoutProfile(
            "custom-2", "My Preferred Dual Profile", 2,
            "different-sig", "different-res",
            IconPlacementMode.ArrangeOnTargetMonitor, 2, true, true, [], [], DateTimeOffset.UtcNow.AddDays(-1));

        var settings = new DisplayLayoutSettings(
            ProfileIdByMonitorCount: new Dictionary<int, string> { [2] = "custom-2" },
            LockIconOrderAcrossMonitors: true,
            LockedMasterIconOrder: ["Recycle Bin", "Steam", "Discord"],
            AutoSwitchOnMonitorChange: true);

        var chosen = DisplayLayoutService.FindBestMatchingProfile([autoMatch, preferredCustom], twoMonitors, settings);
        Assert.NotNull(chosen);
        Assert.Equal("custom-2", chosen.Id);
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
        catch { }
    }
}
