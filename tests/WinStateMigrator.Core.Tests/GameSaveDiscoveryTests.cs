using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class GameSaveDiscoveryTests : IDisposable
{
    private readonly string _tempRoot;

    public GameSaveDiscoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_games_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task UniversalGameSaveScanner_DetectsRepacksSteamEmuPublicDocsMyGamesAndPortableDriveSaves()
    {
        var userProfile = Path.Combine(_tempRoot, "Users", "Gamer");
        var roaming = Path.Combine(userProfile, "AppData", "Roaming");
        var local = Path.Combine(userProfile, "AppData", "Local");
        var localLow = Path.Combine(userProfile, "AppData", "LocalLow");
        var docs = Path.Combine(userProfile, "Documents");
        var savedGames = Path.Combine(userProfile, "Saved Games");
        var publicDir = Path.Combine(_tempRoot, "Users", "Public");
        var publicDocs = Path.Combine(publicDir, "Documents");
        var programData = Path.Combine(_tempRoot, "ProgramData");
        var fakeDriveD = Path.Combine(_tempRoot, "FakeDriveD");

        // 1. Repack / Steam Emu in Public\Documents\Steam\RUNE\<AppId>
        var runeSaveDir = Path.Combine(publicDocs, "Steam", "RUNE", "1091500", "remote");
        Directory.CreateDirectory(runeSaveDir);
        await File.WriteAllTextAsync(Path.Combine(runeSaveDir, "save01.sav"), "RUNE_SAVE_DATA");

        // 2. OnlineFix in Public\Documents\OnlineFix
        var onlineFixDir = Path.Combine(publicDocs, "OnlineFix", "Palworld", "Saves");
        Directory.CreateDirectory(onlineFixDir);
        await File.WriteAllTextAsync(Path.Combine(onlineFixDir, "world.sav"), "ONLINEFIX_SAVE");

        // 3. Goldberg SteamEmu in %APPDATA%\Goldberg SteamEmu Saves
        var goldbergDir = Path.Combine(roaming, "Goldberg SteamEmu Saves", "1245620", "remote");
        Directory.CreateDirectory(goldbergDir);
        await File.WriteAllTextAsync(Path.Combine(goldbergDir, "ER0000.sl2"), "GOLDBERG_SAVE");

        // 4. Documents\My Games\Skyrim
        var skyrimDir = Path.Combine(docs, "My Games", "Skyrim", "Saves");
        Directory.CreateDirectory(skyrimDir);
        await File.WriteAllTextAsync(Path.Combine(skyrimDir, "quicksave.ess"), "SKYRIM_SAVE");

        // 5. Portable repack game on secondary drive (FakeDriveD\Games\FitGirlGame) with .exe + huge-asset .pak (must skip!) + Saves folder (must include!)
        var portableGameDir = Path.Combine(fakeDriveD, "Games", "FitGirlGame");
        var portableSavesDir = Path.Combine(portableGameDir, "Saves");
        Directory.CreateDirectory(portableSavesDir);
        await File.WriteAllTextAsync(Path.Combine(portableGameDir, "game.exe"), "FAKE_EXE");
        await File.WriteAllTextAsync(Path.Combine(portableGameDir, "codex.ini"), "[Settings]\nUserName=Player");
        await File.WriteAllTextAsync(Path.Combine(portableGameDir, "assets.pak"), "HUGE_ASSET_PAK");
        await File.WriteAllTextAsync(Path.Combine(portableSavesDir, "slot1.sav"), "PORTABLE_SAVE");

        // 6. Portable emulator on secondary drive (FakeDriveD\Emulators\PCSX2)
        var portableEmuDir = Path.Combine(fakeDriveD, "Emulators", "PCSX2");
        var memcardsDir = Path.Combine(portableEmuDir, "memcards");
        Directory.CreateDirectory(memcardsDir);
        await File.WriteAllTextAsync(Path.Combine(portableEmuDir, "pcsx2-qt.exe"), "EMU_EXE");
        await File.WriteAllTextAsync(Path.Combine(memcardsDir, "Mcd001.ps2"), "PS2_MEMCARD");

        var tokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = userProfile,
            ["%APPDATA%"] = roaming,
            ["%LOCALAPPDATA%"] = local,
            ["%LOCALLOW%"] = localLow,
            ["%DOCUMENTS%"] = docs,
            ["%SAVEDGAMES%"] = savedGames,
            ["%PUBLICDOCUMENTS%"] = publicDocs,
            ["%PUBLIC%"] = publicDir,
            ["%PROGRAMDATA%"] = programData,
            ["%PROGRAMFILES%"] = Path.Combine(_tempRoot, "Program Files"),
            ["%PROGRAMFILESX86%"] = Path.Combine(_tempRoot, "Program Files (x86)"),
            ["%DESKTOP%"] = Path.Combine(userProfile, "Desktop"),
            ["%DOWNLOADS%"] = Path.Combine(userProfile, "Downloads"),
            ["%PICTURES%"] = Path.Combine(userProfile, "Pictures"),
            ["%VIDEOS%"] = Path.Combine(userProfile, "Videos"),
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(_tempRoot)!.TrimEnd('\\')
        };

        var tokenizer = new PathTokenizer(tokens);
        var scanner = new DiscoveryScanner(tokenizer);

        // Scan only Game Saves & Emulators across FakeDriveD
        var result = await scanner.ScanSystemAsync(new ScanOptions(
            ExcludeCaches: true,
            IncludeRegistry: false,
            IncludeStandardProfileFolders: false,
            IncludeAppDataHarvester: false,
            IncludeRootDriveFolders: false,
            SelectedGameDrives: [fakeDriveD],
            IncludeUniversalGameSaveScan: true));

        var gameSavesCat = Assert.Single(result.Categories, c => c.Name == "Game Saves");
        var emulatorsCat = Assert.Single(result.Categories, c => c.Name == "Emulators");

        var allGameFiles = gameSavesCat.Items.SelectMany(i => i.Files).ToList();
        Assert.Contains(allGameFiles, f => f.SourceAbsolutePath.EndsWith("save01.sav", StringComparison.OrdinalIgnoreCase) &&
                                           f.TokenizedDestination.StartsWith("%PUBLICDOCUMENTS%", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(allGameFiles, f => f.SourceAbsolutePath.EndsWith("world.sav", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(allGameFiles, f => f.SourceAbsolutePath.EndsWith("ER0000.sl2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(allGameFiles, f => f.SourceAbsolutePath.EndsWith("quicksave.ess", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(allGameFiles, f => f.SourceAbsolutePath.EndsWith("slot1.sav", StringComparison.OrdinalIgnoreCase));

        // Ensure .exe and .pak game binaries/assets were NOT captured as saves
        Assert.DoesNotContain(allGameFiles, f => f.SourceAbsolutePath.EndsWith("game.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(allGameFiles, f => f.SourceAbsolutePath.EndsWith("assets.pak", StringComparison.OrdinalIgnoreCase));

        // Ensure portable emulator was placed in Emulators category with memcard but NOT pcsx2-qt.exe
        var allEmuFiles = emulatorsCat.Items.SelectMany(i => i.Files).ToList();
        Assert.Contains(allEmuFiles, f => f.SourceAbsolutePath.EndsWith("Mcd001.ps2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(allEmuFiles, f => f.SourceAbsolutePath.EndsWith("pcsx2-qt.exe", StringComparison.OrdinalIgnoreCase));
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
