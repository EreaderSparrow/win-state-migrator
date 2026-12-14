using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class SystemSpeedTests : IDisposable
{
    private readonly string _tempRoot;

    public SystemSpeedTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_speed_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task MeasureAndCleanDirectoryContentsSafe_DeletesJunkAndReportsExactBytes()
    {
        var cacheDir = Path.Combine(_tempRoot, "FakeCache");
        var subDir = Path.Combine(cacheDir, "nested");
        Directory.CreateDirectory(subDir);

        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "tmp1.tmp"), new byte[1500]);
        await File.WriteAllBytesAsync(Path.Combine(subDir, "tmp2.tmp"), new byte[2500]);

        var (count, bytes) = SystemSpeedService.MeasurePaths([cacheDir]);
        Assert.Equal(2, count);
        Assert.Equal(4000, bytes);

        var deleted = 0;
        var skipped = 0;
        long freed = 0;
        SystemSpeedService.CleanDirectoryContentsSafe(cacheDir, ref deleted, ref skipped, ref freed);

        Assert.Equal(2, deleted);
        Assert.Equal(0, skipped);
        Assert.Equal(4000, freed);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cacheDir));
    }

    [Fact]
    public void AllPerformanceTweaks_ContainsExpectedProOptimizations()
    {
        var byId = SystemSpeedService.AllPerformanceTweaks.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("ultimate-power", byId.Keys);
        Assert.Contains("hags", byId.Keys);
        Assert.Contains("mmcss-gaming", byId.Keys);
        Assert.Contains("no-power-throttling", byId.Keys);
        Assert.Contains("ntfs-no-lastaccess", byId.Keys);
        Assert.Contains("show-all-tray-icons", byId.Keys);
        Assert.Contains("raw-mouse", byId.Keys);

        // Both Always Show All System Tray Icons and Disable Mouse Acceleration (1:1 Raw Aim) must be ticked by default
        Assert.True(byId["show-all-tray-icons"].IsRecommendedDefault);
        Assert.True(byId["raw-mouse"].IsRecommendedDefault);
    }

    [Fact]
    public void ProWindowsSetup_ContainsFreshOsEssentialsAndPromotesTrayIconsCleanly()
    {
        var tweaks = ProWindowsSetupService.AllTweaks;
        Assert.True(tweaks.Count >= 14);

        var byId = tweaks.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        Assert.True(byId["show-all-tray-icons"].IsRecommendedDefault);
        Assert.True(byId["raw-mouse"].IsRecommendedDefault);
        Assert.True(byId["classic-context-menu"].IsRecommendedDefault);
        Assert.True(byId["show-file-extensions"].IsRecommendedDefault);
        Assert.True(byId["show-hidden-files"].IsRecommendedDefault);
        Assert.True(byId["explorer-open-this-pc"].IsRecommendedDefault);
        Assert.True(byId["end-task-on-taskbar"].IsRecommendedDefault);

        // Verify live state probe runs safely across all tweaks without throwing
        var liveStates = ProWindowsSetupService.QueryAllLiveStates();
        Assert.Equal(tweaks.Count, liveStates.Count);
        Assert.All(liveStates, s => Assert.False(string.IsNullOrWhiteSpace(s.StatusBadgeText)));

        // Verify NotifyIconSettings promotion & backup restoration in an isolated scratch HKCU key
        string scratchKeyPath = $@"Software\WAOM_UnitTest_Tray_{Guid.NewGuid():N}";
        try
        {
            using (var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratchKeyPath, writable: true)!)
            {
                using (var icon1 = root.CreateSubKey("10001", writable: true)!)
                {
                    icon1.SetValue("ExecutablePath", @"C:\Apps\Discord\Discord.exe");
                    icon1.SetValue("IsPromoted", 0, Microsoft.Win32.RegistryValueKind.DWord);
                }
                using (var icon2 = root.CreateSubKey("10002", writable: true)!)
                {
                    icon2.SetValue("ExecutablePath", @"C:\Program Files\WAOM\WAOM.exe");
                    icon2.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                }
                using (var icon3 = root.CreateSubKey("10003", writable: true)!)
                {
                    icon3.SetValue("ExecutablePath", @"C:\Games\Steam\steam.exe");
                }

                var (promotedNow, total, originals) = ProWindowsSetupService.PromoteIconsInRegistryKey(root);
                Assert.Equal(3, total);
                Assert.Equal(2, promotedNow);
                Assert.Equal(0, originals["10001"]);
                Assert.Equal(1, originals["10002"]);
                Assert.Equal(0, originals["10003"]);

                foreach (var sub in root.GetSubKeyNames())
                {
                    using var check = root.OpenSubKey(sub, writable: false)!;
                    Assert.Equal(1, check.GetValue("IsPromoted"));
                }

                int restored = ProWindowsSetupService.RestoreIconsInRegistryKey(root, originals);
                Assert.Equal(3, restored);
                using var r1 = root.OpenSubKey("10001", writable: false)!;
                using var r2 = root.OpenSubKey("10002", writable: false)!;
                Assert.Equal(0, r1.GetValue("IsPromoted"));
                Assert.Equal(1, r2.GetValue("IsPromoted"));
            }
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratchKeyPath, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Win11Debloat_CoversSponsoredStubsAndScheduledTelemetryTasks()
    {
        Assert.True(Win11DebloatService.SafeBloatwareAppxPatterns.Length >= 40);
        Assert.Contains("Microsoft.Copilot", Win11DebloatService.SafeBloatwareAppxPatterns);
        Assert.Contains("MicrosoftWindows.Client.WebExperience", Win11DebloatService.SafeBloatwareAppxPatterns);
        Assert.Contains("Microsoft.WidgetsPlatformRuntime", Win11DebloatService.SafeBloatwareAppxPatterns);
        Assert.Contains("king.com.CandyCrush", Win11DebloatService.SafeBloatwareAppxPatterns);
        Assert.True(Win11DebloatService.TelemetryScheduledTasks.Length >= 8);
    }

    [Fact]
    public void ExtractExecutablePathFromCommand_ParsesQuotedUnquotedAndEnvVarPaths()
    {
        var quoted = SystemSpeedService.ExtractExecutablePathFromCommand(
            "\"C:\\Program Files\\Tailscale\\tailscale-ipn.exe\" --minimized");
        Assert.Equal(@"C:\Program Files\Tailscale\tailscale-ipn.exe", quoted, ignoreCase: true);

        var unquoted = SystemSpeedService.ExtractExecutablePathFromCommand(
            @"C:\Tools\My Utility\agent.exe --tray --silent");
        Assert.Equal(@"C:\Tools\My Utility\agent.exe", unquoted, ignoreCase: true);

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var envVarCmd = SystemSpeedService.ExtractExecutablePathFromCommand(
            @"%windir%\system32\SecurityHealthSystray.exe");
        Assert.Equal(Path.Combine(winDir, "system32", "SecurityHealthSystray.exe"), envVarCmd, ignoreCase: true);

        Assert.Null(SystemSpeedService.ExtractExecutablePathFromCommand(null));
        Assert.Null(SystemSpeedService.ExtractExecutablePathFromCommand("   "));
    }

    [Fact]
    public void ResolvePublisherAndFriendlyName_ResolvesMicrosoftSystemBinaries()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var explorerPath = Path.Combine(winDir, "explorer.exe");
        var notepadPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        var (expPub, expFriendly) = SystemSpeedService.ResolvePublisherAndFriendlyName(explorerPath);
        Assert.Contains("Microsoft", expPub, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(expFriendly));

        var (notePub, noteFriendly) = SystemSpeedService.ResolvePublisherAndFriendlyName(notepadPath);
        Assert.Contains("Microsoft", notePub, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(noteFriendly));

        var missing = SystemSpeedService.ResolvePublisherAndFriendlyName(Path.Combine(_tempRoot, "does_not_exist.exe"));
        Assert.Equal("Unknown Publisher", missing.Publisher);
        Assert.Null(missing.FriendlyName);
    }

    [Fact]
    public void ListStartupApps_EnumeratesValidBadgesRawNamesAndUniqueIds()
    {
        var entries = SystemSpeedService.ListStartupApps();

        Assert.NotNull(entries);
        Assert.NotEmpty(entries);

        var validBadges = new HashSet<string>(StringComparer.Ordinal)
        {
            "Registry",
            "UWP / Store",
            "Startup Folder",
            "Scheduled Task"
        };

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Id));
            Assert.True(seenIds.Add(entry.Id), $"Duplicate startup entry Id detected: {entry.Id}");
            Assert.Contains(entry.SourceBadge, validBadges);
            Assert.False(string.IsNullOrWhiteSpace(entry.RawEntryName));
        }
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
