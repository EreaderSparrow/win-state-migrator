using System.Text;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave5ArchiveManagerTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave5ArchiveManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"waom_w5_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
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

    [Fact]
    public void ArchiveNativeHost_LocatesBundledSevenZipDll()
    {
        var ok = ArchiveNativeHost.EnsureInitialized(out var dllPath, out var error);
        Assert.True(ok, error ?? "7z.dll should be resolved and initialized");
        Assert.False(string.IsNullOrWhiteSpace(dllPath));
        Assert.True(File.Exists(dllPath));
    }

    [Fact]
    public void ArchiveVolumeGrouper_KeepsIndependentZipsSeparate_AndGroupsRarAnd7zSplits()
    {
        var zip1 = Path.Combine(_tempRoot, "GamePartA.zip");
        var zip2 = Path.Combine(_tempRoot, "GamePartB.zip");
        var rar1 = Path.Combine(_tempRoot, "Pack.part1.rar");
        var rar2 = Path.Combine(_tempRoot, "Pack.part2.rar");
        var sz1 = Path.Combine(_tempRoot, "Mod.7z.001");
        var sz2 = Path.Combine(_tempRoot, "Mod.7z.002");
        foreach (var p in new[] { zip1, zip2, rar1, rar2, sz1, sz2 }) File.WriteAllText(p, "dummy");

        var zipGroups = ArchiveVolumeGrouper.GroupSelectedArchives([zip1, zip2]);
        Assert.Equal(2, zipGroups.Count);
        Assert.All(zipGroups, g => Assert.False(g.IsMultiVolume));

        var rarGroups = ArchiveVolumeGrouper.GroupSelectedArchives([rar1, rar2]);
        Assert.Single(rarGroups);
        Assert.True(rarGroups[0].IsMultiVolume);
        Assert.Equal(rar1, rarGroups[0].AnchorPath, ignoreCase: true);
        Assert.Empty(rarGroups[0].MissingParts);
        Assert.Equal("Pack", rarGroups[0].SuggestedSubfolderName);

        var szGroups = ArchiveVolumeGrouper.GroupSelectedArchives([sz2, sz1]);
        Assert.Single(szGroups);
        Assert.True(szGroups[0].IsMultiVolume);
        Assert.Equal(sz1, szGroups[0].AnchorPath, ignoreCase: true);
        Assert.Empty(szGroups[0].MissingParts);
        Assert.Equal("Mod", szGroups[0].SuggestedSubfolderName);
    }

    [Fact]
    public void ArchiveVolumeGrouper_DetectsMissingMiddleSplitPart()
    {
        var rar1 = Path.Combine(_tempRoot, "Broken.part1.rar");
        var rar3 = Path.Combine(_tempRoot, "Broken.part3.rar");
        File.WriteAllText(rar1, "p1");
        File.WriteAllText(rar3, "p3");

        var groups = ArchiveVolumeGrouper.GroupSelectedArchives([rar1, rar3]);
        Assert.Single(groups);
        Assert.Contains(groups[0].MissingParts, m => m.Contains("part2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExtractBatchAsync_MergesTwoSeparateZipsIntoSingleGameFolder()
    {
        var srcA = Path.Combine(_tempRoot, "srcA");
        var srcB = Path.Combine(_tempRoot, "srcB");
        Directory.CreateDirectory(Path.Combine(srcA, "data"));
        Directory.CreateDirectory(Path.Combine(srcB, "data"));

        File.WriteAllText(Path.Combine(srcA, "game.exe"), "GAME_BIN");
        File.WriteAllText(Path.Combine(srcA, "data", "part1.txt"), "ALPHA");
        File.WriteAllText(Path.Combine(srcB, "patch.dll"), "PATCH_BIN");
        File.WriteAllText(Path.Combine(srcB, "data", "part2.txt"), "BETA");

        var zipA = Path.Combine(_tempRoot, "GamePart1.zip");
        var zipB = Path.Combine(_tempRoot, "GamePart2.zip");

        var c1 = await ArchiveEngineService.CreateArchiveAsync(
            [Path.Combine(srcA, "game.exe"), Path.Combine(srcA, "data")],
            new ArchiveCreateOptions(zipA, ArchiveOutputFormat.Zip, ArchiveCompressionLevel.Fast));
        var c2 = await ArchiveEngineService.CreateArchiveAsync(
            [Path.Combine(srcB, "patch.dll"), Path.Combine(srcB, "data")],
            new ArchiveCreateOptions(zipB, ArchiveOutputFormat.Zip, ArchiveCompressionLevel.Fast));
        Assert.Equal(0, c1.FailedCount);
        Assert.Equal(0, c2.FailedCount);

        var mergedOut = Path.Combine(_tempRoot, "GameInstalled");
        var extractResult = await ArchiveEngineService.ExtractBatchAsync(
            [zipA, zipB],
            mergedOut,
            ArchiveExtractionMode.MergeIntoSingleFolder,
            FileCollisionBehavior.Overwrite);

        Assert.Equal(0, extractResult.FailedCount);
        Assert.Equal(2, extractResult.ArchivesProcessed);
        Assert.Equal("GAME_BIN", File.ReadAllText(Path.Combine(mergedOut, "game.exe")));
        Assert.Equal("PATCH_BIN", File.ReadAllText(Path.Combine(mergedOut, "patch.dll")));
        Assert.Equal("ALPHA", File.ReadAllText(Path.Combine(mergedOut, "data", "part1.txt")));
        Assert.Equal("BETA", File.ReadAllText(Path.Combine(mergedOut, "data", "part2.txt")));

        // Also test SubfolderPerArchive mode
        var subOut = Path.Combine(_tempRoot, "SubfoldersOut");
        var subResult = await ArchiveEngineService.ExtractBatchAsync(
            [zipA, zipB],
            subOut,
            ArchiveExtractionMode.SubfolderPerArchive,
            FileCollisionBehavior.Overwrite);
        Assert.Equal(0, subResult.FailedCount);
        Assert.True(File.Exists(Path.Combine(subOut, "GamePart1", "game.exe")));
        Assert.True(File.Exists(Path.Combine(subOut, "GamePart2", "patch.dll")));
    }

    [Fact]
    public async Task SevenZip_EncryptedHeaders_ListPreviewTestAndExtractRoundtrip()
    {
        var inputFile = Path.Combine(_tempRoot, "secret_notes.txt");
        File.WriteAllText(inputFile, "Top secret WAOM Wave 5 payload!");

        var arcPath = Path.Combine(_tempRoot, "vault.7z");
        var create = await ArchiveEngineService.CreateArchiveAsync(
            [inputFile],
            new ArchiveCreateOptions(
                OutputPath: arcPath,
                Format: ArchiveOutputFormat.SevenZip,
                Level: ArchiveCompressionLevel.Normal,
                Password: "waom-password-123",
                EncryptHeaders: true,
                SolidMode: true));
        Assert.Equal(0, create.FailedCount);
        Assert.True(File.Exists(arcPath));

        // Listing without password should signal PasswordRequired
        var noPwEntries = ArchiveEngineService.ListEntries(arcPath, password: null, out var pwRequired, out _);
        Assert.True(pwRequired);
        Assert.Empty(noPwEntries);

        // Listing WITH password succeeds
        var entries = ArchiveEngineService.ListEntries(arcPath, "waom-password-123", out var pwReq2, out var listErr);
        Assert.False(pwReq2);
        Assert.Null(listErr);
        Assert.Single(entries);

        // Zero-extract in-memory preview
        var (bytes, truncated, _, prevErr) = ArchiveEngineService.ExtractSingleEntryToBytes(
            arcPath, entries[0].Index, maxBytes: 65536, password: "waom-password-123");
        Assert.Null(prevErr);
        Assert.False(truncated);
        Assert.NotNull(bytes);
        Assert.Equal("Top secret WAOM Wave 5 payload!", Encoding.UTF8.GetString(bytes!));

        // Integrity test
        var tests = await ArchiveEngineService.TestArchivesAsync([arcPath], "waom-password-123");
        Assert.Single(tests);
        Assert.True(tests[0].Passed, tests[0].Message);

        // Full extraction
        var outDir = Path.Combine(_tempRoot, "vault_out");
        var ext = await ArchiveEngineService.ExtractBatchAsync(
            [arcPath], outDir, ArchiveExtractionMode.MergeIntoSingleFolder, FileCollisionBehavior.Overwrite, "waom-password-123");
        Assert.Equal(0, ext.FailedCount);
        Assert.Equal("Top secret WAOM Wave 5 payload!", File.ReadAllText(Path.Combine(outDir, "secret_notes.txt")));
    }

    [Fact]
    public async Task TarZst_CreateListPreviewTestAndExtractRoundtrip()
    {
        var inputDir = Path.Combine(_tempRoot, "zst_src");
        Directory.CreateDirectory(inputDir);
        File.WriteAllText(Path.Combine(inputDir, "readme.md"), "# Zstd Archive Test");

        var arcPath = Path.Combine(_tempRoot, "bundle.tar.zst");
        var created = await ArchiveEngineService.CreateArchiveAsync(
            [inputDir],
            new ArchiveCreateOptions(arcPath, ArchiveOutputFormat.TarZst, ArchiveCompressionLevel.Fast));
        Assert.Equal(0, created.FailedCount);
        Assert.True(File.Exists(arcPath));

        var entries = ArchiveEngineService.ListEntries(arcPath, null, out _, out var err);
        Assert.Null(err);
        Assert.Contains(entries, e => e.Name.Equals("readme.md", StringComparison.OrdinalIgnoreCase));

        var fileEntry = entries.First(e => !e.IsDirectory);
        var (previewBytes, _, _, prevErr) = ArchiveEngineService.ExtractSingleEntryToBytes(arcPath, fileEntry.Index);
        Assert.Null(prevErr);
        Assert.Equal("# Zstd Archive Test", Encoding.UTF8.GetString(previewBytes!));

        var testRes = await ArchiveEngineService.TestArchivesAsync([arcPath]);
        Assert.Single(testRes);
        Assert.True(testRes[0].Passed, testRes[0].Message);

        var outDir = Path.Combine(_tempRoot, "zst_out");
        var ext = await ArchiveEngineService.ExtractBatchAsync([arcPath], outDir);
        Assert.Equal(0, ext.FailedCount);
        Assert.Equal("# Zstd Archive Test", File.ReadAllText(Path.Combine(outDir, "zst_src", "readme.md")));
    }

    [Fact]
    public void ValidateArchiveEntryPathsStrict_BlocksZipSlipAndNtfsAds()
    {
        Assert.False(ArchiveEngineService.ValidateArchiveEntryPathsStrict(["../escape.exe"], _tempRoot, out _));
        Assert.False(ArchiveEngineService.ValidateArchiveEntryPathsStrict([@"C:\Windows\evil.dll"], _tempRoot, out _));
        Assert.False(ArchiveEngineService.ValidateArchiveEntryPathsStrict(["safe.txt:hiddenstream"], _tempRoot, out _));
        Assert.True(ArchiveEngineService.ValidateArchiveEntryPathsStrict(["folder/sub/file.txt"], _tempRoot, out _));
    }

    [Fact]
    public async Task TestArchivesAsync_FailsCleanlyOnCorruptedArchive()
    {
        var corruptPath = Path.Combine(_tempRoot, "corrupt.7z");
        File.WriteAllBytes(corruptPath, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04, 0xFF, 0xFE, 0x01, 0x02]);

        var results = await ArchiveEngineService.TestArchivesAsync([corruptPath]);
        Assert.Single(results);
        Assert.False(results[0].Passed);
    }

    [Fact]
    public void DisplayLayoutProfile_PreservesAreIconsGroupedInFoldersFlag()
    {
        var profile = new DisplayLayoutProfile(
            Id: "test_grouped_flag",
            Name: "Grouped Test",
            MonitorCount: 2,
            ExactTopologySignature: "sig",
            ResolutionSignature: "2560x1440",
            IconPlacementMode: IconPlacementMode.ExactSavedPositions,
            TargetMonitorIndex: 0,
            RestoreIcons: true,
            RestoreWindows: true,
            Icons: [],
            Windows: [],
            SavedUtc: DateTimeOffset.UtcNow,
            AreIconsGroupedInFolders: true);

        Assert.True(profile.AreIconsGroupedInFolders);
        var ungrouped = profile with { AreIconsGroupedInFolders = false };
        Assert.False(ungrouped.AreIconsGroupedInFolders);
    }
}
