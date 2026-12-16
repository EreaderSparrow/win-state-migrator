using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinStateMigrator.Core.Models;
using ZstdSharp;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Executes path-normalized backups (both timestamped snapshots and in-place incremental sync)
/// with shared-read + VSS fallback, streaming SHA-256 hashing, optional Zstandard (.zst) compression,
/// HKCU registry export, installed software inventory export, and post-backup integrity verification.
/// </summary>
public sealed class BackupEngine
{
    public const string BackupRootMarkerFileName = ".waom_backup_root";

    private readonly PathTokenizer _tokenizer;
    private readonly Func<IVssFileReader> _vssReaderFactory;
    private readonly RegistryExportImportService _registryService;
    private readonly SoftwareInventoryService _inventoryService;

    public BackupEngine(
        PathTokenizer? tokenizer = null,
        Func<IVssFileReader>? vssReaderFactory = null,
        RegistryExportImportService? registryService = null,
        SoftwareInventoryService? inventoryService = null)
    {
        _tokenizer = tokenizer ?? new PathTokenizer();
        _vssReaderFactory = vssReaderFactory ?? (() => new VssSnapshotService());
        _registryService = registryService ?? new RegistryExportImportService();
        _inventoryService = inventoryService ?? new SoftwareInventoryService();
    }

    public async Task<BackupSummary> RunBackupAsync(
        IReadOnlyList<DiscoveredItem> selectedItems,
        BackupOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(
            () => ExecuteBackupInternalAsync(selectedItems, options, progress, cancellationToken),
            cancellationToken);
    }

