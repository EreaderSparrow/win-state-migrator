using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class PathTokenizerTests
{
    [Fact]
    public void Tokenize_PrefersMostSpecificTokenOverUserProfileAndSystemDrive()
    {
        var sourceTokens = new Dictionary<string, string>
        {
            ["%SYSTEMDRIVE%"] = "C:",
            ["%USERPROFILE%"] = @"C:\Users\OldUser",
            ["%APPDATA%"] = @"C:\Users\OldUser\AppData\Roaming",
            ["%LOCALAPPDATA%"] = @"C:\Users\OldUser\AppData\Local"
        };

        var tokenizer = new PathTokenizer(sourceTokens);

        Assert.Equal(@"%APPDATA%\bakkesmod\cfg\config.cfg",
            tokenizer.Tokenize(@"C:\Users\OldUser\AppData\Roaming\bakkesmod\cfg\config.cfg"));
        Assert.Equal(@"%USERPROFILE%\.gitconfig",
            tokenizer.Tokenize(@"C:\Users\OldUser\.gitconfig"));
        Assert.Equal(@"%SYSTEMDRIVE%\Games\Starsector\saves\slot1.xml",
            tokenizer.Tokenize(@"C:\Games\Starsector\saves\slot1.xml"));
    }

    [Fact]
    public void Detokenize_RemapsAcrossDifferentUsernameAndDriveLetter()
    {
        var newMachineTokens = new Dictionary<string, string>
        {
            ["%SYSTEMDRIVE%"] = "D:",
            ["%USERPROFILE%"] = @"D:\Users\FreshGamer",
            ["%APPDATA%"] = @"D:\Users\FreshGamer\AppData\Roaming",
            ["%SAVEDGAMES%"] = @"E:\RedirectedSavedGames"
        };

        var tokenizer = new PathTokenizer(newMachineTokens);

        Assert.Equal(@"D:\Users\FreshGamer\AppData\Roaming\obs-studio\global.ini",
            tokenizer.Detokenize(@"%APPDATA%\obs-studio\global.ini"));
        Assert.Equal(@"E:\RedirectedSavedGames\CD Projekt Red\Cyberpunk 2077\save.dat",
            tokenizer.Detokenize(@"%SAVEDGAMES%\CD Projekt Red\Cyberpunk 2077\save.dat"));
        Assert.Equal(@"D:\Games\Tools\config.toml",
            tokenizer.Detokenize(@"%SYSTEMDRIVE%\Games\Tools\config.toml"));
    }

    [Fact]
    public void ToArchiveRelativePath_ProducesDeterministicPortablePaths()
    {
        Assert.Equal("payload/APPDATA/Code/User/settings.json.zst",
            PathTokenizer.ToArchiveRelativePath(@"%APPDATA%\Code\User\settings.json", zstdCompressed: true));
        Assert.Equal("payload/DRIVE_F/CustomMods/loadorder.txt",
            PathTokenizer.ToArchiveRelativePath(@"F:\CustomMods\loadorder.txt", zstdCompressed: false));
    }
}
