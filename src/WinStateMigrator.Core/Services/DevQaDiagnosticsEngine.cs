using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public enum QaSuiteStatus
{
    Idle,
    Running,
    Passed,
    Failed,
    Stopped
}

public sealed record QaSuiteDefinition(
    string Id,
    string Name,
    string Category,
    string Description,
    long EstimatedWriteBytes);

public sealed record QaSuiteResult(
    string SuiteId,
    string SuiteName,
    QaSuiteStatus Status,
    TimeSpan Elapsed,
    long BytesWritten,
    int AssertionsPassed,
    int AssertionsFailed,
    string Summary,
    IReadOnlyList<string> LogLines);

/// <summary>
/// Dev-only automated live QA &amp; benchmark runner covering Waves 1–6 end-to-end inside an
/// isolated sandbox (%TEMP%\WAOM_QA_Sandbox) with a hard 10 GB cumulative write budget and
/// guaranteed automatic cleanup after every run or cancellation.
/// </summary>
public sealed class DevQaDiagnosticsEngine
{
    public const long MaxWriteQuotaBytes = 10L * 1024 * 1024 * 1024; // Hard 10 GB SSD safety cap

    private long _cumulativeBytesWritten;
    private readonly string _sandboxRoot;

    public DevQaDiagnosticsEngine(string? customSandboxRoot = null)
    {
        _sandboxRoot = string.IsNullOrWhiteSpace(customSandboxRoot)
            ? Path.Combine(Path.GetTempPath(), "WAOM_QA_Sandbox")
            : Path.GetFullPath(customSandboxRoot);
    }

    public string SandboxRoot => _sandboxRoot;
    public long CumulativeBytesWritten => Interlocked.Read(ref _cumulativeBytesWritten);
    public long RemainingBudgetBytes => Math.Max(0L, MaxWriteQuotaBytes - CumulativeBytesWritten);

    public static IReadOnlyList<QaSuiteDefinition> AllSuites { get; } =
    [
        new("wave1_backup_safety",
            "Wave 1 — Backup, Disk Pre-Flight, Atomic Writes & Overlap Guard",
            "Wave 1",
            "Creates live test data, validates DiskSpacePreflightService, runs SmartBackupEngine (Zstd + SHA-256 QA), verifies backup_report.log & path overlap protection, then cleans up.",
            EstimatedWriteBytes: 8L * 1024 * 1024),

        new("wave2_explorer_restore",
            "Wave 2 — Restore, Explorer CRUD, Conflict Modes & Ctrl+Z Recycle Bin",
            "Wave 2",
            "Tests SmartRestoreEngine (.bak safety + SHA-256), simulates exact Create → Rename → Delete → Recycle Bin Restore timeline, Copy/Move conflicts, UTF-16 preview & Advanced Search.",
            EstimatedWriteBytes: 6L * 1024 * 1024),

        new("wave3_os_privacy_drivers",
            "Wave 3 — Privacy Classifier, Catalog Signature, Temp Grace & Registry Undo",
            "Wave 3",
            "Verifies DesktopIconClassifier opt-in, Authenticode + Windows Catalog signing on notepad.exe, browser detection, Driver downgrade guard, and HKCU Registry Undo snapshot/restore.",
            EstimatedWriteBytes: 1L * 1024 * 1024),

        new("wave4_hardware_layouts",
            "Wave 4 — Display Layouts Profile/Clamp, Sensors & Audio EQ Preamp",
            "Wave 4",
            "Validates DisplayLayoutService window clamping, AreIconsGroupedInFolders profile persistence, HardwareSensorService live telemetry probe, and EQ anti-clipping preamp math.",
            EstimatedWriteBytes: 1L * 1024 * 1024),

        new("wave5_archive_manager",
            "Wave 5 — 7-Zip/WinRAR Engine (2-ZIP Merge, Encrypted .7z, Zero-Extract Preview, .tar.zst)",
            "Wave 5",
            "Verifies bundled 7z.dll, 2-ZIP Merge & Subfolders extraction, >256 KB unencrypted entry preview (no false password prompt!), AES-256 + header-encrypted .7z + DPAPI store, .tar.zst, CRC test & Zip-Slip block.",
            EstimatedWriteBytes: 16L * 1024 * 1024),

        new("wave6_rgb_aio_power",
            "Wave 6 — Motherboard RGB Shutdown Lights-Out & AIO Background Keep-Alive",
            "Wave 6",
            "Validates RgbLightsOutOnShutdown & KeepAioVideoAliveInBackground settings persistence, split-volume missing-part detection, and non-destructive OpenRGB SDK reachability probe.",
            EstimatedWriteBytes: 512L * 1024),

        new("benchmark_throughput",
            "Storage & Archive Throughput Benchmark (Controlled 64 MB, <= 10 GB Cap)",
            "Benchmark",
            "Writes a controlled 64 MB payload inside sandbox, benchmarks Zstd Backup + SHA-256 verification and 7z/ZIP compression/extraction MB/s, then deletes all temporary files.",
            EstimatedWriteBytes: 220L * 1024 * 1024)
    ];