    private async Task<BackupSummary> ExecuteBackupInternalAsync(
        IReadOnlyList<DiscoveredItem> selectedItems,
        BackupOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var auditLog = new List<AuditLogEntry>();

        var snapshotId = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHHmmssZ");
        var snapshotDir = ResolveSnapshotDirectory(options.DestinationPath, options.SnapshotMode, snapshotId);
        Directory.CreateDirectory(snapshotDir);
        WriteBackupRootMarkerSafe(snapshotDir);

        var compressionModeStr = options.Compression == CompressionKind.Zstd ? "zstd" : "none";
        var useZstd = options.Compression == CompressionKind.Zstd;

        // Deduplicate files by SourceAbsolutePath, then resolve any TokenizedDestination collisions
        // (e.g., when backing up game saves across both C: active Windows and E: secondary Windows).
        var rawFiles = selectedItems
            .SelectMany(i => i.Files)
            .GroupBy(f => f.SourceAbsolutePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var allFiles = ResolveSameRunDestinationCollisions(rawFiles, options.DuplicateDestinationPolicy);

        var isActiveOs = options.SourceContext?.IsActiveWindows ?? true;
        var allRegistryTargets = (options.IncludeRegistry && isActiveOs)
            ? selectedItems.SelectMany(i => i.RegistryTargets).ToList()
            : [];

        var totalBytes = allFiles.Sum(f => f.SizeBytes);
        var totalFiles = allFiles.Count;

        void LogAudit(AuditSeverity severity, string stage, string message, string? path = null, string currentItem = "")
        {
            var entry = new AuditLogEntry(DateTimeOffset.UtcNow, severity, stage, message, path);
            auditLog.Add(entry);
            progress?.Report(new OperationProgress(
                Phase: stage,
                CurrentItem: currentItem,
                ProcessedFiles: 0,
                TotalFiles: totalFiles,
                ProcessedBytes: 0,
                TotalBytes: totalBytes,
                ThroughputMegabytesPerSec: 0,
                VssFilesRead: 0,
                SkippedLockedFiles: 0,
                LatestLog: entry));
        }

        LogAudit(AuditSeverity.Info, "Init", $"Preparing snapshot at '{snapshotDir}' (Mode: {options.SnapshotMode}, Compression: {compressionModeStr}).");

        // Load previous manifest if doing incremental sync, merge-keep-latest, or sibling snapshot seed
        var previousEntriesByDest = LoadReusableEntries(options.DestinationPath, snapshotDir, compressionModeStr, out var previousSnapshotDir);
        BackupManifest? existingInPlaceManifest = null;
        if (options.SnapshotMode == SnapshotMode.MergeKeepLatest)
        {
            var existingManifestPath = Path.Combine(snapshotDir, "manifest.json");
            if (TryLoadCompatibleManifest(existingManifestPath, compressionModeStr, out var loadedInPlace))
            {
                existingInPlaceManifest = loadedInPlace;
            }
        }

        var manifestFiles = new List<ManifestFileEntry>(allFiles.Count);
        var processedFiles = 0;
        long processedUncompressedBytes = 0;
        long writtenArchiveBytes = 0;
        var reusedCount = 0;
        var vssCount = 0;
        var skippedLockedCount = 0;

        using (var fileReader = _vssReaderFactory())
        {
            foreach (var file in allFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var relArchivePath = PathTokenizer.ToArchiveRelativePath(file.TokenizedDestination, zstdCompressed: useZstd);
                var destArchiveFullPath = Path.Combine(snapshotDir, relArchivePath.Replace('/', Path.DirectorySeparatorChar));

                // In MergeKeepLatest mode, if the existing backup already has a strictly newer copy, keep that newer copy!
                if (options.SnapshotMode == SnapshotMode.MergeKeepLatest &&
                    previousEntriesByDest.TryGetValue(file.TokenizedDestination, out var existingNewer) &&
                    existingNewer.LastWriteUtc > file.LastWriteUtc.AddSeconds(1) &&
                    previousSnapshotDir is not null)
                {
                    var existingArchiveFull = Path.Combine(previousSnapshotDir, existingNewer.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(existingArchiveFull))
                    {
                        var existingInfo = new FileInfo(existingArchiveFull);
                        writtenArchiveBytes += existingInfo.Length;
                        processedUncompressedBytes += existingNewer.SizeBytes;
                        processedFiles++;
                        reusedCount++;
                        manifestFiles.Add(existingNewer);
                        ReportFileProgress(progress, "Merging (Kept Newer Existing Copy)", file.TokenizedDestination,
                            processedFiles, totalFiles, processedUncompressedBytes, totalBytes, stopwatch.Elapsed, vssCount, skippedLockedCount, null);
                        continue;
                    }
                }

                // Check fast incremental reuse (matching tokenizedDestination + sizeBytes + lastWriteUtc + intact archive file)
                if (previousEntriesByDest.TryGetValue(file.TokenizedDestination, out var prevEntry) &&
                    prevEntry.SizeBytes == file.SizeBytes &&
                    Math.Abs((prevEntry.LastWriteUtc - file.LastWriteUtc).TotalSeconds) < 1.0 &&
                    previousSnapshotDir is not null)
                {
                    var prevArchiveFullPath = Path.Combine(previousSnapshotDir, prevEntry.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(prevArchiveFullPath))
                    {
                        if (!string.Equals(prevArchiveFullPath, destArchiveFullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destArchiveFullPath)!);
                            File.Copy(prevArchiveFullPath, destArchiveFullPath, overwrite: true);
                        }

                        var existingInfo = new FileInfo(destArchiveFullPath);
                        writtenArchiveBytes += existingInfo.Length;
                        processedUncompressedBytes += file.SizeBytes;
                        processedFiles++;
                        reusedCount++;

                        manifestFiles.Add(prevEntry with
                        {
                            RelativeArchivePath = relArchivePath,
                            Category = file.Category,
                            SignatureId = file.SignatureId,
                            RepathEligible = file.RepathEligible,
                            SourceInstanceId = file.SourceInstanceId ?? prevEntry.SourceInstanceId
                        });

                        ReportFileProgress(progress, "Backing Up (Incremental Reuse)", file.TokenizedDestination,
                            processedFiles, totalFiles, processedUncompressedBytes, totalBytes, stopwatch.Elapsed, vssCount, skippedLockedCount, null);
                        continue;
                    }
                }

                // Stream source file -> SHA-256 + Raw/Zstd archive file
                // Includes automatic VSS retry when direct open succeeds (FileShare.ReadWrite)
                // but streaming ReadAsync hits a byte-range lock (e.g. LevelDB/SQLite LockFileEx).
                try
                {
                    var (sourceStream, usedVss) = fileReader.OpenForBackupRead(file.SourceAbsolutePath);
                    long actualSourceBytes;
                    string sha256Hex;

                    try
                    {
                        await using (sourceStream)
                        {
                            (actualSourceBytes, sha256Hex) = await CopyAndHashToArchiveAsync(
                                sourceStream, destArchiveFullPath, useZstd, cancellationToken);
                        }
                    }
                    catch (IOException readEx) when (!usedVss && !DiskSpacePreflightService.IsDiskFullException(readEx))
                    {
                        await using var vssStream = fileReader.OpenFromVssFallback(file.SourceAbsolutePath, readEx);
                        usedVss = true;
                        (actualSourceBytes, sha256Hex) = await CopyAndHashToArchiveAsync(
                            vssStream, destArchiveFullPath, useZstd, cancellationToken);
                    }

                    var archiveFileInfo = new FileInfo(destArchiveFullPath);
                    writtenArchiveBytes += archiveFileInfo.Length;

                    var currentLastWriteUtc = File.Exists(file.SourceAbsolutePath)
                        ? new DateTimeOffset(File.GetLastWriteTimeUtc(file.SourceAbsolutePath), TimeSpan.Zero)
                        : file.LastWriteUtc;

                    AuditLogEntry? vssAudit = null;
                    if (usedVss)
                    {
                        vssCount++;
                        vssAudit = new AuditLogEntry(
                            DateTimeOffset.UtcNow,
                            AuditSeverity.VssRead,
                            "VSS",
                            $"Read locked file via Volume Shadow Copy: {file.TokenizedDestination}",
                            file.SourceAbsolutePath);
                        auditLog.Add(vssAudit);
                    }

                    manifestFiles.Add(new ManifestFileEntry(
                        RelativeArchivePath: relArchivePath,
                        TokenizedDestination: file.TokenizedDestination,
                        SignatureId: file.SignatureId,
                        Category: file.Category,
                        SizeBytes: actualSourceBytes,
                        LastWriteUtc: currentLastWriteUtc,
                        Sha256: sha256Hex,
                        UsedVss: usedVss,
                        RepathEligible: file.RepathEligible,
                        SourceInstanceId: file.SourceInstanceId ?? options.SourceContext?.ContextId));

                    processedUncompressedBytes += actualSourceBytes;
                    processedFiles++;

                    ReportFileProgress(progress, "Backing Up", file.TokenizedDestination,
                        processedFiles, totalFiles, processedUncompressedBytes, totalBytes, stopwatch.Elapsed, vssCount, skippedLockedCount, vssAudit);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (IOException ioEx) when (DiskSpacePreflightService.IsDiskFullException(ioEx))
                {
                    var root = Path.GetPathRoot(snapshotDir) ?? snapshotDir;
                    var fatalEntry = new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Error,
                        "DiskFull",
                        $"Backup aborted immediately: destination drive '{root}' ran out of disk space ({ioEx.Message}).",
                        snapshotDir);
                    auditLog.Add(fatalEntry);
                    ReportFileProgress(progress, "Disk Full — Aborting", file.TokenizedDestination,
                        processedFiles, totalFiles, processedUncompressedBytes, totalBytes, stopwatch.Elapsed, vssCount, skippedLockedCount, fatalEntry);
                    throw new IOException(
                        $"Destination drive '{root}' ran out of disk space while backing up '{file.TokenizedDestination}'. Free up space or choose a different backup drive.",
                        ioEx);
                }
                catch (Exception ex)
                {
                    skippedLockedCount++;
                    processedFiles++;
                    var warn = new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Warning,
                        "Skipped",
                        $"Skipped '{file.TokenizedDestination}': {ex.Message}",
                        file.SourceAbsolutePath);
                    auditLog.Add(warn);

                    // Cap live UI warning broadcasts to prevent UI thread flooding during mass access errors
                    var uiWarn = skippedLockedCount <= 100 ? warn : null;
                    ReportFileProgress(progress, "Backing Up", file.TokenizedDestination,
                        processedFiles, totalFiles, processedUncompressedBytes, totalBytes, stopwatch.Elapsed, vssCount, skippedLockedCount, uiWarn);
                }
            }
        }

