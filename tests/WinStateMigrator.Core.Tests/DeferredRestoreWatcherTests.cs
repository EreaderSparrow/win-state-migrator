using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class DeferredRestoreWatcherTests : IDisposable
{
    private readonly string _tempRoot;

    public DeferredRestoreWatcherTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_watch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task DeferredWatcher_AutoRestoresConfigWhenMissingAppFolderIsCreated()
    {
        var srcAppData = Path.Combine(_tempRoot, "OldAppData");
        var srcRyujinx = Path.Combine(srcAppData, "Ryujinx");
        Directory.CreateDirectory(srcRyujinx);
        var srcConfig = Path.Combine(srcRyujinx, "Config.json");
        await File.WriteAllTextAsync(srcConfig, $@"{{ ""nand"": ""{srcAppData.Replace("\\", "\\\\")}\\Ryujinx\\bis"" }}");

        var srcTokens = new Dictionary<string, string> { ["%APPDATA%"] = srcAppData };
        var srcTokenizer = new PathTokenizer(srcTokens);
        var info = new FileInfo(srcConfig);
        var tokenized = srcTokenizer.Tokenize(srcConfig);

        var item = new DiscoveredItem(
            "sig:ryujinx", "Ryujinx", "Emulators", DiscoverySourceKind.Signature, "ryujinx", @"%APPDATA%\Ryujinx", true,
            [new DiscoveredFileEntry(srcConfig, tokenized, PathTokenizer.ToArchiveRelativePath(tokenized), "Emulators", "ryujinx", info.Length, info.LastWriteTimeUtc, true)],
            []);

        var snapDir = Path.Combine(_tempRoot, "Snapshot");
        var backupEngine = new BackupEngine(srcTokenizer);
        await backupEngine.RunBackupAsync([item], new BackupOptions(snapDir, SnapshotMode.IncrementalUpdateExisting, CompressionKind.Zstd, false, false, true));

        // Fresh PC AppData exists, but Ryujinx is NOT installed yet
        var dstAppData = Path.Combine(_tempRoot, "FreshAppData");
        Directory.CreateDirectory(dstAppData);

        var (_, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(snapDir);
        var tcs = new TaskCompletionSource<RestoreSummary>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var watcher = new DeferredRestoreWatcher(new SmartRestoreEngine(), settleDelay: TimeSpan.FromMilliseconds(150));
        watcher.GroupAutoRestored += (_, summary) => tcs.TrySetResult(summary);

        var restoreOptions = new RestoreOptions(
            SnapshotDirectory: snapDir,
            ConfigOnlyOverlay: true,
            EnableFileRepathing: true,
            IncludeRegistry: false,
            CustomTargetTokens: new Dictionary<string, string> { ["%APPDATA%"] = dstAppData });

        var count = watcher.StartWatching(manifest, restoreOptions, ["sig:ryujinx"]);
        Assert.Equal(1, count);
        Assert.True(watcher.IsWatching);

        // Simulate user installing Ryujinx (creating %APPDATA%\Ryujinx)
        var newlyInstalledDir = Path.Combine(dstAppData, "Ryujinx");
        Directory.CreateDirectory(newlyInstalledDir);

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(8)));
        Assert.Same(tcs.Task, completed);

        var result = await tcs.Task;
        Assert.True(result.Succeeded);
        Assert.Equal(1, result.FilesRestored);

        var restoredConfig = await File.ReadAllTextAsync(Path.Combine(newlyInstalledDir, "Config.json"));
        Assert.Contains(dstAppData.Replace("\\", "\\\\"), restoredConfig);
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