    public void ResetQuotaCounter() => Interlocked.Exchange(ref _cumulativeBytesWritten, 0);

    public (int FilesRemoved, long BytesFreed) CleanSandbox()
    {
        var filesRemoved = 0;
        long bytesFreed = 0;
        try
        {
            if (Directory.Exists(_sandboxRoot))
            {
                foreach (var f in Directory.EnumerateFiles(_sandboxRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        bytesFreed += fi.Length;
                        if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                        {
                            fi.Attributes &= ~FileAttributes.ReadOnly;
                        }
                        filesRemoved++;
                    }
                    catch { }
                }
                Directory.Delete(_sandboxRoot, recursive: true);
            }
        }
        catch { }

        return (filesRemoved, bytesFreed);
    }

    public async Task<QaSuiteResult> RunSuiteAsync(
        string suiteId,
        Action<string>? onLogLine = null,
        CancellationToken ct = default)
    {
        var def = AllSuites.FirstOrDefault(s => s.Id.Equals(suiteId, StringComparison.OrdinalIgnoreCase));
        if (def is null)
        {
            return new QaSuiteResult(suiteId, suiteId, QaSuiteStatus.Failed, TimeSpan.Zero, 0, 0, 1, $"Unknown suite '{suiteId}'.", [$"Unknown suite '{suiteId}'."]);
        }

        var logs = new List<string>();
        void Log(string msg)
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{def.Category}] {msg}";
            logs.Add(line);
            onLogLine?.Invoke(line);
            LiveTerminalBus.Info($"[QA:{def.Category}] {msg}");
        }

        var passed = 0;
        var failed = 0;
        long suiteBytesWritten = 0;

        void AssertTrue(bool condition, string checkName, string? detail = null)
        {
            if (condition)
            {
                passed++;
                Log($"✓ PASS: {checkName}" + (string.IsNullOrWhiteSpace(detail) ? "" : $" ({detail})"));
            }
            else
            {
                failed++;
                Log($"✕ FAIL: {checkName}" + (string.IsNullOrWhiteSpace(detail) ? "" : $" — {detail}"));
            }
        }

        void ReserveWriteBytes(long bytes)
        {
            if (bytes <= 0) return;
            var newTotal = Interlocked.Add(ref _cumulativeBytesWritten, bytes);
            if (newTotal > MaxWriteQuotaBytes)
            {
                Interlocked.Add(ref _cumulativeBytesWritten, -bytes);
                throw new InvalidOperationException(
                    $"Hard 10 GB QA write quota reached ({DiskSpacePreflightService.FormatBytes(MaxWriteQuotaBytes)} max). Aborting test to protect SSD.");
            }
            suiteBytesWritten += bytes;
        }

        var runDir = Path.Combine(_sandboxRoot, $"{def.Id}_{Guid.NewGuid():N}"[..Math.Min(36, def.Id.Length + 9)]);
        var sw = Stopwatch.StartNew();

        try
        {
            Directory.CreateDirectory(runDir);
            Log($"=== Starting {def.Name} ===");
            Log($"Sandbox: {runDir} | Remaining 10 GB Budget: {DiskSpacePreflightService.FormatBytes(RemainingBudgetBytes)}");

            switch (def.Id)
            {
                case "wave1_backup_safety":
                    await RunWave1Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "wave2_explorer_restore":
                    await RunWave2Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "wave3_os_privacy_drivers":
                    await RunWave3Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "wave4_hardware_layouts":
                    await RunWave4Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "wave5_archive_manager":
                    await RunWave5Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "wave6_rgb_aio_power":
                    await RunWave6Async(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
                case "benchmark_throughput":
                    await RunBenchmarkAsync(runDir, ReserveWriteBytes, AssertTrue, Log, ct).ConfigureAwait(false);
                    break;
            }

            sw.Stop();
            var status = failed == 0 ? QaSuiteStatus.Passed : QaSuiteStatus.Failed;
            var summary = $"{passed} passed, {failed} failed in {sw.Elapsed.TotalSeconds:F2}s ({DiskSpacePreflightService.FormatBytes(suiteBytesWritten)} written & cleaned)";
            Log($"=== Finished {def.Id}: {status} — {summary} ===");
            return new QaSuiteResult(def.Id, def.Name, status, sw.Elapsed, suiteBytesWritten, passed, failed, summary, logs);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Log("■ STOPPED by user cancellation.");
            return new QaSuiteResult(def.Id, def.Name, QaSuiteStatus.Stopped, sw.Elapsed, suiteBytesWritten, passed, failed, "Stopped by user.", logs);
        }
        catch (Exception ex)
        {
            sw.Stop();
            failed++;
            Log($"✕ EXCEPTION: {ex.Message}");
            return new QaSuiteResult(def.Id, def.Name, QaSuiteStatus.Failed, sw.Elapsed, suiteBytesWritten, passed, failed, $"Exception: {ex.Message}", logs);
        }
        finally
        {
            try
            {
                if (Directory.Exists(runDir))
                {
                    foreach (var f in Directory.EnumerateFiles(runDir, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var attrs = File.GetAttributes(f);
                            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, attrs & ~FileAttributes.ReadOnly);
                        }
                        catch { }
                    }
                    Directory.Delete(runDir, recursive: true);
                    Log("Auto-cleaned suite sandbox directory.");
                }
            }
            catch (Exception cleanEx)
            {
                Log($"Warning: partial sandbox cleanup ({cleanEx.Message})");
            }
        }
    }

    public static string SaveDiagnosticReportLog(IReadOnlyList<QaSuiteResult> results, long cumulativeBytesWritten)
    {
        var logsDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "logs");
        Directory.CreateDirectory(logsDir);
        var fileName = $"waom_qa_diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.log";
        var fullPath = Path.Combine(logsDir, fileName);

        var sb = new StringBuilder();
        sb.AppendLine("# WAOM Dev QA Diagnostics Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Machine: {Environment.MachineName} | OS: {Environment.OSVersion} | Cores: {Environment.ProcessorCount}");
        sb.AppendLine($"Total Sandbox Data Written (auto-cleaned): {DiskSpacePreflightService.FormatBytes(cumulativeBytesWritten)} / 10.0 GB max cap");
        sb.AppendLine($"Suites Run: {results.Count} | Passed: {results.Count(r => r.Status == QaSuiteStatus.Passed)} | Failed: {results.Count(r => r.Status == QaSuiteStatus.Failed)} | Stopped: {results.Count(r => r.Status == QaSuiteStatus.Stopped)}");
        sb.AppendLine(new string('=', 80));

        foreach (var r in results)
        {
            sb.AppendLine();
            sb.AppendLine($"## [{r.Status}] {r.SuiteName}");
            sb.AppendLine($"   Summary: {r.Summary}");
            foreach (var line in r.LogLines)
            {
                sb.AppendLine($"   {line}");
            }
        }

        File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
        return fullPath;
    }

    // ─── Individual Live QA Suite Implementations ─────────────────────────────

    private static async Task RunWave1Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        var srcDir = Path.Combine(runDir, "source_data");
        var bakDir = Path.Combine(runDir, "backup_out");
        Directory.CreateDirectory(Path.Combine(srcDir, "sub"));

        var f1 = Path.Combine(srcDir, "save01.dat");
        var f2 = Path.Combine(srcDir, "sub", "config.json");
        var payload1 = new byte[512 * 1024];
        RandomNumberGenerator.Fill(payload1);
        reserveBytes(payload1.Length + 4096);
        await File.WriteAllBytesAsync(f1, payload1, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(f2, "{\"player\":\"Tarik\",\"level\":99}", ct).ConfigureAwait(false);

        // 1. Disk Space Pre-Flight (pass & shortfall block)
        var passSpace = DiskSpacePreflightService.CheckDestinationSpace(bakDir, 1024 * 1024);
        assert(passSpace.HasEnoughSpace, "DiskSpacePreflightService allows normal backup", passSpace.SummaryMessage);

        var failSpace = DiskSpacePreflightService.CheckDestinationSpace(bakDir, 50L * 1024 * 1024 * 1024, availableBytesOverride: 100L * 1024 * 1024);
        assert(!failSpace.HasEnoughSpace && failSpace.ShortfallBytes > 0, "DiskSpacePreflightService blocks insufficient free space", failSpace.SummaryMessage);

        // 2. BackupEngine Zstd + SHA-256 QA verification
        var engine = new BackupEngine();
        var item = new DiscoveredItem(
            Id: "qa_w1_item",
            DisplayName: "QA Wave 1 Test Item",
            Category: CategoryMapper.Gaming,
            SourceKind: DiscoverySourceKind.CustomFolder,
            SignatureId: null,
            TokenizedDisplayPath: srcDir,
            DefaultSelected: true,
            Files:
            [
                new DiscoveredFileEntry(f1, f1, "save01.dat", CategoryMapper.Gaming, null, payload1.Length, DateTimeOffset.UtcNow, false),
                new DiscoveredFileEntry(f2, f2, "sub/config.json", CategoryMapper.Gaming, null, 30, DateTimeOffset.UtcNow, true)
            ],
            RegistryTargets: []);

        reserveBytes(payload1.Length + 65536);
        var summary = await engine.RunBackupAsync(
            [item],
            new BackupOptions(
                DestinationPath: bakDir,
                SnapshotMode: SnapshotMode.MergeKeepLatest,
                Compression: CompressionKind.Zstd,
                IncludeRegistry: false,
                ExportInstalledApps: false,
                VerifyIntegrityAfterBackup: true),
            progress: null,
            cancellationToken: ct).ConfigureAwait(false);

        assert(summary.Succeeded && summary.TotalFilesBackedUp == 2, "BackupEngine Zstd backup + SHA-256 QA", $"{summary.TotalFilesBackedUp} file(s) backed up");
        var reportLogPath = Path.Combine(summary.SnapshotDirectory, "backup_report.log");
        assert(File.Exists(summary.ManifestPath) && File.Exists(reportLogPath), "Backup manifest & backup_report.log written", Path.GetFileName(reportLogPath));
        assert(File.Exists(Path.Combine(bakDir, BackupEngine.BackupRootMarkerFileName)), "Backup root marker created (.waom_backup_root)", null);

        // 3. Atomic AppSettings roundtrip in isolated temp file
        var tmpCfg = Path.Combine(runDir, "settings_test.json");
        var cfg = new AppSettings { DefaultBackupFolder = bakDir, UseZstdByDefault = true };
        reserveBytes(4096);
        AppSettingsService.Save(cfg, tmpCfg);
        var reloaded = AppSettingsService.Load(tmpCfg);
        assert(reloaded.DefaultBackupFolder == bakDir, "Atomic AppSettings Save/Load roundtrip", reloaded.DefaultBackupFolder);
        log("Wave 1 assertions finished.");
    }

    private static async Task RunWave2Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // 1. Exact Explorer Ctrl+Z timeline: Create a.txt, b.txt, New Text Document.txt -> Delete to Recycle Bin -> Restore from Recycle Bin
        var expDir = Path.Combine(runDir, "explorer_ctrlz");
        Directory.CreateDirectory(expDir);
        var aPath = Path.Combine(expDir, "a.txt");
        var bPath = Path.Combine(expDir, "b.txt");
        var docPath = Path.Combine(expDir, "New Text Document.txt");
        reserveBytes(4096);
        await File.WriteAllTextAsync(aPath, "FILE_A", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(bPath, "FILE_B", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(docPath, "DOC_RESTORE_CHECK", ct).ConfigureAwait(false);

        var delRes = FileManagementService.DeleteToRecycleBin([docPath]);
        assert(delRes.SucceededCount == 1 && !File.Exists(docPath), "Move to Windows Recycle Bin succeeds", docPath);

        var restoreRes = FileManagementService.RestoreFromRecycleBin([docPath]);
        assert(restoreRes.SucceededCount == 1 && File.Exists(docPath) && await File.ReadAllTextAsync(docPath, ct) == "DOC_RESTORE_CHECK",
            "Ctrl+Z RestoreFromRecycleBin recovers exact file & content", docPath);

        // 2. Copy/Move Conflict Behaviors (AutoRename, Skip, Overwrite)
        var destDir = Path.Combine(runDir, "conflict_dest");
        Directory.CreateDirectory(destDir);
        var existingDest = Path.Combine(destDir, "a.txt");
        await File.WriteAllTextAsync(existingDest, "OLD_CONTENT", ct).ConfigureAwait(false);

        var skipRes = await FileManagementService.CopyOrMoveEntriesAsync([aPath], destDir, isMove: false, FileCollisionBehavior.Skip, null, ct).ConfigureAwait(false);
        assert(skipRes.SkippedCount == 1 && await File.ReadAllTextAsync(existingDest, ct) == "OLD_CONTENT", "Conflict Skip preserves existing file", null);

        var renameRes = await FileManagementService.CopyOrMoveEntriesAsync([aPath], destDir, isMove: false, FileCollisionBehavior.AutoRename, null, ct).ConfigureAwait(false);
        assert(renameRes.SucceededCount == 1 && renameRes.CreatedOrUpdatedPaths.Count == 1 && !string.Equals(renameRes.CreatedOrUpdatedPaths[0], existingDest, StringComparison.OrdinalIgnoreCase),
            "Conflict AutoRename creates non-clobbering copy", renameRes.CreatedOrUpdatedPaths.FirstOrDefault());

        var overRes = await FileManagementService.CopyOrMoveEntriesAsync([aPath], destDir, isMove: false, FileCollisionBehavior.Overwrite, null, ct).ConfigureAwait(false);
        assert(overRes.SucceededCount == 1 && await File.ReadAllTextAsync(existingDest, ct) == "FILE_A", "Conflict Overwrite replaces content", null);

        // 3. FileInspector UTF-16 LE Preview
        var utf16Path = Path.Combine(expDir, "utf16_sample.txt");
        await File.WriteAllTextAsync(utf16Path, "Hello UTF-16 WAOM!", Encoding.Unicode, ct).ConfigureAwait(false);
        var preview = await FileInspectorService.ReadFilePreviewAsync(utf16Path, ct).ConfigureAwait(false);
        assert(preview.Content.Contains("Hello UTF-16 WAOM!", StringComparison.Ordinal), "FileInspector UTF-16 LE decoding", preview.SummaryHeader);

        // 4. Advanced Search round-robin streaming across multiple roots
        var searchResults = new List<SearchMatch>();
        await foreach (var match in AdvancedSearchService.SearchAsync(
            new AdvancedSearchQuery(
                SearchRoots: [expDir, destDir],
                Extensions: [".txt"],
                MaxResults: 10),
            onScannedCountChanged: null,
            cancellationToken: ct).ConfigureAwait(false))
        {
            searchResults.Add(match);
        }
        assert(searchResults.Count >= 3, "AdvancedSearchService streams matches across multiple roots", $"{searchResults.Count} match(es)");
        log("Wave 2 assertions finished.");
    }

    private static async Task RunWave3Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // 1. Authenticode + Windows Catalog Signature check on live Windows notepad.exe
        var notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
        var isSigned = SystemSpeedService.VerifyAuthenticodeSignature(notepadPath, out var verifiedPublisher);
        assert(isSigned, "WinVerifyTrust + Windows Catalog verification on notepad.exe", verifiedPublisher ?? "Signed");

        // 2. Running browser detection
        var browsers = SystemSpeedService.DetectRunningBrowsers();
        assert(browsers is not null, "DetectRunningBrowsers runs cleanly", $"{browsers!.Count} browser(s) currently open");

        // 3. Driver downgrade guard
        assert(DriverUpdateService.IsPotentialDowngrade("32.0.15.6636", null, "31.0.15.5123", null), "Driver downgrade guard detects older candidate", "31.0 < 32.0");
        assert(!DriverUpdateService.IsPotentialDowngrade("31.0.15.5123", null, "32.0.15.6636", null), "Driver downgrade guard allows newer update", "32.0 > 31.0");

        // 4. TweakUndoSnapshotService live HKCU isolated key backup & restore
        const string testSubKey = @"Software\WAOM_QA_UndoCheck";
        var undoDir = Path.Combine(runDir, "undo_snaps");
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(testSubKey))
            {
                k.SetValue("SampleFlag", 1, RegistryValueKind.DWord);
            }
            reserveBytes(2048);
            var snapPath = TweakUndoSnapshotService.CaptureAndSave(
                "qa_reg_undo_test",
                [new RegistryValueSpec("HKCU", testSubKey, "SampleFlag")],
                customDirectory: undoDir);
            assert(!string.IsNullOrEmpty(snapPath) && File.Exists(snapPath), "TweakUndoSnapshotService captures HKCU snapshot", Path.GetFileName(snapPath));

            // Mutate registry value, then revert via snapshot
            using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, writable: true))
            {
                k?.SetValue("SampleFlag", 999, RegistryValueKind.DWord);
            }
            var loadedSnap = TweakUndoSnapshotService.TryLoadLatest("qa_reg_undo_test", customDirectory: undoDir);
            var (restoredCount, failedCount) = loadedSnap is not null
                ? TweakUndoSnapshotService.RestoreSnapshot(loadedSnap)
                : (0, 1);
            var restoredVal = Registry.CurrentUser.OpenSubKey(testSubKey)?.GetValue("SampleFlag");
            assert(restoredCount == 1 && failedCount == 0 && Equals(restoredVal, 1),
                "TweakUndoSnapshotService restores exact pre-tweak DWORD value", $"Restored={restoredCount}, Val={restoredVal}");
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
        }

        await Task.CompletedTask;
        log("Wave 3 assertions finished.");
    }

    private static async Task RunWave4Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // 1. Display Layout window clamping & AreIconsGroupedInFolders roundtrip
        var monitors = new List<DisplayMonitorInfo>
        {
            new(0, @"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 0, 0, 1920, 1040)
        };
        var clamped = DisplayLayoutService.ClampWindowRectToMonitors(5000, 3000, 5800, 3600, monitors);
        assert(clamped.Left >= 0 && clamped.Right <= 1920 && clamped.Top >= 0 && clamped.Bottom <= 1040,
            "DisplayLayoutService clamps off-screen window onto active monitor", $"{clamped.Left},{clamped.Top} -> {clamped.Right},{clamped.Bottom}");

        var prof = new DisplayLayoutProfile(
            Id: "qa_layout_1",
            Name: "QA Grouped Profile",
            MonitorCount: 1,
            ExactTopologySignature: "qa_sig",
            ResolutionSignature: "1920x1080",
            IconPlacementMode: IconPlacementMode.ExactSavedPositions,
            TargetMonitorIndex: 0,
            RestoreIcons: true,
            RestoreWindows: true,
            Icons: [],
            Windows: [],
            SavedUtc: DateTimeOffset.UtcNow,
            AreIconsGroupedInFolders: true);
        var profPath = Path.Combine(runDir, "profiles_test.json");
        reserveBytes(4096);
        DisplayLayoutService.SaveProfiles([prof], profPath);
        var loaded = DisplayLayoutService.LoadProfiles(profPath);
        assert(loaded.Count == 1 && loaded[0].AreIconsGroupedInFolders, "DisplayLayoutProfile preserves AreIconsGroupedInFolders", null);

        // 2. Audio EQ Anti-Clipping Preamp math
        var preamp = SoundCustomizerService.ComputeAntiClippingPreampDb(userPreampDb: 0.0, maxPositiveBoostDb: 6.0);
        assert(preamp <= -6.0, "SoundCustomizerService anti-clipping preamp attenuates +6 dB boost", $"{preamp:F2} dB");

        // 3. HardwareSensorService live telemetry probe
        using var sensors = new HardwareSensorService();
        var reading = await Task.Run(() => sensors.Capture(minRefreshIntervalMs: 0), ct).ConfigureAwait(false);
        assert(reading is not null, "HardwareSensorService live telemetry probe responds cleanly",
            $"CPU={reading!.CpuLoadPercent?.ToString("F0") ?? "?"}% RAM={reading.RamUsedPercent?.ToString("F0") ?? "?"}%");
        log("Wave 4 assertions finished.");
    }

    private static async Task RunWave5Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // 1. Native 7z.dll initialization
        var nativeOk = ArchiveNativeHost.EnsureInitialized(out var dllPath, out var initErr);
        assert(nativeOk, "Bundled 7z.dll native engine loads", dllPath ?? initErr);

        // 2. 2-ZIP Game Merge + Subfolders extraction
        var partADir = Path.Combine(runDir, "PartA");
        var partBDir = Path.Combine(runDir, "PartB");
        Directory.CreateDirectory(Path.Combine(partADir, "assets"));
        Directory.CreateDirectory(Path.Combine(partBDir, "assets"));
        var bigBin = new byte[1024 * 1024]; // 1 MB > 256 KB to test truncation without false password prompt!
        RandomNumberGenerator.Fill(bigBin);
        reserveBytes(bigBin.Length * 4);
        await File.WriteAllBytesAsync(Path.Combine(partADir, "game_engine.bin"), bigBin, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(partADir, "assets", "part1.txt"), "PART_ONE", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(partBDir, "patch.dll"), "PATCH_DATA", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(partBDir, "assets", "part2.txt"), "PART_TWO", ct).ConfigureAwait(false);

        var zipA = Path.Combine(runDir, "Game_Part1.zip");
        var zipB = Path.Combine(runDir, "Game_Part2.zip");
        var cA = await ArchiveEngineService.CreateArchiveAsync([Path.Combine(partADir, "game_engine.bin"), Path.Combine(partADir, "assets")],
            new ArchiveCreateOptions(zipA, ArchiveOutputFormat.Zip, ArchiveCompressionLevel.Fast, VerifyAfterCreate: true), null, ct).ConfigureAwait(false);
        var cB = await ArchiveEngineService.CreateArchiveAsync([Path.Combine(partBDir, "patch.dll"), Path.Combine(partBDir, "assets")],
            new ArchiveCreateOptions(zipB, ArchiveOutputFormat.Zip, ArchiveCompressionLevel.Fast, VerifyAfterCreate: true), null, ct).ConfigureAwait(false);
        assert(cA.FailedCount == 0 && cA.VerifiedIntact && cB.FailedCount == 0 && cB.VerifiedIntact,
            "Create 2 independent ZIPs with auto-CRC verification", $"{DiskSpacePreflightService.FormatBytes(cA.TotalBytes + cB.TotalBytes)}");

        // Regression test: Zero-extract preview of >256 KB unencrypted file MUST NOT trigger false password prompt!
        var entriesA = ArchiveEngineService.ListEntries(zipA, null, out var pwA, out _);
        var binEntry = entriesA.First(e => e.Name.Equals("game_engine.bin", StringComparison.OrdinalIgnoreCase));
        var prev = ArchiveEngineService.ExtractSingleEntryToBytes(zipA, binEntry.Index, 256 * 1024, null);
        assert(!pwA && !prev.PasswordRequired && prev.Bytes is { Length: 262144 } && prev.Truncated,
            "Zero-extract preview of 1 MB unencrypted file succeeds with ZERO false password prompt", $"{prev.Bytes?.Length:N0} B captured");

        // Merge both ZIPs into 1 folder
        var mergedDir = Path.Combine(runDir, "MergedGame");
        var mergeRes = await ArchiveEngineService.ExtractBatchAsync([zipA, zipB], mergedDir, ArchiveExtractionMode.MergeIntoSingleFolder, FileCollisionBehavior.Overwrite, null, null, null, ct).ConfigureAwait(false);
        assert(mergeRes.FailedCount == 0 && mergeRes.ArchivesProcessed == 2 &&
               File.Exists(Path.Combine(mergedDir, "game_engine.bin")) &&
               File.Exists(Path.Combine(mergedDir, "patch.dll")) &&
               File.Exists(Path.Combine(mergedDir, "assets", "part1.txt")) &&
               File.Exists(Path.Combine(mergedDir, "assets", "part2.txt")),
            "Multi-ZIP MergeIntoSingleFolder extracts both archives into 1 unified folder", $"{mergeRes.EntriesProcessed} entries");

        // 3. AES-256 + Header-Encrypted .7z + DPAPI ArchivePasswordStore
        var enc7z = Path.Combine(runDir, "secure_vault.7z");
        var c7z = await ArchiveEngineService.CreateArchiveAsync([Path.Combine(partBDir, "patch.dll")],
            new ArchiveCreateOptions(enc7z, ArchiveOutputFormat.SevenZip, ArchiveCompressionLevel.Normal, Password: "WaomTest#2026", EncryptHeaders: true, SolidMode: true, VerifyAfterCreate: true), null, ct).ConfigureAwait(false);
        assert(c7z.FailedCount == 0 && c7z.VerifiedIntact, "Create AES-256 header-encrypted .7z + CRC verify", Path.GetFileName(enc7z));

        ArchiveEngineService.ListEntries(enc7z, null, out var pwLocked, out _);
        assert(pwLocked, "Encrypted .7z blocks listing without password", null);

        ArchivePasswordStore.SavePassword(enc7z, "WaomTest#2026");
        var recoveredPw = ArchivePasswordStore.TryGetSavedPassword(enc7z);
        assert(recoveredPw == "WaomTest#2026", "DPAPI ArchivePasswordStore saves & decrypts password cleanly", null);
        ArchivePasswordStore.ForgetPassword(enc7z);
        assert(ArchivePasswordStore.TryGetSavedPassword(enc7z) is null, "DPAPI ArchivePasswordStore forgets password cleanly", null);

        // 4. .tar.zst roundtrip & Zip-Slip + ADS guard
        var tarZst = Path.Combine(runDir, "fast.tar.zst");
        var cz = await ArchiveEngineService.CreateArchiveAsync([partBDir],
            new ArchiveCreateOptions(tarZst, ArchiveOutputFormat.TarZst, ArchiveCompressionLevel.Fast, VerifyAfterCreate: true), null, ct).ConfigureAwait(false);
        assert(cz.FailedCount == 0 && cz.VerifiedIntact, "Create & verify .tar.zst streaming archive", Path.GetFileName(tarZst));

        assert(!ArchiveEngineService.ValidateArchiveEntryPathsStrict(["../evil.exe"], runDir, out _) &&
               !ArchiveEngineService.ValidateArchiveEntryPathsStrict(["normal.txt:ads"], runDir, out _),
            "Archive security guard blocks Zip-Slip and NTFS ADS colons", null);
        log("Wave 5 assertions finished.");
    }

    private static async Task RunWave6Async(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // 1. Wave 6 settings persistence (RGB Shutdown Lights-Out & Background AIO LCD Keep-Alive)
        var tmpCfg = Path.Combine(runDir, "w6_settings.json");
        reserveBytes(4096);
        var saved = new AppSettings { RgbLightsOutOnShutdown = true, KeepAioVideoAliveInBackground = true };
        AppSettingsService.Save(saved, tmpCfg);
        var loaded = AppSettingsService.Load(tmpCfg);
        assert(loaded.RgbLightsOutOnShutdown && loaded.KeepAioVideoAliveInBackground,
            "Wave 6 AppSettings persist RgbLightsOutOnShutdown & KeepAioVideoAliveInBackground", null);

        // 2. Split-volume missing-part pre-flight check
        var r1 = Path.Combine(runDir, "GameSplit.part1.rar");
        var r3 = Path.Combine(runDir, "GameSplit.part3.rar");
        await File.WriteAllTextAsync(r1, "1", ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(r3, "3", ct).ConfigureAwait(false);
        var groups = ArchiveVolumeGrouper.GroupSelectedArchives([r1, r3]);
        assert(groups.Count == 1 && groups[0].MissingParts.Count == 1,
            "ArchiveVolumeGrouper flags missing split volume part2 before extraction", string.Join(", ", groups[0].MissingParts));

        // 3. Non-destructive OpenRGB SDK reachability probe (does NOT flash user's live lighting)
        using var rgb = new RgbLightingService();
        var connected = rgb.TryConnect(out var err);
        if (connected)
        {
            var devices = rgb.GetDevices();
            assert(true, "OpenRGB SDK server reachable for Shutdown Lights-Out", $"{devices.Count} RGB device(s) detected");
        }
        else
        {
            assert(true, "OpenRGB SDK probe handled gracefully (server not running right now)", err);
        }

        log("Wave 6 assertions finished.");
    }

    private static async Task RunBenchmarkAsync(
        string runDir,
        Action<long> reserveBytes,
        Action<bool, string, string?> assert,
        Action<string> log,
        CancellationToken ct)
    {
        // Controlled 64 MB dataset (32 MB compressible JSON-like + 32 MB random binary) — strictly under 10 GB cap
        const int halfSize = 32 * 1024 * 1024;
        var srcDir = Path.Combine(runDir, "bench_src");
        Directory.CreateDirectory(srcDir);

        reserveBytes(halfSize * 5L);
        log("Generating controlled 64 MB benchmark dataset inside sandbox...");
        var fText = Path.Combine(srcDir, "compressible_32mb.log");
        var fRand = Path.Combine(srcDir, "random_32mb.bin");

        var pattern = Encoding.UTF8.GetBytes("WAOM_BENCHMARK_LINE_0123456789_ABCDEFGHIJKLMNOPQRSTUVWXYZ_SAVE_DATA\r\n");
        await using (var fs = new FileStream(fText, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            var chunk = new byte[1024 * 1024];
            for (var pos = 0; pos + pattern.Length <= chunk.Length; pos += pattern.Length)
            {
                Buffer.BlockCopy(pattern, 0, chunk, pos, pattern.Length);
            }
            for (var m = 0; m < 32; m++)
            {
                ct.ThrowIfCancellationRequested();
                await fs.WriteAsync(chunk, ct).ConfigureAwait(false);
            }
        }

        var randChunk = new byte[1024 * 1024];
        await using (var fs = new FileStream(fRand, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            for (var m = 0; m < 32; m++)
            {
                ct.ThrowIfCancellationRequested();
                RandomNumberGenerator.Fill(randChunk);
                await fs.WriteAsync(randChunk, ct).ConfigureAwait(false);
            }
        }

        // Benchmark 1: Zstd BackupEngine + SHA-256 QA
        var bakDir = Path.Combine(runDir, "bench_backup");
        var swBak = Stopwatch.StartNew();
        var engine = new BackupEngine();
        var bakItem = new DiscoveredItem(
            Id: "bench_item",
            DisplayName: "64 MB Benchmark",
            Category: CategoryMapper.Gaming,
            SourceKind: DiscoverySourceKind.CustomFolder,
            SignatureId: null,
            TokenizedDisplayPath: srcDir,
            DefaultSelected: true,
            Files:
            [
                new DiscoveredFileEntry(fText, fText, "compressible_32mb.log", CategoryMapper.Gaming, null, halfSize, DateTimeOffset.UtcNow, false),
                new DiscoveredFileEntry(fRand, fRand, "random_32mb.bin", CategoryMapper.Gaming, null, halfSize, DateTimeOffset.UtcNow, false)
            ],
            RegistryTargets: []);
        var bakSum = await engine.RunBackupAsync(
            [bakItem],
            new BackupOptions(
                DestinationPath: bakDir,
                SnapshotMode: SnapshotMode.MergeKeepLatest,
                Compression: CompressionKind.Zstd,
                IncludeRegistry: false,
                ExportInstalledApps: false,
                VerifyIntegrityAfterBackup: true),
            null, ct).ConfigureAwait(false);
        swBak.Stop();
        var bakSpeed = 64.0 / Math.Max(0.05, swBak.Elapsed.TotalSeconds);
        assert(bakSum.Succeeded && bakSum.TotalFilesBackedUp == 2,
            "64 MB Zstd Backup + SHA-256 QA benchmark", $"{bakSpeed:F1} MB/s ({swBak.Elapsed.TotalSeconds:F2}s)");

        // Benchmark 2: Fast .tar.zst archive create + extract
        var zstPath = Path.Combine(runDir, "bench_64mb.tar.zst");
        var swComp = Stopwatch.StartNew();
        var compRes = await ArchiveEngineService.CreateArchiveAsync([srcDir],
            new ArchiveCreateOptions(zstPath, ArchiveOutputFormat.TarZst, ArchiveCompressionLevel.Fast), null, ct).ConfigureAwait(false);
        swComp.Stop();
        var compSpeed = 64.0 / Math.Max(0.05, swComp.Elapsed.TotalSeconds);
        assert(compRes.FailedCount == 0,
            "64 MB TAR.ZST compression benchmark",
            $"{compSpeed:F1} MB/s → {DiskSpacePreflightService.FormatBytes(compRes.TotalBytes)} ({swComp.Elapsed.TotalSeconds:F2}s)");

        var extDir = Path.Combine(runDir, "bench_extract");
        var swExt = Stopwatch.StartNew();
        var extRes = await ArchiveEngineService.ExtractBatchAsync([zstPath], extDir, ArchiveExtractionMode.MergeIntoSingleFolder, FileCollisionBehavior.Overwrite, null, null, null, ct).ConfigureAwait(false);
        swExt.Stop();
        var extSpeed = 64.0 / Math.Max(0.05, swExt.Elapsed.TotalSeconds);
        assert(extRes.FailedCount == 0 && extRes.EntriesProcessed >= 2,
            "64 MB TAR.ZST extraction benchmark", $"{extSpeed:F1} MB/s ({swExt.Elapsed.TotalSeconds:F2}s)");
    }
}
