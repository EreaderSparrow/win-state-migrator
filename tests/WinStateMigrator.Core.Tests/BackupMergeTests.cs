using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class BackupMergeTests : IDisposable
{
    private readonly string _tempRoot;

    public BackupMergeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_merge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task MergeSnapshotsKeepLatestAsync_DeduplicatesAndKeepsOnlyNewestFileVersion()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "Gamer");
        var appData = Path.Combine(userProfile, "AppData", "Roaming");
        var gameADir = Path.Combine(appData, "GameA");
        var gameBDir = Path.Combine(appData, "GameB");
        Directory.CreateDirectory(gameADir);
        Directory.CreateDirectory(gameBDir);

        var sharedSave = Path.Combine(gameADir, "save.sav");
        var onlyInSnap1 = Path.Combine(gameADir, "old_unique.cfg");
        var onlyInSnap2 = Path.Combine(gameBDir, "new_unique.cfg");

        await File.WriteAllTextAsync(sharedSave, "OLD_VERSION_1");
        File.SetLastWriteTimeUtc(sharedSave, new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
        await File.WriteAllTextAsync(onlyInSnap1, "UNIQUE_FROM_SNAP1");

        var tokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = appData,
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };
        var tokenizer = new PathTokenizer(tokens);
        var engine = new BackupEngine(tokenizer);

        DiscoveredItem BuildItem(string id, string cat, params string[] paths) => new(
            Id: id,
            DisplayName: id,
            Category: cat,
            SourceKind: DiscoverySourceKind.CustomFolder,
            SignatureId: id,
            TokenizedDisplayPath: tokenizer.Tokenize(Path.GetDirectoryName(paths[0])!),
            DefaultSelected: true,
            Files: paths.Select(p =>
            {
                var fi = new FileInfo(p);
                var tok = tokenizer.Tokenize(p);
                return new DiscoveredFileEntry(p, tok, PathTokenizer.ToArchiveRelativePath(tok), cat, id, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero), false);
            }).ToList(),
            RegistryTargets: []);

        // Snapshot 1: sharedSave (OLD) + onlyInSnap1
        var snap1Root = Path.Combine(_tempRoot, "Backups", "Snap1");
        var s1 = await engine.RunBackupAsync(
            [BuildItem("game-a", CategoryMapper.Gaming, sharedSave, onlyInSnap1)],
            new BackupOptions(snap1Root, SnapshotMode.IncrementalUpdateExisting, CompressionKind.None, IncludeRegistry: false, ExportInstalledApps: false, VerifyIntegrityAfterBackup: true));
        Assert.True(s1.Succeeded);

        // Now update sharedSave to NEW version and add onlyInSnap2
        await File.WriteAllTextAsync(sharedSave, "NEW_LATEST_VERSION_2");
        File.SetLastWriteTimeUtc(sharedSave, new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));
        await File.WriteAllTextAsync(onlyInSnap2, "UNIQUE_FROM_SNAP2");

        // Snapshot 2: sharedSave (NEW) + onlyInSnap2
        var snap2Root = Path.Combine(_tempRoot, "Backups", "Snap2");
        var s2 = await engine.RunBackupAsync(
            [BuildItem("game-a", CategoryMapper.Gaming, sharedSave), BuildItem("game-b", CategoryMapper.Gaming, onlyInSnap2)],
            new BackupOptions(snap2Root, SnapshotMode.IncrementalUpdateExisting, CompressionKind.Zstd, IncludeRegistry: false, ExportInstalledApps: false, VerifyIntegrityAfterBackup: true));
        Assert.True(s2.Succeeded);

        // Merge both snapshots into ONE unified backup keeping only the latest version of sharedSave
        var mergedDir = Path.Combine(_tempRoot, "Backups", "Unified");
        var mergeResult = await BackupManagerService.MergeSnapshotsKeepLatestAsync(
            [s1.SnapshotDirectory, s2.SnapshotDirectory],
            mergedDir,
            useZstdCompression: false,
            deleteSourceSnapshotsAfterMerge: false);

        Assert.True(mergeResult.Succeeded);
        Assert.Equal(3, mergeResult.TotalUniqueFilesKept);
        Assert.Equal(1, mergeResult.DuplicateFilesDeduplicated);

        var (_, mergedManifest) = await SmartRestoreEngine.LoadSnapshotAsync(mergedDir);
        var mergedShared = Assert.Single(mergedManifest.Files, f => f.TokenizedDestination.EndsWith("save.sav", StringComparison.OrdinalIgnoreCase));
        var archivedSharedPath = Path.Combine(mergedDir, mergedShared.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
        var content = await File.ReadAllTextAsync(archivedSharedPath);
        Assert.Equal("NEW_LATEST_VERSION_2", content);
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