        // Merge preserved files & registry keys from existing snapshot when in MergeKeepLatest mode
        if (options.SnapshotMode == SnapshotMode.MergeKeepLatest && existingInPlaceManifest is not null)
        {
            var writtenDestSet = manifestFiles
                .Select(f => f.TokenizedDestination)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var preservedCount = 0;
            foreach (var oldFile in existingInPlaceManifest.Files)
            {
                if (!writtenDestSet.Contains(oldFile.TokenizedDestination))
                {
                    var oldArchivePath = Path.Combine(snapshotDir, oldFile.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(oldArchivePath))
                    {
                        manifestFiles.Add(oldFile);
                        writtenDestSet.Add(oldFile.TokenizedDestination);
                        preservedCount++;
                    }
                }
            }

            if (preservedCount > 0)
            {
                LogAudit(AuditSeverity.Info, "Merge", $"Preserved {preservedCount} existing file(s) from the previous backup while keeping only the latest copy of updated files.");
            }
        }

        // Clean up stale payload files if updating an existing snapshot folder in-place (never prune in MergeKeepLatest)
        if (options.SnapshotMode == SnapshotMode.IncrementalUpdateExisting)
        {
            PruneStalePayloadFiles(snapshotDir, manifestFiles);
        }

        // Export HKCU Registry Keys
        var exportedRegistryKeys = new List<ManifestRegistryKey>();
        if (options.IncludeRegistry && allRegistryTargets.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogAudit(AuditSeverity.Info, "Registry", $"Exporting {allRegistryTargets.Count} HKCU registry subtree(s)...");
            exportedRegistryKeys = _registryService.ExportKeyTrees(allRegistryTargets);

            if (exportedRegistryKeys.Count > 0)
            {
                var regFilePath = Path.Combine(snapshotDir, "registry", "hkcu_export.reg");
                RegistryExportImportService.WriteRegBackupFile(regFilePath, exportedRegistryKeys);
                LogAudit(AuditSeverity.Success, "Registry", $"Exported {exportedRegistryKeys.Count} registry key(s) to manifest and registry/hkcu_export.reg.");
            }
        }

