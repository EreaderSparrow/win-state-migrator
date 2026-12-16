using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WinStateMigrator.Core.Models;
using ZstdSharp;

namespace WinStateMigrator.Core.Services;

public sealed record ManagedSnapshotInfo(
    string SnapshotDirectory,
    string SnapshotId,
    DateTimeOffset CreatedUtc,
    string SourceMachineSummary,
    string CategoriesSummary,
    int FileCount,
    int RegistryKeyCount,
    long TotalUncompressedBytes,
    string Compression);

public sealed record SnapshotMergeOptions(
    IReadOnlyList<string> SourceSnapshotDirectories,
    string OutputSnapshotDirectory,
    bool UseZstdCompression = true,
    bool DeleteSourceSnapshotsAfterMerge = false,
    MergeDuplicatePolicy DuplicatePolicy = MergeDuplicatePolicy.KeepLatestOnly,
    IReadOnlySet<string>? FilterCategories = null);

public sealed record SnapshotMergeSummary(
    bool Succeeded,
    string OutputSnapshotDirectory,
    int InputSnapshotsMerged,
    int TotalUniqueFilesKept,
    int DuplicateFilesDeduplicated,
    int RegistryKeysMerged,
    long TotalUncompressedBytes,
    int OldSnapshotsDeleted,
    int RenamedConflictsKept = 0,
    string? ReportLogPath = null,
    IReadOnlyList<AuditLogEntry>? AuditLog = null,
    TimeSpan Elapsed = default);

