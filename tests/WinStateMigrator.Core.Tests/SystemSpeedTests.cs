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
        Assert.Contains("king.com.CandyCrush", Win11DebloatService.SafeBloatwareAppxPatterns);
        Assert.True(Win11DebloatService.TelemetryScheduledTasks.Length >= 8);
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