        if (options.SnapshotMode == SnapshotMode.MergeKeepLatest && existingInPlaceManifest is { RegistryKeys.Count: > 0 })
        {
            var regMap = existingInPlaceManifest.RegistryKeys.ToDictionary(r => r.KeyPath, StringComparer.OrdinalIgnoreCase);
            foreach (var freshKey in exportedRegistryKeys)
            {
                regMap[freshKey.KeyPath] = freshKey;
            }
            exportedRegistryKeys = regMap.Values.ToList();
        }

        // Export Installed Software Inventory (only for active Windows OS; skip on offline/secondary drives)
        string? installedAppsRelPath = null;
        if (options.ExportInstalledApps && isActiveOs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogAudit(AuditSeverity.Info, "Inventory", "Capturing installed software inventory (winget / scoop / choco / Win32 apps)...");
            var inventory = await _inventoryService.CaptureInventoryAsync(cancellationToken);
            installedAppsRelPath = "installed_apps.json";
            var inventoryFullPath = Path.Combine(snapshotDir, installedAppsRelPath);
            var invJson = JsonSerializer.Serialize(inventory, BackupManifest.JsonOptions);
            await WriteAllTextAtomicAsync(inventoryFullPath, invJson, cancellationToken);
            LogAudit(AuditSeverity.Success, "Inventory", $"Exported {inventory.Packages.Count} package(s) and {inventory.StandaloneApps.Count} Win32 app(s) to installed_apps.json.");
        }

