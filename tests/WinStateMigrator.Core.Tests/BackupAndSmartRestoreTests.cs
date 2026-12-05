using System.Text;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class BackupAndSmartRestoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _testRegSubKey;

    public BackupAndSmartRestoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _testRegSubKey = $@"Software\WinStateMigrator_UnitTests_{Guid.NewGuid():N}";
    }

    [Fact]
    public async Task EndToEnd_ZstdBackup_IncrementalSync_VssFallback_RegistryAndSmartRestore()
    {
        var oldUserDir = Path.Combine(_tempRoot, "SourcePC", "Users", "OldGamer");
        var oldAppData = Path.Combine(oldUserDir, "AppData", "Roaming");
        var appDir = Path.Combine(oldAppData, "SampleGame");
        Directory.CreateDirectory(appDir);

        var configFile = Path.Combine(appDir, "settings.json");
        var lockedDbFile = Path.Combine(appDir, "profile.sqlite");
        var oldBinaryDll = Path.Combine(appDir, "engine.dll");

        await File.WriteAllTextAsync(configFile, $@"{{ ""saveDir"": ""{oldAppData.Replace("\\", "\\\\")}\\SampleGame\\Saves"" }}");
        await File.WriteAllBytesAsync(lockedDbFile, Encoding.UTF8.GetBytes("SQLITE_LOCKED_STATE_V1"));
        await File.WriteAllBytesAsync(oldBinaryDll, [0x4D, 0x5A, 0x90, 0x00]);

        // Create temporary HKCU registry test key with an embedded legacy user path
        using (var regKey = Registry.CurrentUser.CreateSubKey(_testRegSubKey, writable: true)!)
        {
            regKey.SetValue("InstallConfigPath", $@"{oldAppData}\SampleGame\settings.json", RegistryValueKind.String);
            regKey.SetValue("MaxFps", 144, RegistryValueKind.DWord);
        }

        var sourceTokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = oldUserDir,
            ["%APPDATA%"] = oldAppData,
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(oldUserDir)!.TrimEnd('\\')
        };
        var sourceTokenizer = new PathTokenizer(sourceTokens);

        var discoveredFiles = new List<DiscoveredFileEntry>
        {
            BuildDiscoveredFile(sourceTokenizer, configFile, "Mods & Games", "sample-game", repathEligible: true),
            BuildDiscoveredFile(sourceTokenizer, lockedDbFile, "Mods & Games", "sample-game", repathEligible: false),
            BuildDiscoveredFile(sourceTokenizer, oldBinaryDll, "Mods & Games", "sample-game", repathEligible: false)
        };

        var discoveredItem = new DiscoveredItem(
            Id: "sig:sample-game",
            DisplayName: "Sample Game",
            Category: "Mods & Games",
            SourceKind: DiscoverySourceKind.Signature,
            SignatureId: "sample-game",
            TokenizedDisplayPath: @"%APPDATA%\SampleGame",
            DefaultSelected: true,
            Files: discoveredFiles,
            RegistryTargets: [new DiscoveredRegistryTarget($@"HKCU\{_testRegSubKey}", "sample-game", 2)]);

        // Custom IVssFileReader simulating VSS read for profile.sqlite
        var backupEngine = new BackupEngine(
            tokenizer: sourceTokenizer,
            vssReaderFactory: () => new SimulatedVssReader(lockedDbFile));

        var snapshotDir = Path.Combine(_tempRoot, "ExternalDrive", "Snapshot1");
        var backupOptions = new BackupOptions(
            DestinationPath: snapshotDir,
            SnapshotMode: SnapshotMode.IncrementalUpdateExisting,
            Compression: CompressionKind.Zstd,
            IncludeRegistry: true,
            ExportInstalledApps: false,
            VerifyIntegrityAfterBackup: true);

        // 1. First Backup Run (Zstd + VSS + Registry)
        var summary1 = await backupEngine.RunBackupAsync([discoveredItem], backupOptions);
        Assert.True(summary1.Succeeded);
        Assert.Equal(3, summary1.TotalFilesBackedUp);
        Assert.Equal(0, summary1.ReusedIncrementalFiles);
        Assert.Equal(1, summary1.VssFilesRead);
        Assert.Equal(1, summary1.RegistryKeysExported);

        // 2. Second Backup Run (Incremental Sync — all 3 unchanged files must be reused!)
        var summary2 = await backupEngine.RunBackupAsync([discoveredItem], backupOptions);
        Assert.True(summary2.Succeeded);
        Assert.Equal(3, summary2.TotalFilesBackedUp);
        Assert.Equal(3, summary2.ReusedIncrementalFiles);

        // Clear HKCU key before testing Dry-Run & Restore
        Registry.CurrentUser.DeleteSubKeyTree(_testRegSubKey, throwOnMissingSubKey: false);

        // 3. Prepare Fresh Windows Target PC paths (different username)
        var newUserDir = Path.Combine(_tempRoot, "FreshPC", "Users", "NewPlayer");
        var newAppData = Path.Combine(newUserDir, "AppData", "Roaming");
        var newGameDir = Path.Combine(newAppData, "SampleGame");
        Directory.CreateDirectory(newGameDir);

        // Pre-populate an existing settings.json on the fresh PC to test .bak conflict backup
        var targetSettingsPath = Path.Combine(newGameDir, "settings.json");
        await File.WriteAllTextAsync(targetSettingsPath, @"{ ""default"": true }");

        var targetTokens = new Dictionary<string, string>
        {
            ["%USERPROFILE%"] = newUserDir,
            ["%APPDATA%"] = newAppData,
            ["%SYSTEMDRIVE%"] = Path.GetPathRoot(newUserDir)!.TrimEnd('\\')
        };

        var (_, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(snapshotDir);
        var restoreEngine = new SmartRestoreEngine();
        var restoreOptions = new RestoreOptions(
            SnapshotDirectory: snapshotDir,
            ConfigOnlyOverlay: true,
            EnableFileRepathing: true,
            IncludeRegistry: true,
            GlobalConflictMode: ConflictResolutionMode.BackupExistingToBak,
            CustomTargetTokens: targetTokens);

        // 4. Dry-Run Preview MUST NOT modify files or create registry keys
        var dryRun = restoreEngine.BuildDryRunPlan(manifest, restoreOptions);
        Assert.Equal(2, dryRun.FilesToWrite); // settings.json + profile.sqlite (engine.dll skipped by ConfigOnlyOverlay!)
        Assert.Equal(1, dryRun.FilesSkipped);
        Assert.Equal(1, dryRun.FilesToRepath);
        Assert.Equal(1, dryRun.RegistryKeysToModify);
        Assert.Equal(@"{ ""default"": true }", await File.ReadAllTextAsync(targetSettingsPath));
        Assert.Null(Registry.CurrentUser.OpenSubKey(_testRegSubKey));

        // 5. Execute Smart Restore
        var restoreSummary = await restoreEngine.ExecuteRestoreAsync(manifest, restoreOptions);
        Assert.True(restoreSummary.Succeeded);
        Assert.Equal(2, restoreSummary.FilesRestored);
        Assert.Equal(1, restoreSummary.FilesBackedUpToBak);
        Assert.Equal(1, restoreSummary.FilesRepathed);
        Assert.Equal(1, restoreSummary.RegistryKeysRestored);
        Assert.Equal(1, restoreSummary.RegistryValuesRepathed);
        Assert.True(File.Exists(restoreSummary.ReportLogPath));

        // Verify .bak file preserved pre-existing fresh OS file
        Assert.Equal(@"{ ""default"": true }", await File.ReadAllTextAsync(targetSettingsPath + ".bak"));

        // Verify settings.json had its embedded JSON double-backslash path rewritten to NewPlayer!
        var restoredJson = await File.ReadAllTextAsync(targetSettingsPath);
        Assert.Contains(newAppData.Replace("\\", "\\\\"), restoredJson);
        Assert.DoesNotContain("OldGamer", restoredJson);

        // Verify engine.dll was NOT copied over (Config-Only Overlay)
        Assert.False(File.Exists(Path.Combine(newGameDir, "engine.dll")));

        // Verify VSS-backed-up SQLite file restored intact
        Assert.Equal("SQLITE_LOCKED_STATE_V1", await File.ReadAllTextAsync(Path.Combine(newGameDir, "profile.sqlite")));

        // Verify HKCU registry values restored AND path-rewritten
        using var restoredReg = Registry.CurrentUser.OpenSubKey(_testRegSubKey, writable: false);
        Assert.NotNull(restoredReg);
        Assert.Equal($@"{newAppData}\SampleGame\settings.json", restoredReg.GetValue("InstallConfigPath"));
        Assert.Equal(144, restoredReg.GetValue("MaxFps"));
    }

    [Fact]
    public async Task ConflictResolution_KeepNewerAndSkipIfExists_RespectExistingTargetFiles()
    {
        var srcRoot = Path.Combine(_tempRoot, "SrcKeepNewer");
        Directory.CreateDirectory(srcRoot);
        var srcFile = Path.Combine(srcRoot, "prefs.ini");
        await File.WriteAllTextAsync(srcFile, "version=old_snapshot");
        var olderTime = DateTime.UtcNow.AddDays(-5);
        File.SetLastWriteTimeUtc(srcFile, olderTime);

        var srcTokens = new Dictionary<string, string> { ["%APPDATA%"] = srcRoot };
        var tokenizer = new PathTokenizer(srcTokens);
        var item = new DiscoveredItem(
            "sig:test", "Test", "Windows Utilities", DiscoverySourceKind.Signature, "test", "%APPDATA%", true,
            [BuildDiscoveredFile(tokenizer, srcFile, "Windows Utilities", "test", false)], []);

        var snapDir = Path.Combine(_tempRoot, "SnapKeepNewer");
        var backupEngine = new BackupEngine(tokenizer);
        await backupEngine.RunBackupAsync([item], new BackupOptions(snapDir, SnapshotMode.IncrementalUpdateExisting, CompressionKind.None, false, false, true));

        var dstRoot = Path.Combine(_tempRoot, "DstKeepNewer");
        Directory.CreateDirectory(dstRoot);
        var dstFile = Path.Combine(dstRoot, "prefs.ini");
        await File.WriteAllTextAsync(dstFile, "version=fresh_newer");
        File.SetLastWriteTimeUtc(dstFile, DateTime.UtcNow);

        var (_, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(snapDir);
        var restoreEngine = new SmartRestoreEngine();
        var plan = restoreEngine.BuildDryRunPlan(manifest, new RestoreOptions(
            snapDir,
            ConfigOnlyOverlay: true,
            EnableFileRepathing: false,
            IncludeRegistry: false,
            GlobalConflictMode: ConflictResolutionMode.KeepNewer,
            CustomTargetTokens: new Dictionary<string, string> { ["%APPDATA%"] = dstRoot }));

        Assert.Equal(0, plan.FilesToWrite);
        Assert.Single(plan.FileActions);
        Assert.Equal(DryRunActionKind.SkippedKeepNewer, plan.FileActions[0].Action);
    }

    private static DiscoveredFileEntry BuildDiscoveredFile(
        PathTokenizer tokenizer,
        string fullPath,
        string category,
        string sigId,
        bool repathEligible)
    {
        var info = new FileInfo(fullPath);
        var tokenized = tokenizer.Tokenize(fullPath);
        return new DiscoveredFileEntry(
            SourceAbsolutePath: fullPath,
            TokenizedDestination: tokenized,
            RelativeArchivePath: PathTokenizer.ToArchiveRelativePath(tokenized),
            Category: category,
            SignatureId: sigId,
            SizeBytes: info.Length,
            LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            RepathEligible: repathEligible);
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_testRegSubKey, throwOnMissingSubKey: false);
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure
        }
    }

    private sealed class SimulatedVssReader(string vssTargetPath) : IVssFileReader
    {
        public (Stream Stream, bool UsedVss) OpenForBackupRead(string absoluteFilePath)
        {
            var stream = File.OpenRead(absoluteFilePath);
            var usedVss = string.Equals(
                PathTokenizer.NormalizePath(absoluteFilePath),
                PathTokenizer.NormalizePath(vssTargetPath),
                StringComparison.OrdinalIgnoreCase);
            return (stream, usedVss);
        }

        public void Dispose()
        {
        }
    }
}
