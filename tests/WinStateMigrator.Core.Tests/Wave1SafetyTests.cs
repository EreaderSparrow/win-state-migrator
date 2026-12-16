using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave1SafetyTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave1SafetyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_wave1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void SystemSleepGuard_ReferenceCountsNestedScopesProperly()
    {
        Assert.False(SystemSleepGuard.IsActive);

        using (var s1 = SystemSleepGuard.Acquire())
        {
            Assert.True(SystemSleepGuard.IsActive);
            using (var s2 = SystemSleepGuard.Acquire())
            {
                Assert.True(SystemSleepGuard.IsActive);
            }
            Assert.True(SystemSleepGuard.IsActive);
        }

        Assert.False(SystemSleepGuard.IsActive);
    }

    [Fact]
    public void AppSettingsService_RecoversFromBakWhenSettingsJsonCorrupted()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.json");

        // Save valid v1 and v2 so settings.json.bak holds valid backup
        AppSettingsService.Save(new AppSettings { DefaultBackupFolder = @"T:\MySafeBackups", UseZstdByDefault = true }, settingsPath);
        AppSettingsService.Save(new AppSettings { DefaultBackupFolder = @"T:\MySafeBackups", UseZstdByDefault = false }, settingsPath);

        Assert.True(File.Exists(settingsPath + ".bak"));

        // Corrupt primary settings.json (simulating power cut or partial write)
        File.WriteAllText(settingsPath, "{ BROKEN JSON !!!");

        var loaded = AppSettingsService.Load(settingsPath);
        Assert.Equal(@"T:\MySafeBackups", loaded.DefaultBackupFolder);
    }

    [Fact]
    public async Task BackupEngine_WritesBackupMarkerAndScannerIgnoresNestedBackupFolder()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "Tester");
        var docs = Path.Combine(userProfile, "Documents");
        var nestedBackupDir = Path.Combine(docs, "MyNestedBackup");
        Directory.CreateDirectory(docs);

        var realDoc = Path.Combine(docs, "important.txt");
        await File.WriteAllTextAsync(realDoc, "REAL_USER_DOC");

        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%USERPROFILE%"] = userProfile,
            ["%DOCUMENTS%"] = docs,
            ["%DOWNLOADS%"] = Path.Combine(userProfile, "Downloads"),
            ["%DESKTOP%"] = Path.Combine(userProfile, "Desktop"),
            ["%PICTURES%"] = Path.Combine(userProfile, "Pictures"),
            ["%VIDEOS%"] = Path.Combine(userProfile, "Videos"),
            ["%SAVEDGAMES%"] = Path.Combine(userProfile, "Saved Games"),
            ["%APPDATA%"] = Path.Combine(userProfile, "AppData", "Roaming"),
            ["%LOCALAPPDATA%"] = Path.Combine(userProfile, "AppData", "Local"),
            ["%LOCALLOW%"] = Path.Combine(userProfile, "AppData", "LocalLow"),
            ["%PUBLIC%"] = Path.Combine(_tempRoot, "Users", "Public"),
            ["%PUBLICDOCUMENTS%"] = Path.Combine(_tempRoot, "Users", "Public", "Documents"),
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%PROGRAMFILES%"] = Path.Combine(_tempRoot, "Program Files"),
            ["%PROGRAMFILESX86%"] = Path.Combine(_tempRoot, "Program Files (x86)"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var tokenizer = new PathTokenizer(tokens);
        var engine = new BackupEngine(tokenizer);
        var fi = new FileInfo(realDoc);
        var tok = tokenizer.Tokenize(realDoc);
        var item = new DiscoveredItem(
            "doc:1", "important", CategoryMapper.Documents, DiscoverySourceKind.ProfileFolder, null, tok, true,
            [new DiscoveredFileEntry(realDoc, tok, PathTokenizer.ToArchiveRelativePath(tok), CategoryMapper.Documents, null, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero), false)],
            []);

        var summary = await engine.RunBackupAsync(
            [item],
            new BackupOptions(nestedBackupDir, SnapshotMode.IncrementalUpdateExisting, CompressionKind.None, IncludeRegistry: false, ExportInstalledApps: false, VerifyIntegrityAfterBackup: true));

        Assert.True(summary.Succeeded);
        Assert.True(File.Exists(Path.Combine(nestedBackupDir, BackupEngine.BackupRootMarkerFileName)));
        Assert.True(BackupEngine.IsBackupRootDirectory(nestedBackupDir));

        // Now run DiscoveryScanner on Documents — it must NOT ingest MyNestedBackup/payload!
        var scanner = new DiscoveryScanner(tokenizer);
        var scan = await scanner.ScanSystemAsync(new ScanOptions(
            FilterCategory: CategoryMapper.Documents,
            IncludeRegistry: false,
            IncludeUniversalGameSaveScan: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false));

        var allDiscoveredPaths = scan.Categories.SelectMany(c => c.Items).SelectMany(i => i.Files).Select(f => f.SourceAbsolutePath).ToList();
        Assert.Contains(allDiscoveredPaths, p => p.Equals(realDoc, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(allDiscoveredPaths, p => p.Contains("MyNestedBackup", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FileManagementService_OverwriteCopyPreservesPreExistingFileOnCancellation()
    {
        var srcDir = Path.Combine(_tempRoot, "src");
        var dstDir = Path.Combine(_tempRoot, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        var srcFile = Path.Combine(srcDir, "video.bin");
        var dstFile = Path.Combine(dstDir, "video.bin");

        // Write a 2 MB source file and a distinct pre-existing destination file
        await File.WriteAllBytesAsync(srcFile, new byte[2 * 1024 * 1024]);
        await File.WriteAllTextAsync(dstFile, "ORIGINAL_PRE_EXISTING_DATA");

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Immediate cancellation during copy

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await FileManagementService.CopyOrMoveEntriesAsync(
                [srcFile],
                dstDir,
                isMove: false,
                collision: FileCollisionBehavior.Overwrite,
                progress: null,
                ct: cts.Token);
        });

        // Pre-existing destination file MUST remain 100% untouched, and no .wsmcopy_*.tmp left behind!
        Assert.True(File.Exists(dstFile));
        Assert.Equal("ORIGINAL_PRE_EXISTING_DATA", await File.ReadAllTextAsync(dstFile));
        Assert.Empty(Directory.EnumerateFiles(dstDir, "*.wsmcopy_*.tmp"));
    }

    [Fact]
    public void DiskSpacePreflightService_CheckAggregateDestinationSpace_BlocksWhenCombinedInstancesExceedFreeSpace()
    {
        const long GB = 1024L * 1024L * 1024L;
        var parts = new[]
        {
            new SpaceRequirementPart("C: Windows (Tarik)", 35L * GB, 9456),
            new SpaceRequirementPart("E: Windows (user)", 149L * GB, 24327)
        };

        // Drive has 68 GB free — C: alone (35 GB) would fit, but C: + E: + Combined (~368 GB) must fail!
        var result = DiskSpacePreflightService.CheckAggregateDestinationSpace(
            @"D:\Downloads",
            parts,
            includeCombinedCopy: true,
            out var breakdown,
            availableBytesOverride: 68L * GB,
            driveFormatOverride: "NTFS");

        Assert.False(result.HasEnoughSpace);
        Assert.Equal(368L * GB, result.EstimatedRequiredBytes);
        Assert.True(result.ShortfallBytes > 300L * GB);
        Assert.Equal(3, breakdown.Count);
        Assert.Contains(breakdown, line => line.Contains("C: Windows (Tarik)"));
        Assert.Contains(breakdown, line => line.Contains("E: Windows (user)"));
        Assert.Contains(breakdown, line => line.Contains("Combined unified backup copy"));

        // Also test without Combined copy (Backup Each Windows = 184 GB > 68 GB -> still blocked!)
        var eachOnly = DiskSpacePreflightService.CheckAggregateDestinationSpace(
            @"D:\Downloads",
            parts,
            includeCombinedCopy: false,
            out var eachBreakdown,
            availableBytesOverride: 68L * GB,
            driveFormatOverride: "NTFS");

        Assert.False(eachOnly.HasEnoughSpace);
        Assert.Equal(184L * GB, eachOnly.EstimatedRequiredBytes);
        Assert.Equal(2, eachBreakdown.Count);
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