        // Write manifest.json (preserve previous manifest as manifest.prev.json if updating in-place)
        var manifestPath = Path.Combine(snapshotDir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            File.Copy(manifestPath, Path.Combine(snapshotDir, "manifest.prev.json"), overwrite: true);
        }

        var sourceTokens = options.SourceContext is not null
            ? new Dictionary<string, string>(options.SourceContext.EffectiveTokens, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(_tokenizer.Tokens, StringComparer.OrdinalIgnoreCase);

        var sourceMachine = new SourceMachineInfo(
            MachineName: Environment.MachineName,
            UserName: options.SourceContext?.UserName ?? Environment.UserName,
            OsVersion: Environment.OSVersion.VersionString,
            Tokens: sourceTokens,
            InstanceId: options.SourceContext?.ContextId,
            InstanceLabel: options.SourceContext?.DriveLabel,
            DriveRoot: options.SourceContext?.DriveRoot ?? Path.GetPathRoot(Environment.SystemDirectory),
            IsActiveWindows: isActiveOs);

        var manifest = new BackupManifest(
            SchemaVersion: BackupManifest.CurrentSchemaVersion,
            SnapshotId: snapshotId,
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMachine: sourceMachine,
            Compression: compressionModeStr,
            InstalledAppsFile: installedAppsRelPath,
            Files: manifestFiles,
            RegistryKeys: exportedRegistryKeys);

        var manifestJson = JsonSerializer.Serialize(manifest, BackupManifest.JsonOptions);
        await WriteAllTextAtomicAsync(manifestPath, manifestJson, cancellationToken);

        // Post-backup Integrity Verification
        var verificationPassed = true;
        if (options.VerifyIntegrityAfterBackup)
        {
            LogAudit(AuditSeverity.Info, "Verify", $"Verifying integrity of {manifest.Files.Count} archived file(s)...");
            verificationPassed = await VerifySnapshotAsync(
                snapshotDir,
                manifest,
                auditLog,
                cancellationToken,
                onProgress: (verifiedCount, totalCount) =>
                {
                    ReportFileProgress(
                        progress,
                        "Verifying SHA-256 Integrity",
                        $"{verifiedCount:N0} / {totalCount:N0} files verified",
                        verifiedCount,
                        totalCount,
                        processedUncompressedBytes,
                        totalBytes,
                        stopwatch.Elapsed,
                        vssCount,
                        skippedLockedCount,
                        null);
                });
        }

        stopwatch.Stop();
        var finalMessage = verificationPassed
            ? $"Backup complete in {stopwatch.Elapsed.TotalSeconds:F1}s: {manifestFiles.Count} files ({reusedCount} reused incrementally, {vssCount} via VSS, {skippedLockedCount} skipped), {exportedRegistryKeys.Count} registry keys."
            : "Backup finished with integrity verification warnings. Check the audit log.";

        LogAudit(verificationPassed ? AuditSeverity.Success : AuditSeverity.Warning, "Complete", finalMessage, snapshotDir);
        await WriteAuditReportAsync(Path.Combine(snapshotDir, "backup_report.log"), auditLog, cancellationToken);

        return new BackupSummary(
            Succeeded: verificationPassed,
            SnapshotDirectory: snapshotDir,
            ManifestPath: manifestPath,
            TotalFilesBackedUp: manifestFiles.Count,
            ReusedIncrementalFiles: reusedCount,
            VssFilesRead: vssCount,
            SkippedLockedFiles: skippedLockedCount,
            RegistryKeysExported: exportedRegistryKeys.Count,
            TotalUncompressedBytes: processedUncompressedBytes,
            TotalWrittenArchiveBytes: writtenArchiveBytes,
            Elapsed: stopwatch.Elapsed,
            AuditLog: auditLog);
    }

