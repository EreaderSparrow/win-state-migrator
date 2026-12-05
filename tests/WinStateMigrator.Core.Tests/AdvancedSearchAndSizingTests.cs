using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class AdvancedSearchAndSizingTests : IDisposable
{
    private readonly string _tempRoot;

    public AdvancedSearchAndSizingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_search_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ComputeDirectorySizeBytes_ReturnsExactRecursiveSum()
    {
        var folder = Path.Combine(_tempRoot, "bigfolder");
        var nested = Path.Combine(folder, "sub", "deep");
        Directory.CreateDirectory(nested);

        await File.WriteAllBytesAsync(Path.Combine(folder, "a.bin"), new byte[1200]);
        await File.WriteAllBytesAsync(Path.Combine(nested, "b.bin"), new byte[3400]);

        var size = FileInspectorService.ComputeDirectorySizeBytes(folder);
        Assert.Equal(4600, size);
    }

    [Fact]
    public async Task AdvancedSearchService_FiltersVideosBySizeNameAndMovesSafely()
    {
        var srcDir = Path.Combine(_tempRoot, "drive_c", "Clips");
        var destDir = Path.Combine(_tempRoot, "drive_d", "Archive");
        Directory.CreateDirectory(srcDir);

        var bigClip = Path.Combine(srcDir, "boss_fight_2026.mp4");
        var smallClip = Path.Combine(srcDir, "tiny_intro.mp4");
        var docFile = Path.Combine(srcDir, "boss_notes.txt");

        await File.WriteAllBytesAsync(bigClip, new byte[5000]);
        await File.WriteAllBytesAsync(smallClip, new byte[500]);
        await File.WriteAllBytesAsync(docFile, new byte[6000]);

        var query = new AdvancedSearchQuery(
            SearchRoots: [_tempRoot],
            NameQuery: "boss",
            Extensions: AdvancedSearchService.ExtensionPresets["Videos"],
            MinSizeBytes: 1000);

        var matches = new List<SearchMatch>();
        await foreach (var m in AdvancedSearchService.SearchAsync(query))
        {
            matches.Add(m);
        }

        var found = Assert.Single(matches);
        Assert.Equal("boss_fight_2026.mp4", found.Name);
        Assert.Equal(5000, found.SizeBytes);

        // Move matched file safely
        var summary = await AdvancedSearchService.MoveOrCopyFilesAsync(
            [found.FullPath],
            destDir,
            moveFiles: true);

        Assert.Equal(1, summary.SucceededCount);
        Assert.False(File.Exists(bigClip));
        Assert.True(File.Exists(Path.Combine(destDir, "boss_fight_2026.mp4")));
        Assert.Equal(5000, new FileInfo(Path.Combine(destDir, "boss_fight_2026.mp4")).Length);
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
