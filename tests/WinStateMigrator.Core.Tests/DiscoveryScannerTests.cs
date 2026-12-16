using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class DiscoveryScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public DiscoveryScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_scan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ScanSystemAsync_DeduplicatesCuratedSignaturesFromAppDataAndPrunesCaches()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "DevUser");
        var roaming = Path.Combine(userProfile, "AppData", "Roaming");
        var local = Path.Combine(userProfile, "AppData", "Local");
        var localLow = Path.Combine(userProfile, "AppData", "LocalLow");
        var docs = Path.Combine(userProfile, "Documents");
        var savedGames = Path.Combine(userProfile, "Saved Games");

        // 1. Curated signature target: OBS Studio (must NOT be duplicated in AppData Configs)
        var obsBasic = Path.Combine(roaming, "obs-studio", "basic", "profiles", "Streaming");
        var obsCache = Path.Combine(roaming, "obs-studio", "plugin_config", "obs-browser", "Cache");
        Directory.CreateDirectory(obsBasic);
        Directory.CreateDirectory(obsCache);
        await File.WriteAllTextAsync(Path.Combine(roaming, "obs-studio", "global.ini"), "[General]\nName=Main");
        await File.WriteAllTextAsync(Path.Combine(obsBasic, "basic.ini"), "[Video]\nFPSCommon=60");
        await File.WriteAllTextAsync(Path.Combine(obsCache, "ephemeral.bin"), "CACHE_JUNK");

        // 2. Unclaimed AppData app with both real config and GPUCache
        var customVendor = Path.Combine(roaming, "MyCustomApp");
        var customVendorCache = Path.Combine(customVendor, "GPUCache");
        Directory.CreateDirectory(customVendorCache);
        await File.WriteAllTextAsync(Path.Combine(customVendor, "preferences.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(customVendorCache, "data_0"), "GPU_CACHE_JUNK");

        // 3. Pinned custom folder
        var pinnedDir = Path.Combine(_tempRoot, "PinnedMods");
        Directory.CreateDirectory(pinnedDir);
        await File.WriteAllTextAsync(Path.Combine(pinnedDir, "modlist.txt"), "+AwesomeMod");

        var tokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = roaming,
            ["%LOCALAPPDATA%"] = local,
            ["%LOCALLOW%"] = localLow,
            ["%DOCUMENTS%"] = docs,
            ["%SAVEDGAMES%"] = savedGames,
            ["%DESKTOP%"] = Path.Combine(userProfile, "Desktop"),
            ["%DOWNLOADS%"] = Path.Combine(userProfile, "Downloads"),
            ["%PICTURES%"] = Path.Combine(userProfile, "Pictures"),
            ["%VIDEOS%"] = Path.Combine(userProfile, "Videos"),
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var scanner = new DiscoveryScanner(new PathTokenizer(tokens));
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: true,
            IncludeAppDataHarvester: true,
            IncludeRootDriveFolders: false,
            CustomPaths: [pinnedDir],
            SelectedGameDrives: []));

        var allItems = result.Categories.SelectMany(c => c.Items).ToList();

        // OBS matched once under Creative & Streaming, without Cache
        var obsItem = Assert.Single(allItems, i => i.SignatureId == "obs-studio");
        Assert.Equal(2, obsItem.Files.Count);
        Assert.DoesNotContain(obsItem.Files, f => f.SourceAbsolutePath.Contains("Cache", StringComparison.OrdinalIgnoreCase));

        // AppData harvester found MyCustomApp (excluding GPUCache) and did NOT duplicate obs-studio
        Assert.DoesNotContain(allItems, i => i.SourceKind == DiscoverySourceKind.AppDataHarvester &&
                                             i.DisplayName.Contains("obs-studio", StringComparison.OrdinalIgnoreCase));
        var myCustomItem = Assert.Single(allItems, i => i.DisplayName.StartsWith("MyCustomApp", StringComparison.OrdinalIgnoreCase));
        Assert.Single(myCustomItem.Files);
        Assert.EndsWith("preferences.json", myCustomItem.Files[0].SourceAbsolutePath);

        // Custom pinned folder included
        var customPinnedItem = Assert.Single(allItems, i => i.SourceKind == DiscoverySourceKind.CustomFolder);
        Assert.Single(customPinnedItem.Files);
    }

    [Fact]
    public async Task ScanSystemAsync_SeparatesUserFolderCategoriesAndListsAllDirectFilesAndFolders()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "FolderUser");
        var docs = Path.Combine(userProfile, "Documents");
        var desktop = Path.Combine(userProfile, "Desktop");
        var pictures = Path.Combine(userProfile, "Pictures");
        var videos = Path.Combine(userProfile, "Videos");
        var downloads = Path.Combine(userProfile, "Downloads");

        Directory.CreateDirectory(docs);
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(pictures);
        Directory.CreateDirectory(videos);
        Directory.CreateDirectory(downloads);

        // Populate Documents with tiny 1KB file, docx, larger zip, subfolder with files, empty folder, and OS desktop.ini
        var tinyTxt = Path.Combine(docs, "notes.txt");
        await File.WriteAllBytesAsync(tinyTxt, new byte[1024]);
        var wordDoc = Path.Combine(docs, "proposal.docx");
        await File.WriteAllBytesAsync(wordDoc, new byte[16 * 1024]);
        var bigZip = Path.Combine(docs, "archive.zip");
        await File.WriteAllBytesAsync(bigZip, new byte[256 * 1024]);

        var myGames = Path.Combine(docs, "My Games", "Skyrim");
        Directory.CreateDirectory(myGames);
        await File.WriteAllTextAsync(Path.Combine(myGames, "save1.ess"), "SAVE1");
        await File.WriteAllTextAsync(Path.Combine(myGames, "save2.ess"), "SAVE2");
        await File.WriteAllTextAsync(Path.Combine(docs, "My Games", "readme.txt"), "INFO");

        var emptyDir = Path.Combine(docs, "EmptyFolder");
        Directory.CreateDirectory(emptyDir);

        var desktopIni = Path.Combine(docs, "desktop.ini");
        await File.WriteAllTextAsync(desktopIni, "[.ShellClassInfo]");
        File.SetAttributes(desktopIni, FileAttributes.Hidden | FileAttributes.System);

        // Populate Pictures, Desktop, Videos, Downloads separately
        await File.WriteAllBytesAsync(Path.Combine(pictures, "vacation.png"), new byte[4096]);
        await File.WriteAllTextAsync(Path.Combine(desktop, "todo.txt"), "buy milk");
        await File.WriteAllBytesAsync(Path.Combine(videos, "clip.mp4"), new byte[8192]);
        await File.WriteAllBytesAsync(Path.Combine(downloads, "installer.exe"), new byte[2048]);

        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = Path.Combine(userProfile, "AppData", "Roaming"),
            ["%LOCALAPPDATA%"] = Path.Combine(userProfile, "AppData", "Local"),
            ["%LOCALLOW%"] = Path.Combine(userProfile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = docs,
            ["%SAVEDGAMES%"] = Path.Combine(userProfile, "Saved Games"),
            ["%DESKTOP%"] = desktop,
            ["%DOWNLOADS%"] = downloads,
            ["%PICTURES%"] = pictures,
            ["%VIDEOS%"] = videos,
            ["%PUBLIC%"] = Path.Combine(_tempRoot, "Users", "Public"),
            ["%PUBLICDOCUMENTS%"] = Path.Combine(_tempRoot, "Users", "Public", "Documents"),
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var scanner = new DiscoveryScanner(new PathTokenizer(tokens));
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: true,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false,
            IncludeUniversalGameSaveScan: false,
            SelectedGameDrives: []));

        // No Profile or User Data categories exist
        Assert.DoesNotContain(result.Categories, c => c.Name.Equals("Profile", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Categories, c => c.Name.Equals("User Data", StringComparison.OrdinalIgnoreCase));

        // All 5 user folder categories exist separately
        var docsCat = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Documents);
        var desktopCat = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Desktop);
        var picturesCat = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Pictures);
        var videosCat = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Videos);
        var downloadsCat = Assert.Single(result.Categories, c => c.Name == CategoryMapper.Downloads);

        // Documents lists every direct file & subfolder individually (no Loose Files bucket, no desktop.ini)
        Assert.DoesNotContain(docsCat.Items, i => i.DisplayName.Contains("Loose Files", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(docsCat.Items, i => i.DisplayName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, docsCat.Items.Count);

        var notesItem = Assert.Single(docsCat.Items, i => i.DisplayName == "notes.txt");
        Assert.False(notesItem.IsDirectory);
        Assert.Equal(1024, notesItem.TotalBytes);
        Assert.Equal(1, notesItem.FileCount);
        Assert.Equal(tinyTxt, notesItem.SourcePath);

        var docxItem = Assert.Single(docsCat.Items, i => i.DisplayName == "proposal.docx");
        Assert.False(docxItem.IsDirectory);
        Assert.Equal(16 * 1024, docxItem.TotalBytes);
        Assert.Equal(1, docxItem.FileCount);

        var zipItem = Assert.Single(docsCat.Items, i => i.DisplayName == "archive.zip");
        Assert.False(zipItem.IsDirectory);
        Assert.Equal(256 * 1024, zipItem.TotalBytes);
        Assert.Equal(1, zipItem.FileCount);

        var myGamesItem = Assert.Single(docsCat.Items, i => i.DisplayName == "My Games");
        Assert.True(myGamesItem.IsDirectory);
        Assert.Equal(3, myGamesItem.FileCount);
        Assert.Equal(Path.Combine(docs, "My Games"), myGamesItem.SourcePath);

        var emptyItem = Assert.Single(docsCat.Items, i => i.DisplayName == "EmptyFolder");
        Assert.True(emptyItem.IsDirectory);
        Assert.Equal(0, emptyItem.FileCount);
        Assert.Equal(0, emptyItem.TotalBytes);

        // Separate folder categories only contain their own direct entries
        Assert.Equal("todo.txt", Assert.Single(desktopCat.Items).DisplayName);
        Assert.Equal("vacation.png", Assert.Single(picturesCat.Items).DisplayName);
        Assert.Equal("clip.mp4", Assert.Single(videosCat.Items).DisplayName);
        Assert.Equal("installer.exe", Assert.Single(downloadsCat.Items).DisplayName);
    }

    [Fact]
    public void CategoryMapper_ReplacesProfileAndUserDataAndNormalizesLegacyManifests()
    {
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
            CategoryMapper.OrderedCategories);

        Assert.Equal(CategoryMapper.Pictures, CategoryMapper.Normalize("Profile", @"%PICTURES%\photo.jpg"));
        Assert.Equal(CategoryMapper.Desktop, CategoryMapper.Normalize("Profile", @"%DESKTOP%\shortcut.lnk"));
        Assert.Equal(CategoryMapper.Videos, CategoryMapper.Normalize("Profile", @"%VIDEOS%\clip.mp4"));
        Assert.Equal(CategoryMapper.Documents, CategoryMapper.Normalize("Profile", @"%DOCUMENTS%\doc.docx"));
        Assert.Equal(CategoryMapper.Downloads, CategoryMapper.Normalize("Profile", @"%DOWNLOADS%\app.zip"));
        Assert.Equal(CategoryMapper.Gaming, CategoryMapper.Normalize("Profile", @"%SAVEDGAMES%\game.sav"));
        Assert.Equal(CategoryMapper.Documents, CategoryMapper.Normalize("User Data"));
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