    public static Task<bool> VerifySnapshotAsync(
        string snapshotDirectory,
        BackupManifest manifest,
        List<AuditLogEntry>? auditLog = null,
        CancellationToken cancellationToken = default,
        Action<int, int>? onProgress = null)
    {
        return Task.Run(
            () => VerifySnapshotInternalAsync(snapshotDirectory, manifest, auditLog, onProgress, cancellationToken),
            cancellationToken);
    }

    private static async Task<bool> VerifySnapshotInternalAsync(
        string snapshotDirectory,
        BackupManifest manifest,
        List<AuditLogEntry>? auditLog,
        Action<int, int>? onProgress,
        CancellationToken cancellationToken)
    {
        var isZstd = string.Equals(manifest.Compression, "zstd", StringComparison.OrdinalIgnoreCase);
        var total = manifest.Files.Count;
        var verified = 0;
        var failures = 0;
        var errorEntries = new System.Collections.Concurrent.ConcurrentBag<AuditLogEntry>();

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(manifest.Files, parallelOptions, async (file, ct) =>
        {
            var archivePath = Path.Combine(snapshotDirectory, file.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(archivePath))
            {
                Interlocked.Increment(ref failures);
                errorEntries.Add(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Error, "Verify", $"Missing archive payload: {file.RelativeArchivePath}", archivePath));
            }
            else
            {
                try
                {
                    await using var raw = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan | FileOptions.Asynchronous);
                    Stream readStream = isZstd ? new DecompressionStream(raw) : raw;
                    await using (readStream)
                    {
                        var hashBytes = await SHA256.HashDataAsync(readStream, ct).ConfigureAwait(false);
                        var actualHex = Convert.ToHexStringLower(hashBytes);
                        if (!string.Equals(actualHex, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Increment(ref failures);
                            errorEntries.Add(new AuditLogEntry(
                                DateTimeOffset.UtcNow,
                                AuditSeverity.Error,
                                "Verify",
                                $"SHA-256 mismatch for {file.RelativeArchivePath} (expected {file.Sha256}, got {actualHex}).",
                                archivePath));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref failures);
                    errorEntries.Add(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Error, "Verify", $"Corrupt archive payload {file.RelativeArchivePath}: {ex.Message}", archivePath));
                }
            }

            var current = Interlocked.Increment(ref verified);
            if (onProgress is not null && (current % 100 == 0 || current == total))
            {
                onProgress(current, total);
            }
        }).ConfigureAwait(false);

        if (auditLog is not null)
        {
            foreach (var err in errorEntries)
            {
                auditLog.Add(err);
            }
        }

        var allValid = failures == 0;
        if (allValid)
        {
            auditLog?.Add(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Verify", $"Verified SHA-256 checksums for all {manifest.Files.Count} archived file(s)."));
        }

        return allValid;
    }

    internal static async Task WriteAuditReportAsync(string reportPath, IReadOnlyList<AuditLogEntry> entries, CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# WinState Migrator Audit Report — {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(new string('=', 80));
        foreach (var e in entries)
        {
            sb.AppendFormat("[{0:HH:mm:ss}] [{1,-8}] [{2,-10}] {3}", e.Timestamp.ToLocalTime(), e.Severity, e.Stage, e.Message);
            if (!string.IsNullOrWhiteSpace(e.TargetPath))
            {
                sb.Append(" | ").Append(e.TargetPath);
            }
            sb.AppendLine();
        }

        await WriteAllTextAtomicAsync(reportPath, sb.ToString(), cancellationToken);
    }

    internal static void WriteBackupRootMarkerSafe(string directoryPath)
    {
        try
        {
            var markerPath = Path.Combine(directoryPath, BackupRootMarkerFileName);
            if (!File.Exists(markerPath))
            {
                File.WriteAllText(markerPath, "WAOM Backup Snapshot Directory — ignored automatically by scanners.\n", Encoding.UTF8);
                try { File.SetAttributes(markerPath, FileAttributes.Hidden); } catch { }
            }
        }
        catch
        {
            // Best-effort marker
        }
    }

