using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class AppSettingsAndUpdateTests
{
    [Fact]
    public void AppSettingsService_RoundTripsAllCustomPreferences()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WsmSettingsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "settings.json");

        try
        {
            var custom = new AppSettings
            {
                LaunchWithWindows = true,
                StartMinimizedOnBoot = true,
                CloseButtonMinimizesToTray = true,
                AlwaysPromoteNewTrayIcons = true,
                DefaultStartupSectionKey = "ProWindowsSetup",
                ShowTerminalOnStartup = false,
                MaxTerminalLines = 1500,
                AutoUpdateMode = GitHubAutoUpdateMode.PromptBeforeInstall,
                DefaultBackupFolder = @"D:\Backups\WinState",
                UseZstdByDefault = false,
                VerifyHashesByDefault = true,
                DefaultConflictMode = ConflictResolutionMode.OverwriteExisting,
                AutoScanDriversAndRgbOnTabOpen = false,
                CreateRestorePointBeforeDrivers = false,
                ApplyStartupRgbProfile = true,
                StartupRgbProfileName = "Neon Cyber",
                AutoStartAioLcdOnLaunch = true,
                DefaultAioLcdMediaPath = @"C:\Media\pump.gif",
                AioLcdRefreshIntervalMs = 250,
                UseFahrenheitTemps = true
            };

            AppSettingsService.Save(custom, path);
            var loaded = AppSettingsService.Load(path);

            Assert.True(loaded.LaunchWithWindows);
            Assert.True(loaded.StartMinimizedOnBoot);
            Assert.True(loaded.CloseButtonMinimizesToTray);
            Assert.True(loaded.AlwaysPromoteNewTrayIcons);
            Assert.Equal("ProWindowsSetup", loaded.DefaultStartupSectionKey);
            Assert.False(loaded.ShowTerminalOnStartup);
            Assert.Equal(1500, loaded.MaxTerminalLines);
            Assert.Equal(GitHubAutoUpdateMode.PromptBeforeInstall, loaded.AutoUpdateMode);
            Assert.Equal(@"D:\Backups\WinState", loaded.DefaultBackupFolder);
            Assert.False(loaded.UseZstdByDefault);
            Assert.Equal(ConflictResolutionMode.OverwriteExisting, loaded.DefaultConflictMode);
            Assert.True(loaded.ApplyStartupRgbProfile);
            Assert.Equal("Neon Cyber", loaded.StartupRgbProfileName);
            Assert.True(loaded.AutoStartAioLcdOnLaunch);
            Assert.Equal(250, loaded.AioLcdRefreshIntervalMs);
            Assert.True(loaded.UseFahrenheitTemps);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("v1.5.0", 1, 5, 0)]
    [InlineData("1.6.2", 1, 6, 2)]
    [InlineData("V2.1.0-rc1", 2, 1, 0)]
    public void TryParseTagVersion_ParsesValidReleaseTags(string tag, int major, int minor, int build)
    {
        var ver = GitHubAutoUpdateService.TryParseTagVersion(tag);
        Assert.NotNull(ver);
        Assert.Equal(new Version(major, minor, build), ver);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    public void TryParseTagVersion_ReturnsNullOnInvalidTags(string tag)
    {
        Assert.Null(GitHubAutoUpdateService.TryParseTagVersion(tag));
    }
}
