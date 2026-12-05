using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class LudusaviAndFileInspectorTests : IDisposable
{
    private readonly string _tempRoot;

    public LudusaviAndFileInspectorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_ludu_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task LudusaviManifest_ResolvesSteamAppIdForRepackAndDetectsPcGamingWikiSaves()
    {
        const string sampleYaml = """
            Cyberpunk 2077:
              files:
                <winAppData>/CDPRTest/Cyberpunk:
                  tags:
                    - save
                  when:
                    - os: windows
                /home/linux-only/path:
                  when:
                    - os: linux
              steam:
                id: 1091500
            Hades II:
              files:
                <winDocuments>/SavedGamesTest/Hades II:
                  tags:
                    - save
              steam:
                id: 1145350
            """;

        var db = LudusaviManifestParser.ParseText(sampleYaml);
        Assert.Equal(2, db.Games.Count);
        Assert.Equal("Cyberpunk 2077", db.SteamAppNames[1091500]);
        Assert.Equal("Hades II", db.SteamAppNames[1145350]);

        // Verify Linux-only rule was filtered out
        var cpGame = Assert.Single(db.Games, g => g.Name == "Cyberpunk 2077");
        Assert.Single(cpGame.WindowsFiles);

        // Set up fake directories:
        // 1) PCGamingWiki manifest match in %DOCUMENTS%\SavedGamesTest\Hades II
        var userProfile = Path.Combine(_tempRoot, "Users", "Nerd");
        var roaming = Path.Combine(userProfile, "AppData", "Roaming");
        var docs = Path.Combine(userProfile, "Documents");
        var publicDir = Path.Combine(_tempRoot, "Users", "Public");
        var publicDocs = Path.Combine(publicDir, "Documents");

        var hadesSaveDir = Path.Combine(docs, "SavedGamesTest", "Hades II");
        Directory.CreateDirectory(hadesSaveDir);
        await File.WriteAllTextAsync(Path.Combine(hadesSaveDir, "Profile1.sav"), "HADES_SAVE");

        // 2) Repack RUNE save using numeric Steam AppID 1091500 -> should resolve to "Cyberpunk 2077 (1091500) [Steam Emu]"!
        var runeDir = Path.Combine(publicDocs, "Steam", "RUNE", "1091500", "remote");
        Directory.CreateDirectory(runeDir);
        await File.WriteAllTextAsync(Path.Combine(runeDir, "sav.dat"), "RUNE_CP2077");

        var tokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = roaming,
            ["%LOCALAPPDATA%"] = Path.Combine(userProfile, "AppData", "Local"),
            ["%LOCALLOW%"] = Path.Combine(userProfile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = docs,
            ["%SAVEDGAMES%"] = Path.Combine(userProfile, "Saved Games"),
            ["%PUBLICDOCUMENTS%"] = publicDocs,
            ["%PUBLIC%"] = publicDir,
            ["%PROGRAMDATA%"] = Path.Combine(_tempRoot, "ProgramData"),
            ["%PROGRAMFILES%"] = Path.Combine(_tempRoot, "Program Files"),
            ["%PROGRAMFILESX86%"] = Path.Combine(_tempRoot, "Program Files (x86)"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var scanner = new DiscoveryScanner(new PathTokenizer(tokens));
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false,
            SelectedGameDrives: [],
            IncludeUniversalGameSaveScan: true,
            FilterCategory: GameSaveDiscoveryService.GameSavesCategory,
            LudusaviManifest: db));

        var gameSaves = Assert.Single(result.Categories, c => c.Name == GameSaveDiscoveryService.GameSavesCategory);
        Assert.Contains(gameSaves.Items, i => i.DisplayName.Contains("Hades II", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(gameSaves.Items, i => i.DisplayName.Contains("Cyberpunk 2077 (1091500)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FileInspectorService_ListsUnixModesPreviewsTextAndHexAndComputesSha256()
    {
        var dir = Path.Combine(_tempRoot, "inspect");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        var textFile = Path.Combine(dir, "config.ini");
        var binFile = Path.Combine(dir, "save.sav");

        await File.WriteAllTextAsync(textFile, "[Game]\nDifficulty=Hard\n");
        await File.WriteAllBytesAsync(binFile, [0x53, 0x41, 0x56, 0x00, 0xDE, 0xAD, 0xBE, 0xEF]);

        var entries = FileInspectorService.ListDirectory(dir, showHidden: true);
        Assert.Contains(entries, e => e.Name == ".." && e.IsParentLink);
        Assert.Contains(entries, e => e.Name == "sub/" && e.UnixMode.StartsWith("d"));
        Assert.Contains(entries, e => e.Name == "config.ini" && e.UnixMode.StartsWith("-"));

        var textPreview = await FileInspectorService.ReadFilePreviewAsync(textFile);
        Assert.False(textPreview.IsBinaryHex);
        Assert.Contains("Difficulty=Hard", textPreview.Content);

        var binPreview = await FileInspectorService.ReadFilePreviewAsync(binFile);
        Assert.True(binPreview.IsBinaryHex);
        Assert.Contains("5341 5600 dead beef", binPreview.Content);

        var hash = await FileInspectorService.ComputeSha256Async(textFile);
        Assert.Equal(64, hash.Length);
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