    internal static bool IsBackupRootDirectory(string directoryPath)
    {
        try
        {
            return File.Exists(Path.Combine(directoryPath, BackupRootMarkerFileName)) ||
                   (File.Exists(Path.Combine(directoryPath, "manifest.json")) &&
                    Directory.Exists(Path.Combine(directoryPath, "payload")));
        }
        catch
        {
            return false;
        }
    }

    internal static async Task WriteAllTextAtomicAsync(string targetPath, string content, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        var moved = false;
        try
        {
            await File.WriteAllTextAsync(tempPath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static string ResolveSnapshotDirectory(string destinationPath, SnapshotMode mode, string snapshotId)
    {
        var normalized = PathTokenizer.NormalizePath(destinationPath);
        if (mode is SnapshotMode.IncrementalUpdateExisting or SnapshotMode.MergeKeepLatest)
        {
            return normalized;
        }

        return Path.Combine(normalized, snapshotId);
    }

    private static Dictionary<string, ManifestFileEntry> LoadReusableEntries(
        string destinationRoot,
        string targetSnapshotDir,
        string compressionMode,
        out string? reusableSnapshotDir)
    {
        reusableSnapshotDir = null;
        var map = new Dictionary<string, ManifestFileEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Check in-place manifest.json first
        var inPlaceManifest = Path.Combine(targetSnapshotDir, "manifest.json");
        if (TryLoadCompatibleManifest(inPlaceManifest, compressionMode, out var loaded))
        {
            reusableSnapshotDir = targetSnapshotDir;
            foreach (var f in loaded.Files)
            {
                map[f.TokenizedDestination] = f;
            }
            return map;
        }

        // 2. Otherwise check latest sibling snapshot directory under destinationRoot
        if (Directory.Exists(destinationRoot))
        {
            try
            {
                var latestSibling = Directory.EnumerateDirectories(destinationRoot)
                    .Where(d => !string.Equals(PathTokenizer.NormalizePath(d), targetSnapshotDir, StringComparison.OrdinalIgnoreCase))
                    .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
                    .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (latestSibling is not null &&
                    TryLoadCompatibleManifest(Path.Combine(latestSibling, "manifest.json"), compressionMode, out var siblingManifest))
                {
                    reusableSnapshotDir = latestSibling;
                    foreach (var f in siblingManifest.Files)
                    {
                        map[f.TokenizedDestination] = f;
                    }
                }
            }
            catch
            {
                // Ignore sibling scan error
            }
        }

        return map;
    }

    private static bool TryLoadCompatibleManifest(string manifestPath, string expectedCompression, out BackupManifest manifest)
    {
        manifest = default!;
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            var raw = File.ReadAllText(manifestPath);
            var parsed = JsonSerializer.Deserialize<BackupManifest>(raw, BackupManifest.JsonOptions);
            if (parsed is not null && string.Equals(parsed.Compression, expectedCompression, StringComparison.OrdinalIgnoreCase))
            {
                manifest = parsed;
                return true;
            }
        }
        catch
        {
            // Ignore unreadable manifest
        }

        return false;
    }

    private static void PruneStalePayloadFiles(string snapshotDir, IReadOnlyList<ManifestFileEntry> activeFiles)
    {
        var payloadDir = Path.Combine(snapshotDir, "payload");
        if (!Directory.Exists(payloadDir))
        {
            return;
        }

        var expectedPaths = new HashSet<string>(
            activeFiles.Select(f => PathTokenizer.NormalizePath(Path.Combine(snapshotDir, f.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar)))),
            StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var existingFile in Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories))
            {
                var norm = PathTokenizer.NormalizePath(existingFile);
                if (!expectedPaths.Contains(norm))
                {
                    try
                    {
                        File.Delete(norm);
                    }
                    catch
                    {
                        // Ignore deletion error
                    }
                }
            }
        }
        catch
        {
            // Ignore prune failure
        }
    }

    private static async Task<(long ActualBytes, string Sha256Hex)> CopyAndHashToArchiveAsync(
        Stream sourceStream,
        string destArchiveFullPath,
        bool useZstd,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destArchiveFullPath)!);
        var tempOutPath = destArchiveFullPath + ".part";
        var moved = false;

        try
        {
            long actualSourceBytes;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var rawOutStream = new FileStream(tempOutPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                if (useZstd)
                {
                    await using var zstdStream = new CompressionStream(rawOutStream, level: 3, leaveOpen: true);
                    actualSourceBytes = await PumpAndHashAsync(sourceStream, zstdStream, hasher, cancellationToken);
                }
                else
                {
                    actualSourceBytes = await PumpAndHashAsync(sourceStream, rawOutStream, hasher, cancellationToken);
                }
            }

            File.Move(tempOutPath, destArchiveFullPath, overwrite: true);
            moved = true;
            return (actualSourceBytes, Convert.ToHexStringLower(hasher.GetHashAndReset()));
        }
        finally
        {
            if (!moved && File.Exists(tempOutPath))
            {
                try { File.Delete(tempOutPath); } catch { /* ignore cleanup error */ }
            }
        }
    }

    private static List<DiscoveredFileEntry> ResolveSameRunDestinationCollisions(
        List<DiscoveredFileEntry> files,
        MergeDuplicatePolicy policy)
    {
        var byDest = new Dictionary<string, DiscoveredFileEntry>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DiscoveredFileEntry>(files.Count);

        foreach (var file in files)
        {
            if (!byDest.TryGetValue(file.TokenizedDestination, out var existing))
            {
                byDest[file.TokenizedDestination] = file;
                continue;
            }

            if (policy == MergeDuplicatePolicy.KeepLatestOnly)
            {
                if (file.LastWriteUtc > existing.LastWriteUtc)
                {
                    byDest[file.TokenizedDestination] = file;
                }
            }
            else
            {
                var (newer, older) = file.LastWriteUtc >= existing.LastWriteUtc
                    ? (file, existing)
                    : (existing, file);
                byDest[file.TokenizedDestination] = newer;

                var tag = BackupManagerService.SanitizeCollisionTag(
                    older.SourceInstanceId ?? Path.GetPathRoot(older.SourceAbsolutePath)?.TrimEnd('\\', ':') ?? "other");
                var candidate = BackupManagerService.AppendFilenameSuffix(older.TokenizedDestination, $" (from {tag})");
                var counter = 2;
                while (byDest.ContainsKey(candidate))
                {
                    candidate = BackupManagerService.AppendFilenameSuffix(older.TokenizedDestination, $" (from {tag}_{counter++})");
                }

                byDest[candidate] = older with
                {
                    TokenizedDestination = candidate,
                    RelativeArchivePath = PathTokenizer.ToArchiveRelativePath(candidate, zstdCompressed: false)
                };
            }
        }

        result.AddRange(byDest.Values);
        return result;
    }

    private static async Task<long> PumpAndHashAsync(
        Stream source,
        Stream destination,
        IncrementalHash hasher,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        long total = 0;
        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            hasher.AppendData(buffer, 0, bytesRead);
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            total += bytesRead;
        }

        return total;
    }

    private static void ReportFileProgress(
        IProgress<OperationProgress>? progress,
        string phase,
        string currentItem,
        int processedFiles,
        int totalFiles,
        long processedBytes,
        long totalBytes,
        TimeSpan elapsed,
        int vssFilesRead,
        int skippedLockedFiles,
        AuditLogEntry? logEntry)
    {
        var secs = Math.Max(elapsed.TotalSeconds, 0.05);
        var mbPerSec = (processedBytes / (1024.0 * 1024.0)) / secs;

        progress?.Report(new OperationProgress(
            Phase: phase,
            CurrentItem: currentItem,
            ProcessedFiles: processedFiles,
            TotalFiles: totalFiles,
            ProcessedBytes: processedBytes,
            TotalBytes: totalBytes,
            ThroughputMegabytesPerSec: mbPerSec,
            VssFilesRead: vssFilesRead,
            SkippedLockedFiles: skippedLockedFiles,
            LatestLog: logEntry));
    }
}
