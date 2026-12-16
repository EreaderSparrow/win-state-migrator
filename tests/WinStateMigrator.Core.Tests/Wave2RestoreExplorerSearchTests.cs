using System.Text;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave2RestoreExplorerSearchTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave2RestoreExplorerSearchTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_wave2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task SmartRestore_NonClobberingBakAndReadOnlyClear()
    {
        var sourceDir = Path.Combine(_tempRoot, "src");
        var snapDir = Path.Combine(_tempRoot, "snap");
        var targetDir = Path.Combine(_tempRoot, "target");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(targetDir);

        var srcFile = Path.Combine(sourceDir, "config.ini");
        await File.WriteAllTextAsync(srcFile, "from_backup=1");

        var srcTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%DOCUMENTS%"] = sourceDir
        };
        var srcTokenizer = new PathTokenizer(srcTokens);
        var tok = srcTokenizer.Tokenize(srcFile);
        var fi = new FileInfo(srcFile);

        var item = new DiscoveredItem(
            "cfg:1", "config", CategoryMapper.Documents, DiscoverySourceKind.ProfileFolder, null, tok, true,
            [new DiscoveredFileEntry(srcFile, tok, PathTokenizer.ToArchiveRelativePath(tok), CategoryMapper.Documents, null, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero), false)],
            []);

        var backupEngine = new BackupEngine(srcTokenizer);
        var backupSummary = await backupEngine.RunBackupAsync(
            [item],
            new BackupOptions(snapDir, SnapshotMode.IncrementalUpdateExisting, CompressionKind.None, IncludeRegistry: false, ExportInstalledApps: false, VerifyIntegrityAfterBackup: true));
        Assert.True(backupSummary.Succeeded);

        var (_, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(snapDir);
        var targetFile = Path.Combine(targetDir, "config.ini");
        await File.WriteAllTextAsync(targetFile, "ORIGINAL_V1");
        File.SetAttributes(targetFile, FileAttributes.ReadOnly);

        var restoreEngine = new SmartRestoreEngine();
        var restoreOpts = new RestoreOptions(
            SnapshotDirectory: snapDir,
            ConfigOnlyOverlay: false,
            EnableFileRepathing: false,
            IncludeRegistry: false,
            GlobalConflictMode: ConflictResolutionMode.BackupExistingToBak,
            CustomTargetTokens: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["%DOCUMENTS%"] = targetDir
            });

        // Run #1: clears ReadOnly, saves ORIGINAL_V1 to timestamped .bak, writes from_backup=1
        var r1 = await restoreEngine.ExecuteRestoreAsync(manifest, restoreOpts);
        Assert.True(r1.Succeeded);
        Assert.Equal(1, r1.FilesBackedUpToBak);
        Assert.Equal("from_backup=1", await File.ReadAllTextAsync(targetFile));

        // Modify live file & Run #2: creates a SECOND non-clobbering .bak without overwriting ORIGINAL_V1!
        await File.WriteAllTextAsync(targetFile, "LIVE_V2");
        var r2 = await restoreEngine.ExecuteRestoreAsync(manifest, restoreOpts);
        Assert.True(r2.Succeeded);
        Assert.Equal(1, r2.FilesBackedUpToBak);

        var bakFiles = Directory.GetFiles(targetDir, "config.ini*.bak");
        Assert.Equal(2, bakFiles.Length);
        var bakContents = bakFiles.Select(File.ReadAllText).ToList();
        Assert.Contains("ORIGINAL_V1", bakContents);
        Assert.Contains("LIVE_V2", bakContents);
    }

    [Fact]
    public async Task FileInspector_PreviewsUtf16RegFileAsReadableTextNotHex()
    {
        var regPath = Path.Combine(_tempRoot, "hkcu_export.reg");
        var content = "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\WAOM]\r\n\"Theme\"=\"Dark\"\r\n";
        await File.WriteAllTextAsync(regPath, content, Encoding.Unicode);

        var preview = await FileInspectorService.ReadFilePreviewAsync(regPath);
        Assert.False(preview.IsBinaryHex);
        Assert.Contains("UTF-16 LE", preview.SummaryHeader);
        Assert.Contains("Windows Registry Editor Version 5.00", preview.Content);
        Assert.Contains("\"Theme\"=\"Dark\"", preview.Content);
    }

    [Fact]
    public void FileManagement_ValidateExternalArchiveEntries_BlocksZipSlipAndAbsolutePaths()
    {
        var dest = Path.Combine(_tempRoot, "extract");
        Directory.CreateDirectory(dest);

        Assert.True(FileManagementService.ValidateExternalArchiveEntryPaths(
            ["folder/readme.txt", "nested/sub/save.dat"], dest, out var okErr));
        Assert.Null(okErr);

        Assert.False(FileManagementService.ValidateExternalArchiveEntryPaths(
            ["safe.txt", "../../evil.exe"], dest, out var travErr));
        Assert.NotNull(travErr);

        Assert.False(FileManagementService.ValidateExternalArchiveEntryPaths(
            [@"C:\Windows\System32\evil.dll"], dest, out var absErr));
        Assert.NotNull(absErr);
    }

    [Fact]
    public void AdvancedSearch_TryParseSizeFilter_ParsesUnitsAndRejectsInvalidInput()
    {
        Assert.True(AdvancedSearchService.TryParseSizeFilter("100", "MB", out var mb, out var err1));
        Assert.Equal(100L * 1024 * 1024, mb);
        Assert.Null(err1);

        Assert.True(AdvancedSearchService.TryParseSizeFilter("2.5 GB", "MB", out var gb, out var err2));
        Assert.Equal((long)(2.5 * 1024 * 1024 * 1024), gb);
        Assert.Null(err2);

        Assert.False(AdvancedSearchService.TryParseSizeFilter("not_a_size", "MB", out var bad, out var err3));
        Assert.Null(bad);
        Assert.NotNull(err3);

        Assert.False(AdvancedSearchService.TryParseSizeFilter("-10", "MB", out _, out var err4));
        Assert.NotNull(err4);
    }

    [Fact]
    public void AdvancedSearch_ResolveDatePreset_TodayUsesLocalMidnight()
    {
        // 2026-12-15 21:00 EST (-05:00) == 2026-12-16 02:00 UTC
        // Local midnight is 2026-12-15 00:00 EST == 2026-12-15 05:00 UTC (NOT 2026-12-16 00:00 UTC!)
        var estEvening = new DateTimeOffset(2026, 12, 15, 21, 0, 0, TimeSpan.FromHours(-5));
        var (afterUtc, beforeUtc) = AdvancedSearchService.ResolveDatePreset("Today", estEvening);

        Assert.Null(beforeUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 5, 0, 0, TimeSpan.Zero), afterUtc);
    }

    [Fact]
    public async Task AdvancedSearch_FindsFoldersAndDistributesBudgetAcrossMultipleRoots()
    {
        var rootA = Path.Combine(_tempRoot, "RootA");
        var rootB = Path.Combine(_tempRoot, "RootB");
        Directory.CreateDirectory(Path.Combine(rootA, "TargetProjectFolder"));
        Directory.CreateDirectory(rootB);

        // Create 30 subdirectories in RootA and 10 files in RootB, with MaxResults = 15
        for (var i = 0; i < 30; i++)
        {
            var sub = Path.Combine(rootA, $"sub_{i:D2}");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(sub, $"a_{i:D2}.txt"), "A");
        }

        for (var i = 0; i < 10; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(rootB, $"b_{i:D2}.txt"), "B");
        }

        // 1. Multi-root fair round-robin scan
        var results = new List<SearchMatch>();
        await foreach (var m in AdvancedSearchService.SearchAsync(new AdvancedSearchQuery(
            SearchRoots: [rootA, rootB],
            Extensions: [".txt"],
            MaxResults: 15)))
        {
            results.Add(m);
        }

        Assert.Equal(15, results.Count);
        Assert.Contains(results, r => r.FullPath.StartsWith(rootA, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(results, r => r.FullPath.StartsWith(rootB, StringComparison.OrdinalIgnoreCase));

        // 2. Folder search
        var folderMatches = new List<SearchMatch>();
        await foreach (var m in AdvancedSearchService.SearchAsync(new AdvancedSearchQuery(
            SearchRoots: [rootA],
            NameQuery: "TargetProject",
            IncludeFolders: true)))
        {
            folderMatches.Add(m);
        }

        Assert.Contains(folderMatches, m => m.IsDirectory && m.Name.Equals("TargetProjectFolder", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                // Clear ReadOnly attributes before deleting temp tree
                foreach (var f in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }
}
