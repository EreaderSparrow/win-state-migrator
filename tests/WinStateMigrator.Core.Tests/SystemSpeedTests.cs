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
        var ids = SystemSpeedService.AllPerformanceTweaks.Select(t => t.Id).ToHashSet();
        Assert.Contains("ultimate-power", ids);
        Assert.Contains("hags", ids);
        Assert.Contains("mmcss-gaming", ids);
        Assert.Contains("no-power-throttling", ids);
        Assert.Contains("ntfs-no-lastaccess", ids);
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