/// <summary>
/// Manages existing WinState Migrator backup snapshots:
/// - Discovers all snapshots under a backup root folder
/// - Merges multiple snapshots into ONE deduplicated backup keeping ONLY the latest version of each file
/// - Verifies SHA-256 integrity of snapshots
/// </summary>
public static class BackupManagerService
{
    public static IReadOnlyList<ManagedSnapshotInfo> DiscoverSnapshots(string rootDirectory, int maxDepth = 3)
    {
        var results = new List<ManagedSnapshotInfo>();
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return results;
        }

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((PathTokenizer.NormalizePath(rootDirectory), 0));

        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            var manifestPath = Path.Combine(current, "manifest.json");
            if (File.Exists(manifestPath))
            {
                if (TryReadSnapshotInfo(current, manifestPath, out var info))
                {
                    results.Add(info);
                }
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("payload", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("registry", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    stack.Push((sub, depth + 1));
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }

        return results
            .OrderByDescending(s => s.CreatedUtc)
            .ThenBy(s => s.SnapshotDirectory, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Task<SnapshotMergeSummary> MergeSnapshotsKeepLatestAsync(
        IReadOnlyList<string> sourceSnapshotDirectories,
        string outputSnapshotDirectory,
        bool useZstdCompression = true,
        bool deleteSourceSnapshotsAfterMerge = false,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default) =>
        MergeSnapshotsAsync(
            new SnapshotMergeOptions(
                SourceSnapshotDirectories: sourceSnapshotDirectories,
                OutputSnapshotDirectory: outputSnapshotDirectory,
                UseZstdCompression: useZstdCompression,
                DeleteSourceSnapshotsAfterMerge: deleteSourceSnapshotsAfterMerge,
                DuplicatePolicy: MergeDuplicatePolicy.KeepLatestOnly,
                FilterCategories: null),
            statusProgress,
            cancellationToken);

    public static Task<SnapshotMergeSummary> MergeSnapshotsAsync(
        SnapshotMergeOptions options,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        IProgress<OperationProgress>? operationProgress = null)
    {
        return Task.Run(
            () => MergeSnapshotsInternalAsync(options, statusProgress, operationProgress, cancellationToken),
            cancellationToken);
    }

    private static async Task<SnapshotMergeSummary> MergeSnapshotsInternalAsync(
        SnapshotMergeOptions options,
        IProgress<string>? statusProgress,
        IProgress<OperationProgress>? operationProgress,
        CancellationToken cancellationToken)
    {
        if (options.SourceSnapshotDirectories.Count < 2)
        {
            throw new ArgumentException("Select at least 2 backup snapshots to merge.", nameof(options));
        }

        var stopwatch = Stopwatch.StartNew();
        var auditLog = new List<AuditLogEntry>();
        auditLog.Add(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            AuditSeverity.Info,
            "Combine",
            $"Combining {options.SourceSnapshotDirectories.Count} snapshot(s) into '{options.OutputSnapshotDirectory}' (Policy: {options.DuplicatePolicy}, Compression: {(options.UseZstdCompression ? "zstd" : "none")})."));

        var loadedSnapshots = new List<(string Dir, BackupManifest Manifest)>();
        foreach (var dir in options.SourceSnapshotDirectories)
        {
            statusProgress?.Report($"Loading snapshot manifest from '{Path.GetFileName(dir)}'...");
            var (snapDir, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(dir, cancellationToken).ConfigureAwait(false);
            loadedSnapshots.Add((snapDir, manifest));
        }

        // Order oldest -> newest so newer timestamps & newer snapshots naturally win ties
        loadedSnapshots = loadedSnapshots.OrderBy(s => s.Manifest.CreatedUtc).ToList();

        var normalizedCatFilter = options.FilterCategories is { Count: > 0 }
            ? options.FilterCategories.Select(CategoryMapper.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        statusProgress?.Report($"Comparing files across {loadedSnapshots.Count} snapshots ({options.DuplicatePolicy})...");

        var winnersByDest = new Dictionary<string, (string SourceDir, BackupManifest SourceManifest, ManifestFileEntry Entry)>(StringComparer.OrdinalIgnoreCase);
        var duplicatesSkipped = 0;
        var renamedConflictsKept = 0;

        foreach (var (srcDir, manifest) in loadedSnapshots)
        {
            foreach (var file in manifest.Files)
            {
                var normalizedCat = CategoryMapper.Normalize(file.Category, file.TokenizedDestination);
                if (normalizedCatFilter is not null && !normalizedCatFilter.Contains(normalizedCat))
                {
                    continue;
                }

                var srcArchive = Path.Combine(srcDir, file.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(srcArchive))
                {
                    continue;
                }

                if (winnersByDest.TryGetValue(file.TokenizedDestination, out var existing))
                {
                    // Identical content (same SHA-256) always deduplicates cleanly regardless of policy
                    var sameContent = !string.IsNullOrWhiteSpace(file.Sha256) &&
                                      string.Equals(file.Sha256, existing.Entry.Sha256, StringComparison.OrdinalIgnoreCase);

                    if (sameContent || options.DuplicatePolicy == MergeDuplicatePolicy.KeepLatestOnly)
                    {
                        duplicatesSkipped++;
                        if (file.LastWriteUtc > existing.Entry.LastWriteUtc ||
                            (file.LastWriteUtc == existing.Entry.LastWriteUtc && manifest.CreatedUtc >= existing.SourceManifest.CreatedUtc))
                        {
                            winnersByDest[file.TokenizedDestination] = (srcDir, manifest, file);
                        }
                    }
                    else
                    {
                        // KeepBothIfContentDiffers: keep the newest copy at the canonical path and keep the other copy with provenance tag
                        var incomingIsNewer = file.LastWriteUtc > existing.Entry.LastWriteUtc ||
                                              (file.LastWriteUtc == existing.Entry.LastWriteUtc && manifest.CreatedUtc >= existing.SourceManifest.CreatedUtc);

                        var (winner, secondary) = incomingIsNewer
                            ? ((srcDir, manifest, file), existing)
                            : (existing, (srcDir, manifest, file));

                        winnersByDest[file.TokenizedDestination] = winner;

                        var provenanceTag = BuildProvenanceTag(secondary.Item2.SourceMachine, secondary.Item3.SourceInstanceId);
                        var renamedDest = AppendFilenameSuffix(file.TokenizedDestination, $" (from {provenanceTag})");
                        var suffixNum = 2;
                        while (winnersByDest.ContainsKey(renamedDest))
                        {
                            renamedDest = AppendFilenameSuffix(file.TokenizedDestination, $" (from {provenanceTag}_{suffixNum++})");
                        }

                        var renamedEntry = secondary.Item3 with { TokenizedDestination = renamedDest };
                        winnersByDest[renamedDest] = (secondary.Item1, secondary.Item2, renamedEntry);
                        renamedConflictsKept++;
                    }
                }
                else
                {
                    winnersByDest[file.TokenizedDestination] = (srcDir, manifest, file);
                }
            }
        }

        // Write into a staging directory first if output overlaps (equals, parent of, or child of) any source snapshot
        var normalizedOut = PathTokenizer.NormalizePath(options.OutputSnapshotDirectory);
        var overlapsSource = loadedSnapshots.Any(s =>
        {
            var normSrc = PathTokenizer.NormalizePath(s.Dir);
            return normSrc.Equals(normalizedOut, StringComparison.OrdinalIgnoreCase) ||
                   normalizedOut.StartsWith(normSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   normSrc.StartsWith(normalizedOut + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        });
        var isStagingDir = overlapsSource;
        var workingDir = isStagingDir
            ? Path.Combine(Path.GetDirectoryName(normalizedOut)!, $"_merge_stage_{Guid.NewGuid():N}")
            : normalizedOut;

        Directory.CreateDirectory(workingDir);
        BackupEngine.WriteBackupRootMarkerSafe(workingDir);
        var promotedStage = false;

        try
        {

        var useZstdCompression = options.UseZstdCompression;
        var targetCompression = useZstdCompression ? "zstd" : "none";
        var winnersList = winnersByDest.Values.ToList();
        var totalMergeCount = winnersList.Count;
        var totalMergeBytes = winnersList.Sum(w => w.Entry.SizeBytes);
        var mergedFilesBag = new System.Collections.Concurrent.ConcurrentBag<ManifestFileEntry>();
        var processed = 0;
        long processedBytes = 0;

        // Pre-create all destination parent directories cleanly before parallel file copy (zero race conditions)
        var uniqueParentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var winner in winnersList)
        {
            var destRelArchive = PathTokenizer.ToArchiveRelativePath(winner.Entry.TokenizedDestination, zstdCompressed: useZstdCompression);
            var destFullArchive = Path.Combine(workingDir, destRelArchive.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(destFullArchive);
            if (!string.IsNullOrEmpty(parent) && uniqueParentDirs.Add(parent))
            {
                Directory.CreateDirectory(parent);
            }
        }

        var copyParallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(winnersList, copyParallelOptions, async (winner, ct) =>
        {
            var (srcDir, srcManifest, entry) = winner;
            var srcArchive = Path.Combine(srcDir, entry.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
            var srcIsZstd = string.Equals(srcManifest.Compression, "zstd", StringComparison.OrdinalIgnoreCase);
            var destRelArchive = PathTokenizer.ToArchiveRelativePath(entry.TokenizedDestination, zstdCompressed: useZstdCompression);
            var destFullArchive = Path.Combine(workingDir, destRelArchive.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                if (srcIsZstd == useZstdCompression)
                {
                    File.Copy(srcArchive, destFullArchive, overwrite: true);
                }
                else
                {
                    await TranscodePayloadAsync(srcArchive, srcIsZstd, destFullArchive, useZstdCompression, ct).ConfigureAwait(false);
                }
            }
            catch (IOException ioEx) when (DiskSpacePreflightService.IsDiskFullException(ioEx))
            {
                var root = Path.GetPathRoot(workingDir) ?? workingDir;
                throw new IOException(
                    $"Combine aborted immediately: destination drive '{root}' ran out of disk space ({ioEx.Message}).",
                    ioEx);
            }

            mergedFilesBag.Add(entry with
            {
                RelativeArchivePath = destRelArchive,
                Category = CategoryMapper.Normalize(entry.Category, entry.TokenizedDestination),
                SourceInstanceId = entry.SourceInstanceId ?? srcManifest.SourceMachine.InstanceId
            });

            var curCount = Interlocked.Increment(ref processed);
            var curBytes = Interlocked.Add(ref processedBytes, entry.SizeBytes);
            if (curCount % 50 == 0 || curCount == totalMergeCount)
            {
                var secs = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.05);
                var mbPerSec = (curBytes / (1024.0 * 1024.0)) / secs;
                statusProgress?.Report($"Combining files ({curCount:N0} / {totalMergeCount:N0})...");
                operationProgress?.Report(new OperationProgress(
                    Phase: "Combining Snapshots",
                    CurrentItem: entry.TokenizedDestination,
                    ProcessedFiles: curCount,
                    TotalFiles: totalMergeCount,
                    ProcessedBytes: curBytes,
                    TotalBytes: totalMergeBytes,
                    ThroughputMegabytesPerSec: mbPerSec,
                    VssFilesRead: 0,
                    SkippedLockedFiles: 0));
            }
        }).ConfigureAwait(false);

        var mergedFiles = mergedFilesBag
            .OrderBy(f => f.TokenizedDestination, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Merge HKCU Registry Keys (skip when combining a non-registry category like Downloads)
        var regMap = new Dictionary<string, ManifestRegistryKey>(StringComparer.OrdinalIgnoreCase);
        if (normalizedCatFilter is null ||
            normalizedCatFilter.Contains(CategoryMapper.Gaming) ||
            normalizedCatFilter.Contains(CategoryMapper.Software))
        {
            foreach (var (_, manifest) in loadedSnapshots)
            {
                foreach (var reg in manifest.RegistryKeys)
                {
                    regMap[reg.KeyPath] = reg;
                }
            }
        }

        var mergedRegistry = regMap.Values.ToList();
        if (mergedRegistry.Count > 0)
        {
            RegistryExportImportService.WriteRegBackupFile(
                Path.Combine(workingDir, "registry", "hkcu_export.reg"),
                mergedRegistry);
        }

        // Carry over newest installed_apps.json if present (full merges)
        string? installedAppsRel = null;
        if (normalizedCatFilter is null)
        {
            for (var i = loadedSnapshots.Count - 1; i >= 0; i--)
            {
                var (srcDir, manifest) = loadedSnapshots[i];
                if (!string.IsNullOrWhiteSpace(manifest.InstalledAppsFile))
                {
                    var srcInv = Path.Combine(srcDir, manifest.InstalledAppsFile);
                    if (File.Exists(srcInv))
                    {
                        installedAppsRel = "installed_apps.json";
                        File.Copy(srcInv, Path.Combine(workingDir, installedAppsRel), overwrite: true);
                        break;
                    }
                }
            }
        }

        // Collect all distinct source machines/Windows instances for provenance & ContentRepather
        var allSources = new List<SourceMachineInfo>();
        var seenSourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddSource(SourceMachineInfo src)
        {
            var key = $"{src.MachineName}|{src.UserName}|{src.InstanceId ?? src.DriveRoot ?? ""}";
            if (seenSourceKeys.Add(key))
            {
                allSources.Add(src);
            }
        }

        foreach (var (_, m) in loadedSnapshots)
        {
            AddSource(m.SourceMachine);
            if (m.MergedSources is { Count: > 0 })
            {
                foreach (var nested in m.MergedSources)
                {
                    AddSource(nested);
                }
            }
        }

        var newestSource = loadedSnapshots[^1].Manifest;
        var mergedManifest = new BackupManifest(
            SchemaVersion: BackupManifest.CurrentSchemaVersion,
            SnapshotId: $"merged-{DateTimeOffset.UtcNow:yyyy-MM-ddTHHmmssZ}",
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMachine: newestSource.SourceMachine,
            Compression: targetCompression,
            InstalledAppsFile: installedAppsRel,
            Files: mergedFiles,
            RegistryKeys: mergedRegistry,
            MergedSources: allSources.Count > 1 ? allSources : null);

        var manifestPath = Path.Combine(workingDir, "manifest.json");
        await BackupEngine.WriteAllTextAtomicAsync(
            manifestPath,
            JsonSerializer.Serialize(mergedManifest, BackupManifest.JsonOptions),
            cancellationToken).ConfigureAwait(false);

        statusProgress?.Report($"Verifying SHA-256 integrity of {mergedFiles.Count:N0} merged file(s)...");
        var verified = await BackupEngine.VerifySnapshotAsync(
            workingDir,
            mergedManifest,
            auditLog,
            cancellationToken,
            onProgress: (verifiedCount, totalCount) =>
            {
                var secs = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.05);
                var mbPerSec = (totalMergeBytes / (1024.0 * 1024.0)) / secs;
                statusProgress?.Report($"Verifying SHA-256 ({verifiedCount:N0} / {totalCount:N0})...");
                operationProgress?.Report(new OperationProgress(
                    Phase: "Verifying Combined SHA-256",
                    CurrentItem: $"{verifiedCount:N0} / {totalCount:N0} files verified",
                    ProcessedFiles: verifiedCount,
                    TotalFiles: totalCount,
                    ProcessedBytes: totalMergeBytes,
                    TotalBytes: totalMergeBytes,
                    ThroughputMegabytesPerSec: mbPerSec,
                    VssFilesRead: 0,
                    SkippedLockedFiles: 0));
            }).ConfigureAwait(false);

        stopwatch.Stop();
        auditLog.Add(new AuditLogEntry(
            DateTimeOffset.UtcNow,
            verified ? AuditSeverity.Success : AuditSeverity.Warning,
            "Complete",
            verified
                ? $"Combine complete in {stopwatch.Elapsed.TotalSeconds:F1}s: {mergedFiles.Count:N0} unique files verified via SHA-256 ({duplicatesSkipped:N0} deduplicated, {renamedConflictsKept:N0} differing conflicts preserved)."
                : "Combine finished with SHA-256 verification warnings. Check the audit log.",
            normalizedOut));

        var workingReportPath = Path.Combine(workingDir, "combine_report.log");
        await BackupEngine.WriteAuditReportAsync(workingReportPath, auditLog, cancellationToken);

        if (isStagingDir && verified)
        {
            if (Directory.Exists(normalizedOut))
            {
                var recycled = AdvancedSearchService.TryDeleteToRecycleBin(normalizedOut);
                if (!recycled && Directory.Exists(normalizedOut))
                {
                    throw new IOException($"Could not remove existing destination snapshot '{normalizedOut}' before promoting merged backup. The verified merged backup is preserved at '{workingDir}'.");
                }
            }

            Directory.Move(workingDir, normalizedOut);
            promotedStage = true;
        }

        var finalReportPath = Path.Combine(normalizedOut, "combine_report.log");

        var deletedOld = 0;
        if (options.DeleteSourceSnapshotsAfterMerge && verified)
        {
            foreach (var (srcDir, _) in loadedSnapshots)
            {
                var normSrc = PathTokenizer.NormalizePath(srcDir);
                var isSameOrParent = normSrc.Equals(normalizedOut, StringComparison.OrdinalIgnoreCase) ||
                                     normalizedOut.StartsWith(normSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!isSameOrParent && Directory.Exists(normSrc))
                {
                    if (AdvancedSearchService.TryDeleteToRecycleBin(normSrc))
                    {
                        deletedOld++;
                    }
                }
            }
        }

        return new SnapshotMergeSummary(
            Succeeded: verified,
            OutputSnapshotDirectory: normalizedOut,
            InputSnapshotsMerged: loadedSnapshots.Count,
            TotalUniqueFilesKept: mergedFiles.Count,
            DuplicateFilesDeduplicated: duplicatesSkipped,
            RegistryKeysMerged: mergedRegistry.Count,
            TotalUncompressedBytes: mergedFiles.Sum(f => f.SizeBytes),
            OldSnapshotsDeleted: deletedOld,
            RenamedConflictsKept: renamedConflictsKept,
            ReportLogPath: File.Exists(finalReportPath) ? finalReportPath : workingReportPath,
            AuditLog: auditLog,
            Elapsed: stopwatch.Elapsed);
        }
        finally
        {
            // Never leak multi-GB _merge_stage_* directories on cancel or failure
            if (isStagingDir && !promotedStage && Directory.Exists(workingDir))
            {
                try { Directory.Delete(workingDir, recursive: true); } catch { }
            }
        }
    }

    internal static string BuildProvenanceTag(SourceMachineInfo src, string? sourceInstanceId)
    {
        if (!string.IsNullOrWhiteSpace(sourceInstanceId))
        {
            return SanitizeCollisionTag(sourceInstanceId);
        }

        if (!string.IsNullOrWhiteSpace(src.InstanceId))
        {
            return SanitizeCollisionTag(src.InstanceId);
        }

        var drive = src.DriveRoot?.TrimEnd('\\', '/', ':');
        var raw = !string.IsNullOrWhiteSpace(drive)
            ? $"{drive}_{src.UserName}"
            : src.UserName;
        return SanitizeCollisionTag(raw);
    }

    internal static string SanitizeCollisionTag(string raw)
    {
        var chars = raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray();
        var s = new string(chars);
        while (s.Contains("__", StringComparison.Ordinal))
        {
            s = s.Replace("__", "_", StringComparison.Ordinal);
        }
        s = s.Trim('_');
        return string.IsNullOrWhiteSpace(s) ? "other" : s;
    }

    internal static string AppendFilenameSuffix(string tokenizedPath, string suffix)
    {
        var lastSep = tokenizedPath.LastIndexOfAny(['\\', '/']);
        var dir = lastSep >= 0 ? tokenizedPath[..(lastSep + 1)] : string.Empty;
        var fileName = lastSep >= 0 ? tokenizedPath[(lastSep + 1)..] : tokenizedPath;
        var ext = Path.GetExtension(fileName);
        var stem = string.IsNullOrEmpty(ext) ? fileName : fileName[..^ext.Length];
        return $"{dir}{stem}{suffix}{ext}";
    }

    private static async Task TranscodePayloadAsync(
        string srcPath,
        bool srcIsZstd,
        string dstPath,
        bool dstIsZstd,
        CancellationToken cancellationToken)
    {
        await using var rawIn = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan | FileOptions.Asynchronous);
        Stream readStream = srcIsZstd ? new DecompressionStream(rawIn) : rawIn;
        await using (readStream)
        await using (var rawOut = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        {
            if (dstIsZstd)
            {
                await using var zstdOut = new CompressionStream(rawOut, level: 3, leaveOpen: true);
                await readStream.CopyToAsync(zstdOut, cancellationToken);
            }
            else
            {
                await readStream.CopyToAsync(rawOut, cancellationToken);
            }
        }
    }

    private static bool TryReadSnapshotInfo(string dir, string manifestPath, out ManagedSnapshotInfo info)
    {
        info = default!;
        try
        {
            var json = File.ReadAllText(manifestPath);
            var manifest = JsonSerializer.Deserialize<BackupManifest>(json, BackupManifest.JsonOptions);
            if (manifest is null)
            {
                return false;
            }

            var cats = manifest.Files
                .Select(f => CategoryMapper.Normalize(f.Category, f.TokenizedDestination))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sourceSummary = !string.IsNullOrWhiteSpace(manifest.SourceMachine.InstanceLabel)
                ? manifest.SourceMachine.InstanceLabel
                : $"{manifest.SourceMachine.UserName}@{manifest.SourceMachine.MachineName}";
            if (manifest.MergedSources is { Count: > 1 })
            {
                sourceSummary = $"Merged ({manifest.MergedSources.Count} Windows instances)";
            }

            info = new ManagedSnapshotInfo(
                SnapshotDirectory: dir,
                SnapshotId: manifest.SnapshotId,
                CreatedUtc: manifest.CreatedUtc,
                SourceMachineSummary: sourceSummary,
                CategoriesSummary: cats.Count > 0 ? string.Join(", ", cats) : "Registry / Apps",
                FileCount: manifest.Files.Count,
                RegistryKeyCount: manifest.RegistryKeys.Count,
                TotalUncompressedBytes: manifest.Files.Sum(f => f.SizeBytes),
                Compression: manifest.Compression.ToUpperInvariant());
            return true;
        }
        catch
        {
            return false;
        }
    }
}
