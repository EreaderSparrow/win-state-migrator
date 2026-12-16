using System.Text;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class GameBackupFixAndMultiWindowsTests : IDisposable
{
    private readonly string _tempRoot;

    public GameBackupFixAndMultiWindowsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_multiwin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task LudusaviWildcard_DoesNotSweepPackagesOrMyGamesAndAllowsSiblingUwpGames()
    {
        const string yaml = """
            Yakuza 3 Remastered:
              files:
                "<winLocalAppData>/Packages/SEGAofAmericaInc.Yakuza3PC_*/SystemAppData/wgs":
                  tags:
                    - save
                  when:
                    - os: windows
            Super DX-Ball:
              files:
                "<winDocuments>/My Games/Super DX-Ball *":
                  tags:
                    - save
                  when:
                    - os: windows
            Minecraft Bedrock Edition:
              files:
                "<winLocalAppData>/Packages/Microsoft.MinecraftUWP_*/LocalState/games/com.mojang":
                  tags:
                    - save
                  when:
                    - os: windows
            Terraria:
              files:
                "<winDocuments>/My Games/Terraria":
                  tags:
                    - save
                  when:
                    - os: windows
            """;

        var db = LudusaviManifestParser.ParseText(yaml);

        var userProfile = Path.Combine(_tempRoot, "Users", "Tarik");
        var localAppData = Path.Combine(userProfile, "AppData", "Local");
        var docs = Path.Combine(userProfile, "Documents");

        // Windows system UWP app (must NEVER be grabbed by Yakuza 3 wildcard!)
        var systemUwpDir = Path.Combine(localAppData, "Packages", "MicrosoftWindows.Client.CBS_cw5n1h2txyewy", "Settings");
        Directory.CreateDirectory(systemUwpDir);
        await File.WriteAllTextAsync(Path.Combine(systemUwpDir, "settings.dat"), "WINDOWS_SYSTEM");

        // Real UWP game: Minecraft Bedrock (must be discovered and NOT blocked by claimedRoots!)
        var mcDir = Path.Combine(localAppData, "Packages", "Microsoft.MinecraftUWP_8wekyb3d8bbwe", "LocalState", "games", "com.mojang");
        Directory.CreateDirectory(mcDir);
        await File.WriteAllTextAsync(Path.Combine(mcDir, "level.dat"), "MC_BEDROCK_WORLD");

        // Real My Games title: Terraria (must NOT be stolen by non-existent Super DX-Ball *)
        var terrariaDir = Path.Combine(docs, "My Games", "Terraria");
        Directory.CreateDirectory(terrariaDir);
        await File.WriteAllTextAsync(Path.Combine(terrariaDir, "world1.wld"), "TERRARIA_WORLD");

        var tokens = BuildFakeTokens(_tempRoot, userProfile);
        var scanner = new DiscoveryScanner(new PathTokenizer(tokens));

        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false,
            SelectedGameDrives: [],
            IncludeUniversalGameSaveScan: true,
            FilterCategory: CategoryMapper.Gaming,
            LudusaviManifest: db));

        var gaming = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Gaming);

        // Yakuza 3 and Super DX-Ball are NOT installed — must NOT produce false positives or steal sibling folders
        Assert.DoesNotContain(gaming.Items, i => i.DisplayName.Contains("Yakuza 3", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gaming.Items, i => i.DisplayName.Contains("Super DX-Ball", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gaming.Items.SelectMany(i => i.Files), f => f.TokenizedDestination.Contains("Client.CBS", StringComparison.OrdinalIgnoreCase));

        // Real UWP Minecraft Bedrock AND Terraria MUST be discovered cleanly
        Assert.Contains(gaming.Items, i => i.DisplayName.Contains("Minecraft Bedrock", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(gaming.Items, i => i.DisplayName.Contains("Terraria", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LudusaviWildcard_TrailingFileGlobAndTruncationWarning()
    {
        const string yaml = """
            GlobGame:
              files:
                "<winDocuments>/GlobGameDir/*.sav":
                  tags:
                    - save
                  when:
                    - os: windows
            """;

        var db = LudusaviManifestParser.ParseText(yaml);
        var userProfile = Path.Combine(_tempRoot, "Users", "Player");
        var gameDir = Path.Combine(userProfile, "Documents", "GlobGameDir");
        Directory.CreateDirectory(gameDir);

        await File.WriteAllTextAsync(Path.Combine(gameDir, "slot1.sav"), "SAVE1");
        await File.WriteAllTextAsync(Path.Combine(gameDir, "slot2.sav"), "SAVE2");
        await File.WriteAllTextAsync(Path.Combine(gameDir, "slot3.sav"), "SAVE3");
        await File.WriteAllTextAsync(Path.Combine(gameDir, "readme.txt"), "NOT_A_SAVE");

        var scanner = new DiscoveryScanner(new PathTokenizer(BuildFakeTokens(_tempRoot, userProfile)));
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false,
            SelectedGameDrives: [],
            IncludeUniversalGameSaveScan: true,
            FilterCategory: CategoryMapper.Gaming,
            LudusaviManifest: db,
            MaxFilesPerGame: 2));

        var gaming = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Gaming);
        var item = Assert.Single(gaming.Items, i => i.DisplayName.Contains("GlobGame", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(2, item.Files.Count);
        Assert.All(item.Files, f => Assert.EndsWith(".sav", f.SourceAbsolutePath, StringComparison.OrdinalIgnoreCase));
        Assert.True(item.IsTruncated);
        Assert.False(string.IsNullOrWhiteSpace(item.TruncationWarning));
        Assert.NotNull(result.Warnings);
        Assert.Contains(result.Warnings!, w => w.Message.Contains("GlobGame", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BackupEngine_RetriesViaVssWhenDirectReadThrowsByteRangeLockException()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "Gamer");
        var saveDir = Path.Combine(userProfile, "AppData", "Local", "TestGame");
        Directory.CreateDirectory(saveDir);
        var lockedFile = Path.Combine(saveDir, "LOCK");
        await File.WriteAllTextAsync(lockedFile, "SHADOW_RECOVERED_CONTENT");

        var tokens = BuildFakeTokens(_tempRoot, userProfile);
        var tokenizer = new PathTokenizer(tokens);
        var fakeReader = new ByteRangeLockedVssReader(lockedFile, "SHADOW_RECOVERED_CONTENT");
        var engine = new BackupEngine(tokenizer, vssReaderFactory: () => fakeReader);

        var fi = new FileInfo(lockedFile);
        var tok = tokenizer.Tokenize(lockedFile);
        var item = new DiscoveredItem(
            Id: "test:locked",
            DisplayName: "Test Locked Game",
            Category: CategoryMapper.Gaming,
            SourceKind: DiscoverySourceKind.CustomFolder,
            SignatureId: "test-locked",
            TokenizedDisplayPath: tok,
            DefaultSelected: true,
            Files: [new DiscoveredFileEntry(lockedFile, tok, PathTokenizer.ToArchiveRelativePath(tok), CategoryMapper.Gaming, "test-locked", fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero), false)],
            RegistryTargets: []);

        var destDir = Path.Combine(_tempRoot, "BackupOut");
        var summary = await engine.RunBackupAsync(
            [item],
            new BackupOptions(
                DestinationPath: destDir,
                SnapshotMode: SnapshotMode.IncrementalUpdateExisting,
                Compression: CompressionKind.None,
                IncludeRegistry: false,
                ExportInstalledApps: false,
                VerifyIntegrityAfterBackup: true));

        Assert.True(summary.Succeeded);
        Assert.Equal(1, summary.TotalFilesBackedUp);
        Assert.Equal(1, summary.VssFilesRead);
        Assert.Equal(0, summary.SkippedLockedFiles);
        Assert.True(fakeReader.FallbackCalled);
        Assert.Empty(Directory.EnumerateFiles(destDir, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task GameSaveDiscovery_SkipsThunderbirdProfilesFalsePositive()
    {
        var fakeDriveF = Path.Combine(_tempRoot, "FakeDriveF");
        var tbDir = Path.Combine(fakeDriveF, "Save drive papa", "Thunderbird");
        var tbProfile = Path.Combine(tbDir, "Profiles", "p7itonk2.default");
        Directory.CreateDirectory(tbProfile);
        await File.WriteAllTextAsync(Path.Combine(tbDir, "thunderbird.exe"), "FAKE_EXE");
        await File.WriteAllTextAsync(Path.Combine(tbProfile, "abook.mab"), "ADDRESS_BOOK");
        await File.WriteAllTextAsync(Path.Combine(tbProfile, "prefs.js"), "PREFS");

        // Also add a legitimate portable game with a Saves folder to verify real portable games still work
        var portableGame = Path.Combine(fakeDriveF, "Games", "HollowKnightPortable");
        var saveSub = Path.Combine(portableGame, "Saves");
        Directory.CreateDirectory(saveSub);
        await File.WriteAllTextAsync(Path.Combine(portableGame, "hollow_knight.exe"), "GAME_EXE");
        await File.WriteAllTextAsync(Path.Combine(saveSub, "user1.dat"), "GAME_SAVE_DATA");

        var userProfile = Path.Combine(_tempRoot, "Users", "Empty");
        Directory.CreateDirectory(userProfile);
        var tokenizer = new PathTokenizer(BuildFakeTokens(_tempRoot, userProfile));
        var service = new GameSaveDiscoveryService(tokenizer);

        var items = new List<DiscoveredItem>();
        service.ScanUniversalGameSaves(
            new ScanOptions(SelectedGameDrives: [fakeDriveF]),
            new GlobFilterEngine(new GlobalIgnoreRules()),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            [],
            items.Add,
            null,
            CancellationToken.None);

        Assert.DoesNotContain(items, i => i.DisplayName.Contains("Thunderbird", StringComparison.OrdinalIgnoreCase)
                                       || i.DisplayName.Contains("Save drive papa", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, i => i.DisplayName.Contains("HollowKnightPortable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MultiWindows_DetectsMultipleInstancesPointsMissingDownloadsAndCombinesKeepBoth()
    {
        // Simulate 3 drives: DriveC (Active Windows - Tarik), DriveE (Secondary Windows - user), DriveD (Data drive with custom Downloads)
        var driveC = Path.Combine(_tempRoot, "DriveC") + Path.DirectorySeparatorChar;
        var driveE = Path.Combine(_tempRoot, "DriveE") + Path.DirectorySeparatorChar;
        var driveD = Path.Combine(_tempRoot, "DriveD") + Path.DirectorySeparatorChar;

        var cProfile = Path.Combine(driveC, "Users", "Tarik");
        var cDownloads = Path.Combine(cProfile, "Downloads");
        Directory.CreateDirectory(Path.Combine(driveC, "Windows", "System32"));
        Directory.CreateDirectory(cDownloads);
        await File.WriteAllTextAsync(Path.Combine(cDownloads, "only_c.txt"), "FROM_C");
        await File.WriteAllTextAsync(Path.Combine(cDownloads, "shared_same.txt"), "IDENTICAL_CONTENT");
        await File.WriteAllTextAsync(Path.Combine(cDownloads, "notes.txt"), "NOTES_FROM_C_NEWER");
        File.SetLastWriteTimeUtc(Path.Combine(cDownloads, "notes.txt"), new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));

        var eProfile = Path.Combine(driveE, "Users", "user");
        var eDownloads = Path.Combine(eProfile, "Downloads");
        Directory.CreateDirectory(Path.Combine(driveE, "Windows", "System32"));
        Directory.CreateDirectory(eDownloads);
        await File.WriteAllTextAsync(Path.Combine(eDownloads, "only_e.txt"), "FROM_E");
        await File.WriteAllTextAsync(Path.Combine(eDownloads, "shared_same.txt"), "IDENTICAL_CONTENT");
        await File.WriteAllTextAsync(Path.Combine(eDownloads, "notes.txt"), "NOTES_FROM_E_DIFFERENT");
        File.SetLastWriteTimeUtc(Path.Combine(eDownloads, "notes.txt"), new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc));

        var dCustomDownloads = Path.Combine(driveD, "MyStuff", "Incoming");
        Directory.CreateDirectory(dCustomDownloads);
        await File.WriteAllTextAsync(Path.Combine(dCustomDownloads, "from_d.txt"), "FROM_D");

        var activeTokens = WindowsInstallationDetector.BuildTokensForSecondaryWindows(driveC, cProfile);

        // 1. Detect both Windows instances automatically
        var instances = WindowsInstallationDetector.DetectWindowsInstances(
            driveRoots: [driveC, driveE, driveD],
            activeSystemDriveOverride: driveC,
            activeUserNameOverride: "Tarik",
            activeMachineTokensOverride: activeTokens);

        Assert.Equal(2, instances.Count);
        Assert.Contains(instances, i => i.IsActiveWindows && i.UserName == "Tarik");
        Assert.Contains(instances, i => !i.IsActiveWindows && i.UserName == "user");

        // 2. Build contexts without override -> DriveD should report MissingFolderPrompt for Downloads
        var contextsInitial = WindowsInstallationDetector.BuildDriveContexts(
            persistedOverrides: null,
            driveRootsOverride: [driveC, driveE, driveD],
            activeSystemDriveOverride: driveC,
            activeUserNameOverride: "Tarik",
            activeMachineTokensOverride: activeTokens);

        var dCtxMissing = Assert.Single(contextsInitial, c => c.Kind == DriveContextKind.DataDrive);
        var scanner = new DiscoveryScanner();
        var dScanMissing = await scanner.ScanSystemAsync(new ScanOptions(
            FilterCategory: CategoryMapper.Downloads,
            TargetDriveContext: dCtxMissing,
            IncludeRegistry: false,
            IncludeUniversalGameSaveScan: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false));

        Assert.NotNull(dScanMissing.MissingFolders);
        Assert.Contains(dScanMissing.MissingFolders!, m => m.TokenName == "%DOWNLOADS%");

        // 3. Point DriveD Downloads -> D:\MyStuff\Incoming and verify canonical tokenization %DOWNLOADS%\from_d.txt
        var overrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [dCtxMissing.ContextId] = new(StringComparer.OrdinalIgnoreCase) { ["%DOWNLOADS%"] = dCustomDownloads }
        };
        var contextsWithOverride = WindowsInstallationDetector.BuildDriveContexts(
            persistedOverrides: overrides,
            driveRootsOverride: [driveC, driveE, driveD],
            activeSystemDriveOverride: driveC,
            activeUserNameOverride: "Tarik",
            activeMachineTokensOverride: activeTokens);

        var cCtx = Assert.Single(contextsWithOverride, c => c.IsActiveWindows);
        var eCtx = Assert.Single(contextsWithOverride, c => c.Kind == DriveContextKind.SecondaryWindows);
        var dCtx = Assert.Single(contextsWithOverride, c => c.Kind == DriveContextKind.DataDrive);

        async Task<string> BackupDownloadsForContext(SourceDriveContext ctx, string destSub)
        {
            var scan = await scanner.ScanSystemAsync(new ScanOptions(
                FilterCategory: CategoryMapper.Downloads,
                TargetDriveContext: ctx,
                IncludeRegistry: false,
                IncludeUniversalGameSaveScan: false,
                IncludeAppDataHarvester: false,
                IncludeRootDriveFolders: false));
            var dlCat = Assert.Single(scan.Categories, c => c.Name == CategoryMapper.Downloads);
            Assert.All(dlCat.Items.SelectMany(i => i.Files), f => Assert.StartsWith("%DOWNLOADS%", f.TokenizedDestination, StringComparison.OrdinalIgnoreCase));

            var outDir = Path.Combine(_tempRoot, "Backups", "Downloads", destSub);
            var engine = new BackupEngine(new PathTokenizer(ctx.EffectiveTokens));
            var sum = await engine.RunBackupAsync(
                dlCat.Items.ToList(),
                new BackupOptions(
                    DestinationPath: outDir,
                    SnapshotMode: SnapshotMode.IncrementalUpdateExisting,
                    Compression: CompressionKind.None,
                    IncludeRegistry: false,
                    ExportInstalledApps: false,
                    VerifyIntegrityAfterBackup: true,
                    SourceContext: ctx));
            Assert.True(sum.Succeeded);
            return sum.SnapshotDirectory;
        }

        var snapC = await BackupDownloadsForContext(cCtx, "Win_C_Tarik");
        var snapE = await BackupDownloadsForContext(eCtx, "Win_E_user");
        var snapD = await BackupDownloadsForContext(dCtx, "Drive_D");

        // 4. Combine all 3 Downloads backups using KeepBothIfContentDiffers
        var combinedDir = Path.Combine(_tempRoot, "Backups", "Downloads", "Combined");
        var mergeSummary = await BackupManagerService.MergeSnapshotsAsync(new SnapshotMergeOptions(
            SourceSnapshotDirectories: [snapC, snapE, snapD],
            OutputSnapshotDirectory: combinedDir,
            UseZstdCompression: false,
            DeleteSourceSnapshotsAfterMerge: false,
            DuplicatePolicy: MergeDuplicatePolicy.KeepBothIfContentDiffers,
            FilterCategories: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CategoryMapper.Downloads }));

        Assert.True(mergeSummary.Succeeded);
        Assert.Equal(3, mergeSummary.InputSnapshotsMerged);
        // only_c, only_e, from_d, shared_same (deduplicated), notes.txt (C newer), notes (from ...).txt (E differing) = 6 files!
        Assert.Equal(6, mergeSummary.TotalUniqueFilesKept);
        Assert.Equal(1, mergeSummary.DuplicateFilesDeduplicated);
        Assert.Equal(1, mergeSummary.RenamedConflictsKept);
        Assert.False(string.IsNullOrWhiteSpace(mergeSummary.ReportLogPath));
        Assert.True(File.Exists(mergeSummary.ReportLogPath));
        Assert.NotNull(mergeSummary.AuditLog);
        Assert.Contains(mergeSummary.AuditLog!, e => e.Stage.Equals("Verify", StringComparison.OrdinalIgnoreCase) && e.Severity == AuditSeverity.Success);

        var (_, combinedManifest) = await SmartRestoreEngine.LoadSnapshotAsync(combinedDir);
        Assert.NotNull(combinedManifest.MergedSources);
        Assert.Equal(3, combinedManifest.MergedSources!.Count);
        Assert.Contains(combinedManifest.Files, f => f.TokenizedDestination.Equals(@"%DOWNLOADS%\notes.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(combinedManifest.Files, f => f.TokenizedDestination.Contains("notes (from ", StringComparison.OrdinalIgnoreCase));

        // 5. Verify SmartRestore restores all 6 combined Downloads files into a fresh target Downloads folder
        var targetDownloads = Path.Combine(_tempRoot, "FreshPC", "Downloads");
        var restoreEngine = new SmartRestoreEngine();
        var restoreSummary = await restoreEngine.ExecuteRestoreAsync(
            combinedManifest,
            new RestoreOptions(
                SnapshotDirectory: combinedDir,
                ConfigOnlyOverlay: false,
                EnableFileRepathing: false,
                IncludeRegistry: false,
                GlobalConflictMode: ConflictResolutionMode.OverwriteExisting,
                CustomTargetTokens: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["%DOWNLOADS%"] = targetDownloads
                }));

        Assert.True(restoreSummary.Succeeded);
        Assert.Equal(6, restoreSummary.FilesRestored);
        Assert.Equal("NOTES_FROM_C_NEWER", await File.ReadAllTextAsync(Path.Combine(targetDownloads, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(targetDownloads, "only_c.txt")));
        Assert.True(File.Exists(Path.Combine(targetDownloads, "only_e.txt")));
        Assert.True(File.Exists(Path.Combine(targetDownloads, "from_d.txt")));
    }

    [Fact]
    public void DiskSpacePreflight_BlocksInsufficientSpaceDetectsFat32LimitAndIdentifiesDiskFullHResult()
    {
        var insufficient = DiskSpacePreflightService.CheckDestinationSpace(
            @"D:\Backups",
            estimatedRequiredBytes: 10L * 1024 * 1024 * 1024, // 10 GB
            availableBytesOverride: 4L * 1024 * 1024 * 1024,  // 4 GB
            driveFormatOverride: "NTFS");
        Assert.False(insufficient.HasEnoughSpace);
        Assert.True(insufficient.ShortfallBytes > 6L * 1024 * 1024 * 1024);

        var sufficient = DiskSpacePreflightService.CheckDestinationSpace(
            @"D:\Backups",
            estimatedRequiredBytes: 2L * 1024 * 1024 * 1024,
            availableBytesOverride: 50L * 1024 * 1024 * 1024,
            driveFormatOverride: "NTFS");
        Assert.True(sufficient.HasEnoughSpace);
        Assert.False(sufficient.IsTightSpace);

        var fat32Blocked = DiskSpacePreflightService.CheckDestinationSpace(
            @"E:\Backups",
            estimatedRequiredBytes: 5L * 1024 * 1024 * 1024,
            individualFileSizes: [5L * 1024 * 1024 * 1024],
            availableBytesOverride: 64L * 1024 * 1024 * 1024,
            driveFormatOverride: "FAT32");
        Assert.False(fat32Blocked.HasEnoughSpace);
        Assert.Equal(1, fat32Blocked.OversizedFat32FileCount);

        var diskFullEx = new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
        Assert.True(DiskSpacePreflightService.IsDiskFullException(diskFullEx));
        Assert.False(DiskSpacePreflightService.IsDiskFullException(new IOException("Access denied", unchecked((int)0x80070005))));
    }

    private static Dictionary<string, string> BuildFakeTokens(string tempRoot, string userProfile) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["%USERPROFILE%"] = userProfile,
        ["%APPDATA%"] = Path.Combine(userProfile, "AppData", "Roaming"),
        ["%LOCALAPPDATA%"] = Path.Combine(userProfile, "AppData", "Local"),
        ["%LOCALLOW%"] = Path.Combine(userProfile, "AppData", "LocalLow"),
        ["%DOCUMENTS%"] = Path.Combine(userProfile, "Documents"),
        ["%DESKTOP%"] = Path.Combine(userProfile, "Desktop"),
        ["%DOWNLOADS%"] = Path.Combine(userProfile, "Downloads"),
        ["%PICTURES%"] = Path.Combine(userProfile, "Pictures"),
        ["%VIDEOS%"] = Path.Combine(userProfile, "Videos"),
        ["%SAVEDGAMES%"] = Path.Combine(userProfile, "Saved Games"),
        ["%PUBLICDOCUMENTS%"] = Path.Combine(tempRoot, "Users", "Public", "Documents"),
        ["%PUBLIC%"] = Path.Combine(tempRoot, "Users", "Public"),
        ["%PROGRAMDATA%"] = Path.Combine(tempRoot, "ProgramData"),
        ["%PROGRAMFILES%"] = Path.Combine(tempRoot, "Program Files"),
        ["%PROGRAMFILESX86%"] = Path.Combine(tempRoot, "Program Files (x86)"),
        ["%SYSTEMDRIVE%"] = Path.GetPathRoot(tempRoot)!.TrimEnd('\\')
    };

    private sealed class ByteRangeLockedVssReader : IVssFileReader
    {
        private readonly string _lockedPath;
        private readonly string _fallbackContent;

        public ByteRangeLockedVssReader(string lockedPath, string fallbackContent)
        {
            _lockedPath = lockedPath;
            _fallbackContent = fallbackContent;
        }

        public bool FallbackCalled { get; private set; }

        public (Stream Stream, bool UsedVss) OpenForBackupRead(string absoluteFilePath)
        {
            if (absoluteFilePath.Equals(_lockedPath, StringComparison.OrdinalIgnoreCase))
            {
                // Simulate Windows FileShare.ReadWrite succeeding on Open, then throwing ERROR_LOCK_VIOLATION on ReadAsync
                return (new ThrowingLockReadStream(), false);
            }

            return (File.OpenRead(absoluteFilePath), false);
        }

        public Stream OpenFromVssFallback(string absoluteFilePath, IOException readException)
        {
            FallbackCalled = true;
            return new MemoryStream(Encoding.UTF8.GetBytes(_fallbackContent));
        }

        public void Dispose() { }
    }

    private sealed class ThrowingLockReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 16;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("The process cannot access the file because another process has locked a portion of the file.", unchecked((int)0x80070021));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The process cannot access the file because another process has locked a portion of the file.", unchecked((int)0x80070021));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
