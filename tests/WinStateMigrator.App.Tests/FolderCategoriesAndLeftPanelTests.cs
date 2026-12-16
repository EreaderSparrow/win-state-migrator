using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinStateMigrator.App.ViewModels;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.App.Tests;

public sealed class FolderCategoriesAndLeftPanelTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _userProfile;
    private readonly string _documentsDir;
    private readonly string _desktopDir;
    private readonly string _picturesDir;
    private readonly string _videosDir;
    private readonly string _downloadsDir;

    public FolderCategoriesAndLeftPanelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_ui_test_{Guid.NewGuid():N}");
        _userProfile = Path.Combine(_tempRoot, "Users", "TestUser");
        _documentsDir = Path.Combine(_userProfile, "Documents");
        _desktopDir = Path.Combine(_userProfile, "Desktop");
        _picturesDir = Path.Combine(_userProfile, "Pictures");
        _videosDir = Path.Combine(_userProfile, "Videos");
        _downloadsDir = Path.Combine(_userProfile, "Downloads");

        Directory.CreateDirectory(_documentsDir);
        Directory.CreateDirectory(_desktopDir);
        Directory.CreateDirectory(_picturesDir);
        Directory.CreateDirectory(_videosDir);
        Directory.CreateDirectory(_downloadsDir);
    }

    private SourceDriveContext BuildTestDriveContext()
    {
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%USERPROFILE%"] = _userProfile,
            ["%APPDATA%"] = Path.Combine(_userProfile, "AppData", "Roaming"),
            ["%LOCALAPPDATA%"] = Path.Combine(_userProfile, "AppData", "Local"),
            ["%LOCALLOW%"] = Path.Combine(_userProfile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = _documentsDir,
            ["%DESKTOP%"] = _desktopDir,
            ["%PICTURES%"] = _picturesDir,
            ["%VIDEOS%"] = _videosDir,
            ["%DOWNLOADS%"] = _downloadsDir,
            ["%SAVEDGAMES%"] = Path.Combine(_userProfile, "Saved Games"),
            ["%PUBLIC%"] = Path.Combine(_tempRoot, "Users", "Public"),
            ["%PUBLICDOCUMENTS%"] = Path.Combine(_tempRoot, "Users", "Public", "Documents"),
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        return new SourceDriveContext(
            ContextId: "test_win_c",
            Kind: DriveContextKind.ActiveWindows,
            DriveRoot: Path.GetPathRoot(_tempRoot)!,
            DriveLabel: "TestDrive (TestUser)",
            VolumeLabel: "Test",
            UserName: "TestUser",
            IsActiveWindows: true,
            BaseTokens: tokens,
            CustomTokenOverrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    private async Task PopulateRichDocumentsFolderAsync()
    {
        // 1 KB text file (oldest)
        var tinyTxt = Path.Combine(_documentsDir, "alpha_notes.txt");
        await File.WriteAllBytesAsync(tinyTxt, new byte[1024]);
        File.SetLastWriteTimeUtc(tinyTxt, new DateTime(2024, 1, 10, 10, 0, 0, DateTimeKind.Utc));

        // Word document (medium size, mid date)
        var wordDoc = Path.Combine(_documentsDir, "resume.docx");
        await File.WriteAllBytesAsync(wordDoc, new byte[24 * 1024]);
        File.SetLastWriteTimeUtc(wordDoc, new DateTime(2025, 3, 15, 14, 30, 0, DateTimeKind.Utc));

        // Large zip file (largest file on disk in test dir, newer date)
        var largeZip = Path.Combine(_documentsDir, "zeta_archive.zip");
        await File.WriteAllBytesAsync(largeZip, new byte[512 * 1024]);
        File.SetLastWriteTimeUtc(largeZip, new DateTime(2026, 2, 20, 8, 15, 0, DateTimeKind.Utc));

        // Subfolder "My Games" with 3 files inside
        var myGames = Path.Combine(_documentsDir, "My Games");
        var skyrimSaves = Path.Combine(myGames, "Skyrim");
        Directory.CreateDirectory(skyrimSaves);
        await File.WriteAllBytesAsync(Path.Combine(skyrimSaves, "save01.ess"), new byte[12 * 1024]);
        await File.WriteAllBytesAsync(Path.Combine(skyrimSaves, "save02.ess"), new byte[14 * 1024]);
        await File.WriteAllBytesAsync(Path.Combine(myGames, "settings.ini"), new byte[2 * 1024]);
        Directory.SetLastWriteTimeUtc(myGames, new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));

        // Subfolder "Projects" with 5 files inside (small total size, highest file count)
        var projects = Path.Combine(_documentsDir, "Projects");
        Directory.CreateDirectory(projects);
        for (var i = 1; i <= 5; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(projects, $"file_{i}.cs"), new byte[1000]);
        }
        Directory.SetLastWriteTimeUtc(projects, new DateTime(2025, 8, 5, 9, 45, 0, DateTimeKind.Utc));

        // Empty subfolder (0 files, 0 bytes)
        var emptyDir = Path.Combine(_documentsDir, "EmptyFolder");
        Directory.CreateDirectory(emptyDir);
        Directory.SetLastWriteTimeUtc(emptyDir, new DateTime(2023, 5, 1, 6, 0, 0, DateTimeKind.Utc));

        // Hidden + System desktop.ini (Windows metadata — must NOT be listed)
        var desktopIni = Path.Combine(_documentsDir, "desktop.ini");
        await File.WriteAllTextAsync(desktopIni, "[.ShellClassInfo]");
        File.SetAttributes(desktopIni, FileAttributes.Hidden | FileAttributes.System);

        // Separate folder contents for Pictures, Desktop, Videos, Downloads
        await File.WriteAllBytesAsync(Path.Combine(_picturesDir, "sunset.jpg"), new byte[8192]);
        await File.WriteAllBytesAsync(Path.Combine(_desktopDir, "quick_note.txt"), new byte[512]);
        await File.WriteAllBytesAsync(Path.Combine(_videosDir, "demo.mp4"), new byte[65536]);
        await File.WriteAllBytesAsync(Path.Combine(_downloadsDir, "setup.exe"), new byte[4096]);
    }

    private MainViewModel CreateTestViewModel(List<string> externallyOpenedFiles)
    {
        var vm = new MainViewModel(path => externallyOpenedFiles.Add(path));
        var ctx = BuildTestDriveContext();
        var tab = new DriveTabOptionViewModel(ctx, isSelected: false);
        vm.Backup.DriveContexts.Insert(0, tab);
        vm.Backup.SelectedDriveContext = tab;
        return vm;
    }

    [Fact]
    public void SidebarAndSettings_ReplaceProfileAndUserDataWithSeparateUserFolders()
    {
        using var vm = new MainViewModel(_ => { });

        var keys = vm.CategorySections.Select(s => s.Key).ToList();
        Assert.Equal(
            [
                CategoryMapper.Gaming,
                CategoryMapper.Software,
                CategoryMapper.Downloads,
                CategoryMapper.Documents,
                CategoryMapper.Desktop,
                CategoryMapper.Pictures,
                CategoryMapper.Videos
            ],
            keys);

        Assert.DoesNotContain(keys, k => k.Equals("Profile", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(keys, k => k.Equals("User Data", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(CategoryMapper.Pictures, BackupManagerViewModel.CategoryFilterOptions);
        Assert.Contains(CategoryMapper.Desktop, BackupManagerViewModel.CategoryFilterOptions);
        Assert.Contains(CategoryMapper.Videos, BackupManagerViewModel.CategoryFilterOptions);
        Assert.Contains(CategoryMapper.Documents, BackupManagerViewModel.CategoryFilterOptions);
        Assert.DoesNotContain("Profile", BackupManagerViewModel.CategoryFilterOptions);
        Assert.DoesNotContain("User Data", BackupManagerViewModel.CategoryFilterOptions);

        var startupKeys = SettingsViewModel.StartupPageOptions.Select(o => o.SectionKey).ToList();
        Assert.Contains(CategoryMapper.Pictures, startupKeys);
        Assert.Contains(CategoryMapper.Desktop, startupKeys);
        Assert.Contains(CategoryMapper.Videos, startupKeys);
        Assert.Contains(CategoryMapper.Documents, startupKeys);
        Assert.DoesNotContain("Profile", startupKeys);
        Assert.DoesNotContain("User Data", startupKeys);
    }

    [Fact]
    public async Task FolderCategories_ShowExactDirectContentsAndSupportAllColumnSortsAscDesc()
    {
        await PopulateRichDocumentsFolderAsync();
        var openedExternally = new List<string>();
        using var vm = CreateTestViewModel(openedExternally);

        // Select Documents and scan it
        vm.SelectedSection = vm.CategorySections.Single(s => s.Key == CategoryMapper.Documents);
        await vm.Backup.ScanSingleCategoryAsync(CategoryMapper.Documents);

        var docsCat = vm.ActiveBackupCategory;
        Assert.NotNull(docsCat);

        // 1. Verify exact direct listing of Documents (every 1KB file, docx, zip, folder, empty folder; no Loose Files, no desktop.ini)
        Assert.Equal(6, docsCat!.VisibleItems.Count);
        var namesSet = docsCat.VisibleItems.Select(i => i.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("alpha_notes.txt", namesSet);
        Assert.Contains("resume.docx", namesSet);
        Assert.Contains("zeta_archive.zip", namesSet);
        Assert.Contains("My Games", namesSet);
        Assert.Contains("Projects", namesSet);
        Assert.Contains("EmptyFolder", namesSet);
        Assert.DoesNotContain(namesSet, n => n.Contains("Loose Files", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("desktop.ini", namesSet);

        // Verify metadata columns (Name, Size, Date, Files)
        var tinyItem = docsCat.VisibleItems.Single(i => i.DisplayName == "alpha_notes.txt");
        Assert.Equal(1024, tinyItem.SizeBytes);
        Assert.Equal(1, tinyItem.FileCount);
        Assert.Equal("1", tinyItem.FileCountNumberText);
        Assert.NotEqual("—", tinyItem.ModifiedText);
        Assert.False(tinyItem.IsDirectory);

        var myGamesItem = docsCat.VisibleItems.Single(i => i.DisplayName == "My Games");
        Assert.Equal(28 * 1024, myGamesItem.SizeBytes);
        Assert.Equal(3, myGamesItem.FileCount);
        Assert.Equal("3", myGamesItem.FileCountNumberText);
        Assert.True(myGamesItem.IsDirectory);

        var emptyItem = docsCat.VisibleItems.Single(i => i.DisplayName == "EmptyFolder");
        Assert.Equal(0, emptyItem.SizeBytes);
        Assert.Equal(0, emptyItem.FileCount);
        Assert.Equal("0", emptyItem.FileCountNumberText);
        Assert.True(emptyItem.IsDirectory);

        // 2. Column sort: NAME ascending (A -> Z) then descending (Z -> A)
        docsCat.ToggleSort(BackupSortColumn.Name);
        Assert.False(docsCat.SortDescending);
        Assert.Equal(
            ["alpha_notes.txt", "EmptyFolder", "My Games", "Projects", "resume.docx", "zeta_archive.zip"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        docsCat.ToggleSort(BackupSortColumn.Name);
        Assert.True(docsCat.SortDescending);
        Assert.Equal(
            ["zeta_archive.zip", "resume.docx", "Projects", "My Games", "EmptyFolder", "alpha_notes.txt"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        // 3. Column sort: SIZE descending (largest -> smallest) then ascending (smallest -> largest)
        docsCat.ToggleSort(BackupSortColumn.Size);
        Assert.True(docsCat.SortDescending);
        Assert.Equal(
            ["zeta_archive.zip", "My Games", "resume.docx", "Projects", "alpha_notes.txt", "EmptyFolder"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        docsCat.ToggleSort(BackupSortColumn.Size);
        Assert.False(docsCat.SortDescending);
        Assert.Equal(
            ["EmptyFolder", "alpha_notes.txt", "Projects", "resume.docx", "My Games", "zeta_archive.zip"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        // 4. Column sort: DATE descending (newest -> oldest) then ascending (oldest -> newest)
        docsCat.ToggleSort(BackupSortColumn.Date);
        Assert.True(docsCat.SortDescending);
        Assert.Equal(
            ["My Games", "zeta_archive.zip", "Projects", "resume.docx", "alpha_notes.txt", "EmptyFolder"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        docsCat.ToggleSort(BackupSortColumn.Date);
        Assert.False(docsCat.SortDescending);
        Assert.Equal(
            ["EmptyFolder", "alpha_notes.txt", "resume.docx", "Projects", "zeta_archive.zip", "My Games"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());

        // 5. Column sort: FILES descending (5 -> 3 -> 1 -> 0) then ascending (0 -> 1 -> 3 -> 5)
        docsCat.ToggleSort(BackupSortColumn.Files);
        Assert.True(docsCat.SortDescending);
        Assert.Equal(
            [5, 3, 1, 1, 1, 0],
            docsCat.VisibleItems.Select(i => i.FileCount).ToList());
        Assert.Equal("Projects", docsCat.VisibleItems[0].DisplayName);
        Assert.Equal("My Games", docsCat.VisibleItems[1].DisplayName);
        Assert.Equal("EmptyFolder", docsCat.VisibleItems[^1].DisplayName);

        docsCat.ToggleSort(BackupSortColumn.Files);
        Assert.False(docsCat.SortDescending);
        Assert.Equal(
            [0, 1, 1, 1, 3, 5],
            docsCat.VisibleItems.Select(i => i.FileCount).ToList());
        Assert.Equal("EmptyFolder", docsCat.VisibleItems[0].DisplayName);
        Assert.Equal("Projects", docsCat.VisibleItems[^1].DisplayName);

        // 6. Select checkbox + sort by Selected column + search filter preserves sort
        tinyItem.IsChecked = true;
        myGamesItem.IsChecked = true;
        docsCat.ToggleSort(BackupSortColumn.Selected);
        Assert.True(docsCat.SortDescending);
        Assert.True(docsCat.VisibleItems[0].IsChecked);
        Assert.True(docsCat.VisibleItems[1].IsChecked);
        Assert.False(docsCat.VisibleItems[2].IsChecked);

        // Verify Backup selection metrics reflect checked items (1 + 3 = 4 files)
        var selectedModels = vm.Backup.GetSelectedItems(CategoryMapper.Documents);
        Assert.Equal(2, selectedModels.Count);
        Assert.Equal(4, selectedModels.Sum(m => m.FileCount));

        // Search filter + sort combined
        vm.Backup.SearchText = "a"; // matches alpha_notes.txt, My Games, zeta_archive.zip
        docsCat.SetSort(BackupSortColumn.Name, descending: false);
        Assert.Equal(
            ["alpha_notes.txt", "My Games", "zeta_archive.zip"],
            docsCat.VisibleItems.Select(i => i.DisplayName).ToList());
        vm.Backup.SearchText = string.Empty;

        // 7. Verify Pictures, Desktop, Videos, Downloads scan separately with only their own contents
        foreach (var (catKey, expectedName) in new[]
        {
            (CategoryMapper.Pictures, "sunset.jpg"),
            (CategoryMapper.Desktop, "quick_note.txt"),
            (CategoryMapper.Videos, "demo.mp4"),
            (CategoryMapper.Downloads, "setup.exe")
        })
        {
            vm.SelectedSection = vm.CategorySections.Single(s => s.Key == catKey);
            await vm.Backup.ScanSingleCategoryAsync(catKey);
            var catVm = vm.ActiveBackupCategory;
            Assert.NotNull(catVm);
            Assert.Equal(expectedName, Assert.Single(catVm!.VisibleItems).DisplayName);
        }
    }

    [Fact]
    public void SizeColumnSort_Handles1KbTo10GbNumerically()
    {
        var items = new List<DiscoveredItem>
        {
            MakeSyntheticItem("tiny.txt", 1024L, isDir: false, fileCount: 1),
            MakeSyntheticItem("huge_backup.zip", 10L * 1024 * 1024 * 1024, isDir: false, fileCount: 1),
            MakeSyntheticItem("medium.docx", 250L * 1024, isDir: false, fileCount: 1)
        };

        var cat = new BackupCategoryNodeViewModel(
            new DiscoveredCategory(CategoryMapper.Documents, "Docs", items),
            () => { });

        // Default descending: 10 GB -> 250 KB -> 1 KB
        Assert.Equal(["huge_backup.zip", "medium.docx", "tiny.txt"], cat.VisibleItems.Select(i => i.DisplayName).ToList());
        Assert.Equal("10.0 GB", cat.VisibleItems[0].FormattedSize);

        // Toggle ascending: 1 KB -> 250 KB -> 10 GB
        cat.ToggleSort(BackupSortColumn.Size);
        Assert.Equal(["tiny.txt", "medium.docx", "huge_backup.zip"], cat.VisibleItems.Select(i => i.DisplayName).ToList());
    }

    [Fact]
    public async Task ClickHighlightsInExplorer_DoubleClickOpensFileExternallyOrFolderInExplorer()
    {
        await PopulateRichDocumentsFolderAsync();
        var openedExternally = new List<string>();
        using var vm = CreateTestViewModel(openedExternally);

        vm.SelectedSection = vm.CategorySections.Single(s => s.Key == CategoryMapper.Documents);
        await vm.Backup.ScanSingleCategoryAsync(CategoryMapper.Documents);

        var docsCat = vm.ActiveBackupCategory!;
        var notesRow = docsCat.VisibleItems.Single(i => i.DisplayName == "alpha_notes.txt");
        var wordRow = docsCat.VisibleItems.Single(i => i.DisplayName == "resume.docx");
        var myGamesRow = docsCat.VisibleItems.Single(i => i.DisplayName == "My Games");

        // Start Explorer in a DIFFERENT folder (Pictures) to verify cross-directory single-click highlight
        await vm.FileExplorer.NavigateToAsync(_picturesDir, recordHistory: false);
        Assert.Equal(Path.GetFullPath(_picturesDir), vm.FileExplorer.CurrentDirectory);

        // 1. Single-click a FILE row (alpha_notes.txt) -> Explorer navigates to Documents and highlights alpha_notes.txt
        await vm.HighlightBackupItemAsync(notesRow);
        Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);
        Assert.NotNull(vm.FileExplorer.SelectedEntry);
        Assert.Equal(Path.Combine(_documentsDir, "alpha_notes.txt"), vm.FileExplorer.SelectedEntry!.FullPath, ignoreCase: true);
        Assert.True(vm.FileExplorer.SelectedEntry.IsSelected);
        Assert.Empty(openedExternally);

        // 2. Single-click another FILE row (resume.docx) while ALREADY in Documents -> highlights resume.docx immediately
        await vm.HighlightBackupItemAsync(wordRow);
        Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);
        Assert.Equal(Path.Combine(_documentsDir, "resume.docx"), vm.FileExplorer.SelectedEntry!.FullPath, ignoreCase: true);
        Assert.True(vm.FileExplorer.SelectedEntry.IsSelected);

        // 3. Single-click a FOLDER row (My Games) -> stays in Documents and highlights My Games on the right (does NOT enter it!)
        await vm.HighlightBackupItemAsync(myGamesRow);
        Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);
        Assert.Equal(Path.Combine(_documentsDir, "My Games"), vm.FileExplorer.SelectedEntry!.FullPath, ignoreCase: true);
        Assert.True(vm.FileExplorer.SelectedEntry.IsSelected);
        Assert.Empty(openedExternally);

        // 4. Double-click a FILE row (resume.docx) -> opens the Word document externally, does NOT change Explorer directory
        await vm.OpenBackupItemAsync(wordRow);
        Assert.Single(openedExternally);
        Assert.Equal(Path.Combine(_documentsDir, "resume.docx"), openedExternally[0], ignoreCase: true);
        Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);

        // 5. Double-click a FOLDER row (My Games) -> opens My Games inside the right-hand File Explorer (no external shell launch!)
        await vm.OpenBackupItemAsync(myGamesRow);
        Assert.Single(openedExternally); // still only resume.docx
        Assert.Equal(Path.Combine(_documentsDir, "My Games"), vm.FileExplorer.CurrentDirectory, ignoreCase: true);
        Assert.Contains(vm.FileExplorer.Entries, e => e.Name.Equals("settings.ini", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(vm.FileExplorer.Entries, e => e.Name.Equals("Skyrim/", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("Skyrim", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WpfMainWindowDataGrid_EndToEndColumnSortingClickAndDoubleClick()
    {
        await PopulateRichDocumentsFolderAsync();

        WpfStaHost.Invoke(() =>
        {
            var openedExternally = new List<string>();
            using var vm = CreateTestViewModel(openedExternally);
            var window = new MainWindow(vm);

            try
            {
                // Switch to Documents and scan (pump dispatcher so RunOnUiThread never blocks on STA)
                vm.SelectedSection = vm.CategorySections.Single(s => s.Key == CategoryMapper.Documents);
                var scanTask = vm.Backup.ScanSingleCategoryAsync(CategoryMapper.Documents);
                WaitUntil(() => scanTask.IsCompleted, timeoutMs: 10_000);
                scanTask.GetAwaiter().GetResult();
                PumpDispatcher();

                var grid = window.CategoryItemsDataGrid;
                Assert.Equal(5, grid.Columns.Count);
                Assert.Equal(["Selected", "Name", "Size", "Date", "Files"], grid.Columns.Select(c => c.SortMemberPath).ToList());
                Assert.Equal(6, grid.Items.Count);

                // Click every column header twice (Asc/Desc) through MainWindow's sorting handler & check visual SortDirection arrows
                window.SortCategoryGridByMember("Name");
                Assert.Equal(ListSortDirection.Ascending, grid.Columns[1].SortDirection);
                Assert.Null(grid.Columns[2].SortDirection);
                Assert.Equal("alpha_notes.txt", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Name");
                Assert.Equal(ListSortDirection.Descending, grid.Columns[1].SortDirection);
                Assert.Equal("zeta_archive.zip", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Size");
                Assert.Equal(ListSortDirection.Descending, grid.Columns[2].SortDirection);
                Assert.Equal("zeta_archive.zip", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Size");
                Assert.Equal(ListSortDirection.Ascending, grid.Columns[2].SortDirection);
                Assert.Equal("EmptyFolder", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Date");
                Assert.Equal(ListSortDirection.Descending, grid.Columns[3].SortDirection);
                Assert.Equal("My Games", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Date");
                Assert.Equal(ListSortDirection.Ascending, grid.Columns[3].SortDirection);
                Assert.Equal("EmptyFolder", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Files");
                Assert.Equal(ListSortDirection.Descending, grid.Columns[4].SortDirection);
                Assert.Equal("Projects", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                window.SortCategoryGridByMember("Files");
                Assert.Equal(ListSortDirection.Ascending, grid.Columns[4].SortDirection);
                Assert.Equal("EmptyFolder", ((BackupItemNodeViewModel)grid.Items[0]).DisplayName);

                // Single-click row via MainWindow handler -> highlights in right Explorer
                var wordRow = vm.ActiveBackupCategory!.VisibleItems.Single(i => i.DisplayName == "resume.docx");
                var myGamesRow = vm.ActiveBackupCategory.VisibleItems.Single(i => i.DisplayName == "My Games");

                Assert.False(window.HandleCategoryRowClick(wordRow, clickCount: 1));
                WaitUntil(() => vm.FileExplorer.SelectedEntry?.FullPath.Equals(Path.Combine(_documentsDir, "resume.docx"), StringComparison.OrdinalIgnoreCase) == true);
                Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);

                // Double-click Word doc via MainWindow handler -> opens externally
                Assert.True(window.HandleCategoryRowClick(wordRow, clickCount: 2));
                Assert.Contains(openedExternally, p => p.Equals(Path.Combine(_documentsDir, "resume.docx"), StringComparison.OrdinalIgnoreCase));

                // Single-click folder via MainWindow handler -> highlights folder in right Explorer
                Assert.False(window.HandleCategoryRowClick(myGamesRow, clickCount: 1));
                WaitUntil(() => vm.FileExplorer.SelectedEntry?.FullPath.Equals(Path.Combine(_documentsDir, "My Games"), StringComparison.OrdinalIgnoreCase) == true);
                Assert.Equal(Path.GetFullPath(_documentsDir), vm.FileExplorer.CurrentDirectory);

                // Double-click folder via MainWindow handler -> opens folder inside right Explorer
                Assert.True(window.HandleCategoryRowClick(myGamesRow, clickCount: 2));
                WaitUntil(() => vm.FileExplorer.CurrentDirectory.Equals(Path.Combine(_documentsDir, "My Games"), StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(openedExternally, p => p.Equals(Path.Combine(_documentsDir, "My Games"), StringComparison.OrdinalIgnoreCase));

                // Select checkbox toggle works cleanly
                wordRow.IsChecked = true;
                Assert.Single(vm.Backup.GetSelectedItems(CategoryMapper.Documents));
            }
            finally
            {
                window.DetachForTest();
                PumpDispatcher();
            }
        });
    }

    private static class WpfStaHost
    {
        private static readonly object Sync = new();
        private static Dispatcher? _dispatcher;

        public static void Invoke(Action action)
        {
            EnsureStarted();
            Exception? captured = null;
            _dispatcher!.Invoke(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });

            if (captured is not null)
            {
                throw new Exception("WPF STA UI test failed", captured);
            }
        }

        private static void EnsureStarted()
        {
            if (_dispatcher is not null)
            {
                return;
            }

            lock (Sync)
            {
                if (_dispatcher is not null)
                {
                    return;
                }

                using var ready = new ManualResetEventSlim(false);
                Exception? initError = null;
                var staThread = new Thread(() =>
                {
                    try
                    {
                        _dispatcher = Dispatcher.CurrentDispatcher;
                        if (Application.Current is null)
                        {
                            WinStateMigrator.App.App.SuppressAutoStartupForTests = true;
                            var app = new WinStateMigrator.App.App
                            {
                                ShutdownMode = ShutdownMode.OnExplicitShutdown
                            };
                            app.InitializeComponent();
                        }
                    }
                    catch (Exception ex)
                    {
                        initError = ex;
                    }
                    finally
                    {
                        ready.Set();
                    }

                    if (initError is null)
                    {
                        Dispatcher.Run();
                    }
                })
                {
                    IsBackground = true,
                    Name = "WpfTestStaDispatcher"
                };

                staThread.SetApartmentState(ApartmentState.STA);
                staThread.Start();
                ready.Wait();
                if (initError is not null)
                {
                    throw new Exception("Failed to initialize WPF STA host", initError);
                }
            }
        }
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 4000, Func<string>? describeState = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            PumpDispatcher();
            Thread.Sleep(25);
        }

        var detail = describeState is not null ? $" State: {describeState()}" : string.Empty;
        Assert.True(predicate(), $"Timed out waiting for Explorer UI state to update.{detail}");
    }

    private static DiscoveredItem MakeSyntheticItem(string name, long sizeBytes, bool isDir, int fileCount)
    {
        var now = DateTimeOffset.UtcNow;
        var files = Enumerable.Range(0, fileCount)
            .Select(idx => new DiscoveredFileEntry(
                SourceAbsolutePath: $@"C:\Docs\{name}" + (isDir ? $@"\f{idx}.bin" : ""),
                TokenizedDestination: $@"%DOCUMENTS%\{name}" + (isDir ? $@"\f{idx}.bin" : ""),
                RelativeArchivePath: $"payload/{name}_{idx}",
                Category: CategoryMapper.Documents,
                SignatureId: null,
                SizeBytes: idx == 0 ? sizeBytes : 0,
                LastWriteUtc: now,
                RepathEligible: false))
            .ToList();

        return new DiscoveredItem(
            Id: $"syn:{name}",
            DisplayName: name,
            Category: CategoryMapper.Documents,
            SourceKind: DiscoverySourceKind.ProfileFolder,
            SignatureId: null,
            TokenizedDisplayPath: $@"%DOCUMENTS%\{name}",
            DefaultSelected: false,
            Files: files,
            RegistryTargets: [],
            IsDirectory: isDir,
            SourcePath: $@"C:\Docs\{name}",
            LastModifiedUtc: now);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                foreach (var f in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure
        }
    }
}
