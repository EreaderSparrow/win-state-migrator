using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;
using ZstdSharp;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Reinstall-aware restore engine: loads snapshots, detects installed vs. not-yet-installed target apps,
/// computes zero-side-effect Dry-Run diffs, verifies SHA-256 before writing, enforces Config-Only Overlay
/// and conflict resolution modes, rewrites embedded paths in configs and HKCU registry values, and exports restore_report.log.
/// </summary>
public sealed class SmartRestoreEngine
{
    private readonly RegistryExportImportService _registryService;

    public SmartRestoreEngine(RegistryExportImportService? registryService = null)
    {
        _registryService = registryService ?? new RegistryExportImportService();
    }

    public static async Task<(string SnapshotDir, BackupManifest Manifest)> LoadSnapshotAsync(
        string snapshotDirOrManifestPath,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = Directory.Exists(snapshotDirOrManifestPath)
            ? Path.Combine(snapshotDirOrManifestPath, "manifest.json")
            : snapshotDirOrManifestPath;

        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Backup manifest was not found at '{manifestPath}'.", manifestPath);
        }

        var snapshotDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        await using var stream = File.OpenRead(manifestPath);
        var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, BackupManifest.JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Failed to parse manifest at '{manifestPath}'.");

        return (snapshotDir, manifest);
    }

    public static async Task<InstalledAppsInventory?> TryLoadInstalledAppsAsync(
        string snapshotDirectory,
        BackupManifest manifest,
        CancellationToken cancellationToken = default)
    {
        var rel = string.IsNullOrWhiteSpace(manifest.InstalledAppsFile) ? "installed_apps.json" : manifest.InstalledAppsFile;
        var full = Path.Combine(snapshotDirectory, rel);
        if (!File.Exists(full))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(full);
            return await JsonSerializer.DeserializeAsync<InstalledAppsInventory>(stream, BackupManifest.JsonOptions, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, string>> BuildSourceTokenSets(BackupManifest manifest)
    {
        var sets = new List<IReadOnlyDictionary<string, string>> { manifest.SourceMachine.Tokens };
        if (manifest.MergedSources is { Count: > 0 })
        {
            foreach (var src in manifest.MergedSources)
            {
                if (src.Tokens is { Count: > 0 })
                {
                    sets.Add(src.Tokens);
                }
            }
        }
        return sets;
    }

    public static string GetItemGroupKey(string? signatureId, string category) =>
        !string.IsNullOrWhiteSpace(signatureId) ? $"sig:{signatureId}" : $"cat:{category}";

    private static string FormatFallbackDisplayName(string? signatureId, string category)
    {
        if (string.IsNullOrWhiteSpace(signatureId))
        {
            return category;
        }

        // Convert dynamic heuristic IDs (e.g. "gamesave:my-games:elden-ring") into readable labels
        var trimmed = signatureId;
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon >= 0 && lastColon + 1 < trimmed.Length)
        {
            trimmed = trimmed[(lastColon + 1)..];
        }

        return trimmed.Replace('-', ' ').Replace('_', ' ');
    }

    public IReadOnlyList<SnapshotGroupInfo> InspectSnapshotGroups(
        BackupManifest manifest,
        SignatureDatabase? signatureDb = null,
        IDictionary<string, string>? customTargetTokens = null)
    {
        signatureDb ??= SignatureDatabaseLoader.Load();
        var sigById = signatureDb.Signatures.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var targetTokenizer = new PathTokenizer(customTargetTokens);

        var groups = new Dictionary<string, (
            string DisplayName,
            string Category,
            string? SignatureId,
            List<ManifestFileEntry> Files,
            List<ManifestRegistryKey> RegKeys)>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in manifest.Files)
        {
            var normalizedCat = CategoryMapper.Normalize(file.Category, file.TokenizedDestination);
            var key = GetItemGroupKey(file.SignatureId, normalizedCat);
            if (!groups.TryGetValue(key, out var g))
            {
                var displayName = file.SignatureId is not null && sigById.TryGetValue(file.SignatureId, out var sig)
                    ? sig.Name
                    : FormatFallbackDisplayName(file.SignatureId, normalizedCat);
                g = (displayName, normalizedCat, file.SignatureId, [], []);
                groups[key] = g;
            }

            g.Files.Add(file);
        }

        foreach (var reg in manifest.RegistryKeys)
        {
            var category = reg.SignatureId is not null && sigById.TryGetValue(reg.SignatureId, out var sig)
                ? CategoryMapper.Normalize(sig.Category)
                : CategoryMapper.Software;
            var key = GetItemGroupKey(reg.SignatureId, category);
            if (!groups.TryGetValue(key, out var g))
            {
                var displayName = reg.SignatureId is not null && sigById.TryGetValue(reg.SignatureId, out var regSig)
                    ? regSig.Name
                    : category;
                g = (displayName, category, reg.SignatureId, [], []);
                groups[key] = g;
            }

            g.RegKeys.Add(reg);
        }

        var output = new List<SnapshotGroupInfo>(groups.Count);
        foreach (var (groupKey, g) in groups)
        {
            var status = DetectTargetInstallStatus(g.SignatureId, g.Category, g.Files, g.RegKeys, sigById, targetTokenizer);
            var sampleDest = g.Files.Count > 0
                ? targetTokenizer.Detokenize(g.Files[0].TokenizedDestination)
                : g.RegKeys.FirstOrDefault()?.KeyPath ?? string.Empty;

            output.Add(new SnapshotGroupInfo(
                GroupKey: groupKey,
                DisplayName: g.DisplayName,
                Category: g.Category,
                SignatureId: g.SignatureId,
                InstallStatus: status,
                SampleDestinationPath: sampleDest,
                FileCount: g.Files.Count,
                RegistryKeyCount: g.RegKeys.Count,
                TotalBytes: g.Files.Sum(f => f.SizeBytes)));
        }

        return output
            .OrderBy(g => g.Category, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(g => g.InstallStatus == TargetInstallStatus.Installed)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public DryRunPlan BuildDryRunPlan(
        BackupManifest manifest,
        RestoreOptions options,
        SignatureDatabase? signatureDb = null)
    {
        signatureDb ??= SignatureDatabaseLoader.Load();
        var sigById = signatureDb.Signatures.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var filterEngine = new GlobFilterEngine(signatureDb.GlobalIgnore);
        var targetTokenizer = new PathTokenizer(options.CustomTargetTokens);
        var allSourceTokenSets = BuildSourceTokenSets(manifest);
        var repather = options.EnableFileRepathing
            ? new ContentRepather(allSourceTokenSets, targetTokenizer.Tokens)
            : null;

        var fileActions = new List<DryRunFileItem>();
        foreach (var file in manifest.Files)
        {
            var normalizedCat = CategoryMapper.Normalize(file.Category, file.TokenizedDestination);
            if (options.SelectedCategories is not null &&
                !options.SelectedCategories.Contains(file.Category) &&
                !options.SelectedCategories.Contains(normalizedCat))
            {
                continue;
            }

            var groupKey = GetItemGroupKey(file.SignatureId, normalizedCat);
            if (options.SelectedItemKeys is not null &&
                !options.SelectedItemKeys.Contains(groupKey) &&
                !options.SelectedItemKeys.Contains(GetItemGroupKey(file.SignatureId, file.Category)))
            {
                continue;
            }

            var resolvedDest = targetTokenizer.Detokenize(file.TokenizedDestination);
            var archiveFull = Path.Combine(options.SnapshotDirectory, file.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(archiveFull))
            {
                fileActions.Add(new DryRunFileItem(
                    file, resolvedDest, DryRunActionKind.SkippedMissingArchivePayload, false,
                    "Archive payload file is missing from snapshot."));
                continue;
            }

            if (options.ConfigOnlyOverlay && filterEngine.IsBinaryExtension(resolvedDest))
            {
                fileActions.Add(new DryRunFileItem(
                    file, resolvedDest, DryRunActionKind.SkippedBinaryOverlay, false,
                    "Config-Only Overlay skipped executable/library binary."));
                continue;
            }

            var conflictMode = ResolveConflictMode(file.Category, options);
            var willRepath = file.RepathEligible && repather is { HasMappings: true };

            if (!File.Exists(resolvedDest))
            {
                fileActions.Add(new DryRunFileItem(
                    file, resolvedDest, DryRunActionKind.CreateNew, willRepath,
                    willRepath ? "New file (will rewrite legacy paths)" : "New file"));
                continue;
            }

            switch (conflictMode)
            {
                case ConflictResolutionMode.SkipIfExists:
                    fileActions.Add(new DryRunFileItem(
                        file, resolvedDest, DryRunActionKind.SkippedAlreadyExists, false,
                        "Destination exists (Skip if Exists policy)."));
                    break;

                case ConflictResolutionMode.KeepNewer:
                {
                    var existingMtime = new DateTimeOffset(File.GetLastWriteTimeUtc(resolvedDest), TimeSpan.Zero);
                    if (existingMtime >= file.LastWriteUtc.AddSeconds(-1))
                    {
                        fileActions.Add(new DryRunFileItem(
                            file, resolvedDest, DryRunActionKind.SkippedKeepNewer, false,
                            $"Destination is newer or equal ({existingMtime:yyyy-MM-dd HH:mm} UTC >= {file.LastWriteUtc:yyyy-MM-dd HH:mm} UTC)."));
                    }
                    else
                    {
                        fileActions.Add(new DryRunFileItem(
                            file, resolvedDest, DryRunActionKind.OverwriteExisting, willRepath,
                            "Snapshot version is newer than existing file."));
                    }
                    break;
                }

                case ConflictResolutionMode.BackupExistingToBak:
                    fileActions.Add(new DryRunFileItem(
                        file, resolvedDest, DryRunActionKind.BackupToBakAndOverwrite, willRepath,
                        "Existing file will be backed up to .bak before restoring."));
                    break;

                default:
                    fileActions.Add(new DryRunFileItem(
                        file, resolvedDest, DryRunActionKind.OverwriteExisting, willRepath,
                        "Overwrite Existing policy."));
                    break;
            }
        }

        var selectedRegKeys = new List<ManifestRegistryKey>();
        if (options.IncludeRegistry)
        {
            foreach (var reg in manifest.RegistryKeys)
            {
                var category = reg.SignatureId is not null && sigById.TryGetValue(reg.SignatureId, out var sig)
                    ? CategoryMapper.Normalize(sig.Category)
                    : CategoryMapper.Software;
                if (options.SelectedCategories is not null && !options.SelectedCategories.Contains(category))
                {
                    continue;
                }

                var groupKey = GetItemGroupKey(reg.SignatureId, category);
                if (options.SelectedItemKeys is null || options.SelectedItemKeys.Contains(groupKey))
                {
                    selectedRegKeys.Add(reg);
                }
            }
        }

        var regRepather = new ContentRepather(allSourceTokenSets, targetTokenizer.Tokens);
        var regActions = options.IncludeRegistry
            ? _registryService.PreviewImport(selectedRegKeys, regRepather, options.GlobalConflictMode)
            : [];

        return new DryRunPlan(
            SnapshotDirectory: options.SnapshotDirectory,
            Manifest: manifest,
            ResolvedTargetTokens: targetTokenizer.Tokens,
            FileActions: fileActions,
            RegistryActions: regActions);
    }

    public async Task<RestoreSummary> ExecuteRestoreAsync(
        BackupManifest manifest,
        RestoreOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(
            () => ExecuteRestoreInternalAsync(manifest, options, progress, cancellationToken),
            cancellationToken);
    }

    private async Task<RestoreSummary> ExecuteRestoreInternalAsync(
        BackupManifest manifest,
        RestoreOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var auditLog = new List<AuditLogEntry>();
        var signatureDb = SignatureDatabaseLoader.Load();
        var sigById = signatureDb.Signatures.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        var plan = BuildDryRunPlan(manifest, options, signatureDb);
        var targetTokenizer = new PathTokenizer(options.CustomTargetTokens);
        var repather = new ContentRepather(BuildSourceTokenSets(manifest), targetTokenizer.Tokens);
        var isZstd = string.Equals(manifest.Compression, "zstd", StringComparison.OrdinalIgnoreCase);

        var totalFiles = plan.FileActions.Count;
        var totalBytes = plan.TotalBytesToWrite;
        var processedFiles = 0;
        long bytesRestored = 0;
        var filesRestored = 0;
        var filesBackedUpToBak = 0;
        var filesRepathed = 0;
        var filesSkipped = 0;
        var hadErrors = false;

        auditLog.Add(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Info,
            "Restore",
            $"Starting Smart Restore from '{options.SnapshotDirectory}' ({plan.FilesToWrite} file(s) to write, {plan.FilesSkipped} skipped, {plan.RegistryKeysToModify} registry key(s))."));

        foreach (var item in plan.FileActions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (item.Action is not (DryRunActionKind.CreateNew
                or DryRunActionKind.OverwriteExisting
                or DryRunActionKind.BackupToBakAndOverwrite))
            {
                filesSkipped++;
                processedFiles++;
                continue;
            }

            var archivePath = Path.Combine(options.SnapshotDirectory, item.Entry.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
            var destPath = item.ResolvedDestinationPath;
            var destDir = Path.GetDirectoryName(destPath);

            try
            {
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                var stagingPath = destPath + $".wsm_{Guid.NewGuid():N}.tmp";
                var wasRepathed = false;

                try
                {
                    if (item.WillRepathContent && item.Entry.SizeBytes <= ContentRepather.MaxTextConfigBytes)
                    {
                        var payloadBytes = await ReadAndVerifyPayloadBytesAsync(archivePath, isZstd, item.Entry.Sha256, cancellationToken);
                        var (outputBytes, changed) = repather.TryRewriteConfigBytes(payloadBytes);
                        wasRepathed = changed;
                        await File.WriteAllBytesAsync(stagingPath, outputBytes, cancellationToken);
                    }
                    else
                    {
                        await StreamAndVerifyToStagingFileAsync(archivePath, stagingPath, isZstd, item.Entry.Sha256, cancellationToken);
                    }

                    if (File.Exists(destPath))
                    {
                        if (item.Action == DryRunActionKind.BackupToBakAndOverwrite)
                        {
                            var bakPath = BuildNonClobberingBackupPath(destPath);
                            File.Copy(destPath, bakPath, overwrite: false);
                            filesBackedUpToBak++;
                        }

                        ClearReadOnlyAttributeSafe(destPath);
                    }

                    File.Move(stagingPath, destPath, overwrite: true);

                    if (!wasRepathed)
                    {
                        File.SetLastWriteTimeUtc(destPath, item.Entry.LastWriteUtc.UtcDateTime);
                    }
                }
                finally
                {
                    if (File.Exists(stagingPath))
                    {
                        try { File.Delete(stagingPath); } catch { /* ignore */ }
                    }
                }

                filesRestored++;
                bytesRestored += item.Entry.SizeBytes;
                processedFiles++;

                AuditLogEntry? logEvent = null;
                if (wasRepathed)
                {
                    filesRepathed++;
                    logEvent = new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Repathed,
                        "Re-path",
                        $"Restored & rewrote paths in {item.Entry.TokenizedDestination}",
                        destPath);
                    auditLog.Add(logEvent);
                }

                var secs = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.05);
                progress?.Report(new OperationProgress(
                    Phase: "Restoring Files",
                    CurrentItem: destPath,
                    ProcessedFiles: processedFiles,
                    TotalFiles: totalFiles,
                    ProcessedBytes: bytesRestored,
                    TotalBytes: totalBytes,
                    ThroughputMegabytesPerSec: (bytesRestored / (1024.0 * 1024.0)) / secs,
                    VssFilesRead: 0,
                    SkippedLockedFiles: 0,
                    LatestLog: logEvent));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException ioEx) when (DiskSpacePreflightService.IsDiskFullException(ioEx))
            {
                var root = Path.GetPathRoot(destPath) ?? destPath;
                throw new IOException(
                    $"Restore aborted immediately: target drive '{root}' ran out of disk space while restoring '{destPath}'.",
                    ioEx);
            }
            catch (Exception ex)
            {
                hadErrors = true;
                filesSkipped++;
                processedFiles++;

                var lockHint = string.Empty;
                if (ex is IOException or UnauthorizedAccessException && File.Exists(destPath))
                {
                    try
                    {
                        var lockers = FileManagementService.DetectLockingProcesses([destPath]);
                        if (lockers.Count > 0)
                        {
                            var summary = string.Join(", ", lockers.Take(4).Select(l => $"{l.ApplicationName} (PID {l.ProcessId})"));
                            lockHint = $" — Locked by: {summary}. Close the app and retry.";
                        }
                    }
                    catch
                    {
                        // Ignore Restart Manager lookup failure
                    }
                }

                var err = new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Error,
                    "Restore",
                    $"Failed restoring '{destPath}': {ex.Message}{lockHint}",
                    destPath);
                auditLog.Add(err);
                progress?.Report(new OperationProgress(
                    Phase: "Restoring Files",
                    CurrentItem: destPath,
                    ProcessedFiles: processedFiles,
                    TotalFiles: totalFiles,
                    ProcessedBytes: bytesRestored,
                    TotalBytes: totalBytes,
                    ThroughputMegabytesPerSec: 0,
                    VssFilesRead: 0,
                    SkippedLockedFiles: 0,
                    LatestLog: err));
            }
        }

        var regKeysRestored = 0;
        var regValuesRepathed = 0;
        if (options.IncludeRegistry && manifest.RegistryKeys.Count > 0)
        {
            var selectedReg = manifest.RegistryKeys
                .Where(r =>
                {
                    var category = r.SignatureId is not null && sigById.TryGetValue(r.SignatureId, out var sig)
                        ? CategoryMapper.Normalize(sig.Category)
                        : CategoryMapper.Software;
                    if (options.SelectedCategories is not null && !options.SelectedCategories.Contains(category))
                    {
                        return false;
                    }
                    var groupKey = GetItemGroupKey(r.SignatureId, category);
                    return options.SelectedItemKeys is null || options.SelectedItemKeys.Contains(groupKey);
                })
                .ToList();

            if (selectedReg.Count > 0)
            {
                (regKeysRestored, regValuesRepathed) = _registryService.ImportKeys(
                    selectedReg,
                    options.EnableFileRepathing ? repather : null,
                    entry => auditLog.Add(entry),
                    options.GlobalConflictMode);
            }
        }

        stopwatch.Stop();
        var summaryMsg = $"Restore completed in {stopwatch.Elapsed.TotalSeconds:F1}s: {filesRestored} file(s) restored ({filesRepathed} re-pathed, {filesBackedUpToBak} .bak backups, {filesSkipped} skipped), {regKeysRestored} registry key(s) imported.";
        var finalLog = new AuditLogEntry(
            DateTimeOffset.UtcNow,
            hadErrors ? AuditSeverity.Warning : AuditSeverity.Success,
            "Complete",
            summaryMsg,
            options.SnapshotDirectory);
        auditLog.Add(finalLog);

        var reportPath = await WriteRestoreReportSafeAsync(options.SnapshotDirectory, auditLog, cancellationToken);
        progress?.Report(new OperationProgress(
            Phase: "Complete",
            CurrentItem: reportPath,
            ProcessedFiles: processedFiles,
            TotalFiles: totalFiles,
            ProcessedBytes: bytesRestored,
            TotalBytes: totalBytes,
            ThroughputMegabytesPerSec: 0,
            VssFilesRead: 0,
            SkippedLockedFiles: 0,
            LatestLog: finalLog));

        return new RestoreSummary(
            Succeeded: !hadErrors,
            SnapshotDirectory: options.SnapshotDirectory,
            ReportLogPath: reportPath,
            FilesRestored: filesRestored,
            FilesBackedUpToBak: filesBackedUpToBak,
            FilesRepathed: filesRepathed,
            FilesSkipped: filesSkipped,
            RegistryKeysRestored: regKeysRestored,
            RegistryValuesRepathed: regValuesRepathed,
            BytesRestored: bytesRestored,
            Elapsed: stopwatch.Elapsed,
            AuditLog: auditLog);
    }

    /// <summary>
    /// Generates a non-clobbering .bak path: uses &lt;file&gt;.bak when available, and falls back to
    /// timestamped &lt;file&gt;.yyyyMMdd_HHmmss.bak (with numeric suffix) so repeated restores never
    /// overwrite the user's original pre-restore backup file.
    /// </summary>
    public static string BuildNonClobberingBackupPath(string destPath)
    {
        var primary = destPath + ".bak";
        if (!File.Exists(primary))
        {
            return primary;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var candidate = $"{destPath}.{stamp}.bak";
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        for (var idx = 1; idx < 10_000; idx++)
        {
            var numbered = $"{destPath}.{stamp}_{idx}.bak";
            if (!File.Exists(numbered))
            {
                return numbered;
            }
        }

        return $"{destPath}.{Guid.NewGuid():N}.bak";
    }

    private static void ClearReadOnlyAttributeSafe(string filePath)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Ignore attribute errors; subsequent File.Move will surface any real permission failure
        }
    }

    private static ConflictResolutionMode ResolveConflictMode(string category, RestoreOptions options)
    {
        if (options.CategoryConflictOverrides is not null &&
            options.CategoryConflictOverrides.TryGetValue(category, out var overrideMode))
        {
            return overrideMode;
        }

        return options.GlobalConflictMode;
    }

    private static TargetInstallStatus DetectTargetInstallStatus(
        string? signatureId,
        string category,
        IReadOnlyList<ManifestFileEntry> files,
        IReadOnlyList<ManifestRegistryKey> regKeys,
        IReadOnlyDictionary<string, SignatureRule> sigById,
        PathTokenizer targetTokenizer)
    {
        if (category.Equals("User Profile Folders", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(signatureId, "dev-dotfiles", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(signatureId, "powershell-profiles", StringComparison.OrdinalIgnoreCase))
        {
            return TargetInstallStatus.UserProfile;
        }

        if (signatureId is not null && sigById.TryGetValue(signatureId, out var sig))
        {
            foreach (var rawPath in sig.Paths)
            {
                var resolved = targetTokenizer.Detokenize(rawPath);
                if (Directory.Exists(resolved) || File.Exists(resolved))
                {
                    return TargetInstallStatus.Installed;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                foreach (var regPath in sig.RegistryKeys)
                {
                    using var key = Registry.CurrentUser.OpenSubKey(DiscoveryScanner.TrimHkcuPrefix(regPath), writable: false);
                    if (key is not null)
                    {
                        return TargetInstallStatus.Installed;
                    }
                }
            }

            return TargetInstallStatus.NotDetected;
        }

        foreach (var file in files.Take(5))
        {
            var resolved = targetTokenizer.Detokenize(file.TokenizedDestination);
            var parent = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                return TargetInstallStatus.Installed;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var reg in regKeys.Take(3))
            {
                using var key = Registry.CurrentUser.OpenSubKey(DiscoveryScanner.TrimHkcuPrefix(reg.KeyPath), writable: false);
                if (key is not null)
                {
                    return TargetInstallStatus.Installed;
                }
            }
        }

        return TargetInstallStatus.NotDetected;
    }

    private static async Task<byte[]> ReadAndVerifyPayloadBytesAsync(
        string archivePath,
        bool isZstd,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        await using var rawStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        Stream readStream = isZstd ? new DecompressionStream(rawStream) : rawStream;
        await using (readStream)
        {
            using var ms = new MemoryStream();
            await readStream.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();

            var actualHex = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actualHex, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 verification failed before restore (expected {expectedSha256}, got {actualHex}).");
            }

            return bytes;
        }
    }

    private static async Task StreamAndVerifyToStagingFileAsync(
        string archivePath,
        string stagingPath,
        bool isZstd,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var rawStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
        {
            Stream readStream = isZstd ? new DecompressionStream(rawStream) : rawStream;
            await using (readStream)
            await using (var outStream = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = await readStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
        }

        var actualHex = Convert.ToHexStringLower(hasher.GetHashAndReset());
        if (!string.Equals(actualHex, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SHA-256 verification failed before restore (expected {expectedSha256}, got {actualHex}).");
        }
    }

    private static async Task<string> WriteRestoreReportSafeAsync(
        string snapshotDirectory,
        IReadOnlyList<AuditLogEntry> auditLog,
        CancellationToken cancellationToken)
    {
        var primaryPath = Path.Combine(snapshotDirectory, "restore_report.log");
        try
        {
            await BackupEngine.WriteAuditReportAsync(primaryPath, auditLog, cancellationToken);
            return primaryPath;
        }
        catch
        {
            var fallbackDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinStateMigrator");
            Directory.CreateDirectory(fallbackDir);
            var fallbackPath = Path.Combine(fallbackDir, "restore_report.log");
            await BackupEngine.WriteAuditReportAsync(fallbackPath, auditLog, cancellationToken);
            return fallbackPath;
        }
    }
}
