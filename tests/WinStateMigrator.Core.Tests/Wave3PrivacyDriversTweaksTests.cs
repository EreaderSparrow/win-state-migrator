using Microsoft.Win32;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave3PrivacyDriversTweaksTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave3PrivacyDriversTweaksTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_wave3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task DesktopIconClassifier_NeverUploadsPersonalDocumentsAndRequiresOptIn()
    {
        var pdf = new DesktopIconClassification(9, "Files & Folders", "Files & Folders", @"C:\Users\Test\Desktop\TaxReturn2025.pdf", ".pdf", DateTimeOffset.UtcNow, IsConfidentMatch: false);
        var docx = new DesktopIconClassification(9, "Files & Folders", "Files & Folders", @"C:\Users\Test\Desktop\Resume.docx", ".docx", DateTimeOffset.UtcNow, IsConfidentMatch: false);
        var dir = new DesktopIconClassification(9, "Files & Folders", "Files & Folders", @"C:\Users\Test\Desktop\PersonalDocs", "<DIR>", DateTimeOffset.UtcNow, IsConfidentMatch: false);
        var unknownApp = new DesktopIconClassification(9, "Files & Folders", "Files & Folders", @"C:\Users\Test\Desktop\SomeTool.lnk", ".lnk", DateTimeOffset.UtcNow, IsConfidentMatch: false);

        Assert.False(DesktopIconClassifier.IsEligibleForOnlineLookup(pdf));
        Assert.False(DesktopIconClassifier.IsEligibleForOnlineLookup(docx));
        Assert.False(DesktopIconClassifier.IsEligibleForOnlineLookup(dir));
        Assert.True(DesktopIconClassifier.IsEligibleForOnlineLookup(unknownApp));

        // Without explicit opt-in, LookupAndLearnUnknownIconsAsync must do zero lookups
        var (lookedUp, learned) = await DesktopIconClassifier.LookupAndLearnUnknownIconsAsync(["SomeTool"], userOptedIn: false);
        Assert.Equal(0, lookedUp);
        Assert.Equal(0, learned);
    }

    [Fact]
    public void SystemRestorePointService_AccuratelyClassifiesSuccessCooldownDisabledAndFailure()
    {
        var ok = SystemRestorePointService.InterpretCheckpointOutput(0, "", "", "Test");
        Assert.True(ok.Succeeded);
        Assert.False(ok.SkippedDueToCooldown);
        Assert.False(ok.SystemProtectionDisabled);

        var cooldown = SystemRestorePointService.InterpretCheckpointOutput(0, "WAOM_WARN:A new system restore point cannot be created because one has already been created within the past 1440 minutes.", "", "Test");
        Assert.False(cooldown.Succeeded);
        Assert.True(cooldown.SkippedDueToCooldown);

        var disabled = SystemRestorePointService.InterpretCheckpointOutput(1, "", "Checkpoint-Computer : System Protection is disabled (0x80042306)", "Test");
        Assert.False(disabled.Succeeded);
        Assert.True(disabled.SystemProtectionDisabled);

        var err = SystemRestorePointService.InterpretCheckpointOutput(1, "", "Access denied", "Test");
        Assert.False(err.Succeeded);
        Assert.Contains("Access denied", err.Message);
    }

    [Fact]
    public void DriverUpdateService_DetectsPotentialDowngradesAndParsesInfHeaders()
    {
        // Older version -> downgrade!
        Assert.True(DriverUpdateService.IsPotentialDowngrade("32.0.15.6636", new DateTime(2025, 11, 1), "31.0.15.1000", new DateTime(2025, 12, 1)));
        // Same version, older date -> downgrade!
        Assert.True(DriverUpdateService.IsPotentialDowngrade("10.0.1.0", new DateTime(2025, 10, 1), "10.0.1.0", new DateTime(2024, 5, 1)));
        // Newer version -> NOT a downgrade
        Assert.False(DriverUpdateService.IsPotentialDowngrade("31.0.15.1000", new DateTime(2024, 5, 1), "32.0.15.6636", new DateTime(2025, 11, 1)));

        // INF preview parser
        var infDir = Path.Combine(_tempRoot, "drv_inf");
        Directory.CreateDirectory(infDir);
        File.WriteAllText(Path.Combine(infDir, "sample.inf"),
            "[Version]\r\nSignature=\"$WINDOWS NT$\"\r\nClass=Display\r\nProvider=NVIDIA\r\nDriverVer=11/12/2025,32.0.15.6636\r\n");

        var previews = DriverUpdateService.InspectInfPackagesInFolder(infDir);
        Assert.Single(previews);
        Assert.Equal("sample.inf", previews[0].FileName);
        Assert.Equal("Display", previews[0].DriverClass);
        Assert.Equal("NVIDIA", previews[0].Provider);
        Assert.Contains("32.0.15.6636", previews[0].DriverVersionDate);
    }

    [Fact]
    public async Task SystemSpeed_TempCleanerPreservesFilesNewerThan24Hours()
    {
        var tempDir = Path.Combine(_tempRoot, "fake_temp");
        Directory.CreateDirectory(tempDir);

        var recentFile = Path.Combine(tempDir, "in_flight_installer.tmp");
        var oldFile = Path.Combine(tempDir, "old_stale.tmp");
        await File.WriteAllTextAsync(recentFile, "RECENT");
        await File.WriteAllTextAsync(oldFile, "OLD_STALE_DATA");

        File.SetLastWriteTimeUtc(recentFile, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddHours(-48));

        var (measuredCount, _) = SystemSpeedService.MeasurePaths([tempDir], minFileAge: TimeSpan.FromHours(24));
        Assert.Equal(1, measuredCount);

        var deleted = 0;
        var skipped = 0;
        long freed = 0;
        SystemSpeedService.CleanDirectoryContentsSafe(tempDir, ref deleted, ref skipped, ref freed, minFileAge: TimeSpan.FromHours(24));

        Assert.Equal(1, deleted);
        Assert.Equal(1, skipped);
        Assert.True(File.Exists(recentFile));
        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public void SystemSpeed_WinVerifyTrustValidatesSignedAndFlagsUnsignedBinaries()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fakeUnsigned = Path.Combine(_tempRoot, "unsigned_spoof.exe");
        File.WriteAllBytes(fakeUnsigned, [0x4D, 0x5A, 0x90, 0x00]); // Not validly signed
        Assert.False(SystemSpeedService.VerifyAuthenticodeSignature(fakeUnsigned, out _));

        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        if (File.Exists(notepad))
        {
            var signed = SystemSpeedService.VerifyAuthenticodeSignature(notepad, out var signer);
            Assert.True(signed);
            Assert.False(string.IsNullOrWhiteSpace(signer));
        }
    }

    [Fact]
    public void TweakUndoSnapshotService_RestoresExactPreTweakStateAndDeletesNewlyAddedValues()
    {
        if (!OperatingSystem.IsWindows()) return;

        var testSubKey = $@"Software\WinStateMigrator_UnitTest_{Guid.NewGuid():N}";
        var undoDir = Path.Combine(_tempRoot, "undo");
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true)!)
            {
                key.SetValue("PreExisting", 0, RegistryValueKind.DWord);
            }

            var specs = new[]
            {
                new RegistryValueSpec("HKCU", testSubKey, "PreExisting"),
                new RegistryValueSpec("HKCU", testSubKey, "AddedByTweak")
            };

            var savedPath = TweakUndoSnapshotService.CaptureAndSave("UnitTestModule", specs, undoDir);
            Assert.NotNull(savedPath);
            Assert.True(File.Exists(savedPath));

            // Simulate tweak modifying PreExisting (0 -> 1) and adding AddedByTweak
            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true)!)
            {
                key.SetValue("PreExisting", 1, RegistryValueKind.DWord);
                key.SetValue("AddedByTweak", "Tweaked", RegistryValueKind.String);
            }

            var loaded = TweakUndoSnapshotService.TryLoadLatest("UnitTestModule", undoDir);
            Assert.NotNull(loaded);
            var (restored, failed) = TweakUndoSnapshotService.RestoreSnapshot(loaded!);
            Assert.Equal(2, restored);
            Assert.Equal(0, failed);

            using (var key = Registry.CurrentUser.OpenSubKey(testSubKey, writable: false)!)
            {
                Assert.Equal(0, key.GetValue("PreExisting"));
                Assert.Null(key.GetValue("AddedByTweak"));
            }
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
        }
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
