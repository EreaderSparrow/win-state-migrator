using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using SharpSevenZip;
using WinStateMigrator.Core.Models;
using ZstdSharp;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Full-featured open-source 7-Zip / WinRAR-class archive engine powered by the bundled
/// LGPL 7z.dll native engine (via SharpSevenZip) plus streaming ZstdSharp + System.Formats.Tar
/// for .tar.zst and .tar.gz archives.
/// Supports:
/// - Multi-archive batch extraction (Merge into 1 folder OR Subfolder per archive)
/// - Automatic split-volume detection (.part1.rar, .7z.001, .z01+.zip, .rar+.r00) + missing-part guard
/// - Zero-extract virtual browsing &amp; bounded in-memory preview
/// - Pre-flight Zip-Slip, symlink, NTFS ADS, Zip-Bomb, and aggregate disk-space checks
/// - Native CRC/SHA integrity testing (zero disk writes)
/// - Advanced compression (.7z LZMA2 solid/AES-256/header-encryption/split volumes, .zip, .tar.zst, .tar.gz)
/// </summary>
public static class ArchiveEngineService
{
    private const uint PosixFileTypeMask = 0xF000;
    private const uint PosixSymlinkType = 0xA000;
    private const uint WinReparsePointFlag = 0x0400;

    // ─── Listing & Virtual Browsing ───────────────────────────────────────────

    public static List<ArchiveEntryInfo> ListEntries(
        string archivePath,
        string? password,
        out bool passwordRequired,
        out string? error)
    {
        passwordRequired = false;
        error = null;

        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            error = $"Archive file does not exist: '{archivePath}'.";
            return [];
        }

        var fullPath = Path.GetFullPath(archivePath);
        if (IsTarZst(fullPath) || IsTarGz(fullPath))
        {
            return ListTarCompressedEntries(fullPath, out error);
        }

        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            error = initErr ?? "Failed to initialize 7z.dll native engine.";
            return [];
        }

        try
        {
            using var extractor = CreateExtractor(fullPath, password);
            var list = new List<ArchiveEntryInfo>(Math.Max(16, (int)Math.Min(extractor.FilesCount, 500_000)));
            foreach (var info in extractor.ArchiveFileData)
            {
                var normPath = NormalizeInternalPath(info.FileName);
                var name = GetEntryDisplayName(normPath);
                var lastWrite = info.LastWriteTime == DateTime.MinValue
                    ? DateTimeOffset.MinValue
                    : new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTime, DateTimeKind.Local));

                list.Add(new ArchiveEntryInfo(
                    Index: info.Index,
                    InternalPath: normPath,
                    Name: name,
                    IsDirectory: info.IsDirectory,
                    UncompressedSize: unchecked((long)info.Size),
                    PackedSize: 0,
                    LastWriteUtc: lastWrite.ToUniversalTime(),
                    IsEncrypted: info.Encrypted,
                    Crc: info.Crc));
            }

            return list;
        }
        catch (Exception ex)
        {
            if (IsPasswordException(ex, password))
            {
                passwordRequired = true;
                error = string.IsNullOrEmpty(password)
                    ? "This archive is password-protected."
                    : "Incorrect archive password.";
            }
            else
            {
                error = $"Could not open archive '{Path.GetFileName(fullPath)}': {ex.Message}";
            }
            return [];
        }
    }

    /// <summary>
    /// Extracts a single archive entry into memory (bounded to <paramref name="maxBytes"/>)
    /// for zero-extract instant text/hex preview inside File Explorer.
    /// </summary>
    public static (byte[]? Bytes, bool Truncated, bool PasswordRequired, string? Error) ExtractSingleEntryToBytes(
        string archivePath,
        int entryIndex,
        long maxBytes = 16 * 1024 * 1024,
        string? password = null)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return (null, false, false, $"Archive not found: '{archivePath}'.");
        }

        var fullPath = Path.GetFullPath(archivePath);
        if (IsTarZst(fullPath) || IsTarGz(fullPath))
        {
            return ExtractTarSingleEntryToBytes(fullPath, entryIndex, maxBytes);
        }

        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            return (null, false, false, initErr ?? "7z.dll native engine unavailable.");
        }

        var entryEncrypted = false;
        try
        {
            using var extractor = CreateExtractor(fullPath, password);
            var target = extractor.ArchiveFileData.FirstOrDefault(e => e.Index == entryIndex);
            if (target.FileName is null)
            {
                return (null, false, false, "Archive entry not found.");
            }
            if (target.IsDirectory)
            {
                return (null, false, false, "Entry is a directory.");
            }
            entryEncrypted = target.Encrypted;
            if (entryEncrypted && string.IsNullOrEmpty(password))
            {
                return (null, false, true, "This archive entry is password-protected.");
            }

            // Avoid decompressing massive multi-hundred-MB installers/videos inside solid RAR/7z just to show a 4 KB hex preview
            const long MaxAutoPreviewUncompressedBytes = 12L * 1024 * 1024;
            if (unchecked((long)target.Size) > MaxAutoPreviewUncompressedBytes)
            {
                var sizeText = DiskSpacePreflightService.FormatBytes(unchecked((long)target.Size));
                return (null, false, false,
                    $"Large archive entry ({sizeText}) — instant in-memory preview skipped to keep browsing fast. Use Copy (Ctrl+C) or 'Extract To...' to extract this file.");
            }

            using var bounded = new BoundedCaptureStream(Math.Max(1024, maxBytes));
            extractor.ExtractFile(entryIndex, bounded);

            return (bounded.ToArray(), bounded.WasTruncated, false, null);
        }
        catch (Exception ex)
        {
            if (entryEncrypted || (string.IsNullOrEmpty(password) && IsGenuinePasswordException(ex, password)))
            {
                return (null, false, true, string.IsNullOrEmpty(password)
                    ? "Password required to preview this encrypted entry."
                    : "Incorrect password for encrypted entry.");
            }
            return (null, false, false, $"Preview unavailable for this entry: {ex.Message}");
        }
    }

    // ─── Collision Pre-Check ──────────────────────────────────────────────────

    /// <summary>
    /// Counts how many destination files already exist on disk before extraction begins,
    /// enabling the UI to prompt with FileConflictDialog once upfront.
    /// </summary>
    public static (int ConflictCount, string? FirstConflictingFile, bool PasswordRequired) CountPotentialCollisions(
        IReadOnlyList<string> selectedArchivePaths,
        string destinationDirectory,
        ArchiveExtractionMode mode,
        string? password = null,
        IReadOnlySet<int>? specificEntryIndices = null)
    {
        var groups = ArchiveVolumeGrouper.GroupSelectedArchives(selectedArchivePaths);
        var conflicts = 0;
        string? firstConflict = null;

        foreach (var group in groups)
        {
            if (group.MissingParts.Count > 0) continue;

            var entries = ListEntries(group.AnchorPath, password, out var needsPw, out _);
            if (needsPw)
            {
                return (conflicts, firstConflict, true);
            }

            var groupDest = ResolveGroupDestination(destinationDirectory, group, mode);
            foreach (var entry in entries)
            {
                if (entry.IsDirectory) continue;
                if (specificEntryIndices is not null && !specificEntryIndices.Contains(entry.Index)) continue;

                var rel = entry.InternalPath.Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel)) continue;

                var candidate = Path.GetFullPath(Path.Combine(groupDest, rel));
                if (File.Exists(candidate))
                {
                    conflicts++;
                    firstConflict ??= Path.GetFileName(candidate);
                }
            }
        }

        return (conflicts, firstConflict, false);
    }

    // ─── Multi-Archive Batch Extraction ───────────────────────────────────────

    public static async Task<ArchiveBatchResult> ExtractBatchAsync(
        IReadOnlyList<string> selectedArchivePaths,
        string destinationDirectory,
        ArchiveExtractionMode mode = ArchiveExtractionMode.MergeIntoSingleFolder,
        FileCollisionBehavior collision = FileCollisionBehavior.Overwrite,
        string? password = null,
        IReadOnlySet<int>? specificEntryIndices = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (selectedArchivePaths is null || selectedArchivePaths.Count == 0)
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], ["No archive files were selected."]);
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], ["Destination directory is required."]);
        }

        var normalizedDest = Path.GetFullPath(destinationDirectory);
        var groups = ArchiveVolumeGrouper.GroupSelectedArchives(selectedArchivePaths);
        if (groups.Count == 0)
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], ["None of the selected archive files exist on disk."]);
        }

        // 1. Verify split-volume completeness before doing any work
        var missingErrors = new List<string>();
        foreach (var g in groups)
        {
            if (g.MissingParts.Count > 0)
            {
                missingErrors.Add(
                    $"Split archive '{Path.GetFileName(g.AnchorPath)}' is missing volume part(s): {string.Join(", ", g.MissingParts)}.");
            }
        }
        if (missingErrors.Count > 0)
        {
            foreach (var err in missingErrors) LiveTerminalBus.Error(err);
            return new ArchiveBatchResult(0, 0, 0, missingErrors.Count, 0, [], missingErrors);
        }

        // 2. Pre-scan EVERY archive group (Zip-Slip, Symlinks, ADS, Encrypted check, Aggregate Disk Space)
        var groupPlans = new List<(ArchiveVolumeGroup Group, string DestDir, List<ArchiveEntryInfo> Entries, long PackedBytes)>();
        long totalUncompressedBytes = 0;
        long largestSingleFileBytes = 0;
        var totalFileEntries = 0;

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            var groupDest = ResolveGroupDestination(normalizedDest, group, mode);
            var entries = await Task.Run(() =>
            {
                var e = ListEntries(group.AnchorPath, password, out var pwReq, out var listErr);
                return (Entries: e, PwReq: pwReq, Err: listErr);
            }, ct).ConfigureAwait(false);

            if (entries.PwReq)
            {
                return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [entries.Err ?? "Archive requires a password."], PasswordRequired: true);
            }

            if (!string.IsNullOrWhiteSpace(entries.Err))
            {
                LiveTerminalBus.Error(entries.Err);
                return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [entries.Err]);
            }

            var filtered = specificEntryIndices is null
                ? entries.Entries
                : entries.Entries.Where(e => specificEntryIndices.Contains(e.Index)).ToList();

            // Check encrypted file entries when header wasn't encrypted
            if (string.IsNullOrEmpty(password) && filtered.Any(e => !e.IsDirectory && e.IsEncrypted))
            {
                return new ArchiveBatchResult(
                    0, 0, 0, 1, 0, [],
                    [$"Archive '{Path.GetFileName(group.AnchorPath)}' contains password-protected files."],
                    PasswordRequired: true);
            }

            // Strict Zip-Slip + ADS validation before writing 0 bytes
            if (!ValidateArchiveEntryPathsStrict(filtered.Select(e => e.InternalPath), groupDest, out var violation))
            {
                var msg = $"Blocked unsafe archive '{Path.GetFileName(group.AnchorPath)}': {violation}";
                LiveTerminalBus.Error(msg);
                return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [msg]);
            }

            // Check for symlinks in 7z/zip/rar metadata before extracting
            if (!IsTarZst(group.AnchorPath) && !IsTarGz(group.AnchorPath))
            {
                if (!VerifyNoSymlinksInSevenZipArchive(group.AnchorPath, password, specificEntryIndices, out var symErr))
                {
                    LiveTerminalBus.Error(symErr!);
                    return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [symErr!]);
                }
            }

            long packedBytes = 0;
            foreach (var vol in group.AllVolumePaths)
            {
                try { packedBytes += new FileInfo(vol).Length; } catch { }
            }

            foreach (var item in filtered)
            {
                if (!item.IsDirectory)
                {
                    var sz = Math.Max(0L, item.UncompressedSize);
                    totalUncompressedBytes += sz;
                    if (sz > largestSingleFileBytes) largestSingleFileBytes = sz;
                    totalFileEntries++;
                }
            }

            groupPlans.Add((group, groupDest, filtered, packedBytes));
        }

        // 3. Aggregate pre-flight disk space check (0 bytes written if insufficient!)
        if (totalUncompressedBytes > 0)
        {
            var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(
                normalizedDest,
                totalUncompressedBytes,
                largestSingleFileBytes > 0 ? [largestSingleFileBytes] : null);

            if (!spaceCheck.HasEnoughSpace)
            {
                var err = spaceCheck.SummaryMessage;
                LiveTerminalBus.Error(err);
                return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [err]);
            }
        }

        // 4. Execute extraction across all groups with live progress & Zip-Bomb cap
        Directory.CreateDirectory(normalizedDest);
        var createdPaths = new List<string>();
        var errors = new List<string>();
        var archivesProcessed = 0;
        var entriesProcessed = 0;
        var skippedCount = 0;
        var failedCount = 0;
        long totalExtractedBytes = 0;
        var sw = Stopwatch.StartNew();

        var totalExpected = Math.Max(1, totalFileEntries);
        progress?.Report(new OperationProgress(
            "Extracting Archives",
            groups.Count == 1 ? Path.GetFileName(groups[0].AnchorPath) : $"{groups.Count} archives",
            0, totalExpected, 0, totalUncompressedBytes, 0, 0, 0));

        foreach (var (group, groupDest, entries, packedBytes) in groupPlans)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(groupDest);

            LiveTerminalBus.Info(
                $"Extracting '{Path.GetFileName(group.AnchorPath)}'" +
                (group.IsMultiVolume ? $" ({group.AllVolumePaths.Count} volume(s))" : "") +
                $" -> '{groupDest}'...");

            var zipBombLimit = ComputeZipBombLimitBytes(
                entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0L, e.UncompressedSize)),
                packedBytes);

            ArchiveBatchResult groupResult;
            if (IsTarZst(group.AnchorPath) || IsTarGz(group.AnchorPath))
            {
                groupResult = await ExtractTarCompressedAsync(
                    group.AnchorPath,
                    groupDest,
                    collision,
                    specificEntryIndices,
                    zipBombLimit,
                    totalExpected,
                    totalUncompressedBytes,
                    entriesProcessed,
                    totalExtractedBytes,
                    sw,
                    progress,
                    ct).ConfigureAwait(false);
            }
            else
            {
                groupResult = await Task.Run(() => ExtractSevenZipGroup(
                    group.AnchorPath,
                    groupDest,
                    entries,
                    collision,
                    password,
                    specificEntryIndices,
                    zipBombLimit,
                    totalExpected,
                    totalUncompressedBytes,
                    entriesProcessed,
                    totalExtractedBytes,
                    sw,
                    progress,
                    ct), ct).ConfigureAwait(false);
            }

            if (groupResult.PasswordRequired)
            {
                return new ArchiveBatchResult(
                    archivesProcessed, entriesProcessed, skippedCount, failedCount + 1,
                    totalExtractedBytes, createdPaths, groupResult.Errors, PasswordRequired: true);
            }

            archivesProcessed += groupResult.ArchivesProcessed;
            entriesProcessed += groupResult.EntriesProcessed;
            skippedCount += groupResult.SkippedCount;
            failedCount += groupResult.FailedCount;
            totalExtractedBytes += groupResult.TotalBytes;
            createdPaths.AddRange(groupResult.CreatedPaths);
            errors.AddRange(groupResult.Errors);
        }

        var speed = sw.Elapsed.TotalSeconds > 0.05
            ? (totalExtractedBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
            : 0;
        progress?.Report(new OperationProgress(
            "Extracting Archives",
            "Completed",
            totalExpected, totalExpected,
            totalExtractedBytes, Math.Max(totalUncompressedBytes, totalExtractedBytes),
            speed, 0, skippedCount));

        if (failedCount == 0)
        {
            LiveTerminalBus.Success(
                $"Extracted {archivesProcessed} archive(s) ({entriesProcessed} item(s), {skippedCount} skipped) into '{normalizedDest}'.");
        }
        else
        {
            LiveTerminalBus.Warn(
                $"Extraction finished with {failedCount} error(s): {entriesProcessed} extracted, {skippedCount} skipped.");
        }

        return new ArchiveBatchResult(
            archivesProcessed, entriesProcessed, skippedCount, failedCount,
            totalExtractedBytes, createdPaths, errors);
    }

    // ─── Integrity Testing (Zero Disk Writes) ─────────────────────────────────

    public static async Task<List<ArchiveTestResult>> TestArchivesAsync(
        IReadOnlyList<string> selectedArchivePaths,
        string? password = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var results = new List<ArchiveTestResult>();
        var groups = ArchiveVolumeGrouper.GroupSelectedArchives(selectedArchivePaths);

        for (var i = 0; i < groups.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var group = groups[i];
            var name = Path.GetFileName(group.AnchorPath);

            progress?.Report(new OperationProgress(
                "Testing Archives", name, i, Math.Max(1, groups.Count), 0, 0, 0, 0, 0));

            if (group.MissingParts.Count > 0)
            {
                results.Add(new ArchiveTestResult(
                    group.AnchorPath, false, 0, 0,
                    $"Missing split volume part(s): {string.Join(", ", group.MissingParts)}"));
                continue;
            }

            var result = await Task.Run(() => TestSingleArchive(group.AnchorPath, password, ct), ct).ConfigureAwait(false);
            results.Add(result);

            if (result.Passed)
            {
                LiveTerminalBus.Success($"[ARCHIVE TEST OK] {name}: {result.Message}");
            }
            else
            {
                LiveTerminalBus.Error($"[ARCHIVE TEST FAILED] {name}: {result.Message}");
            }
        }

        progress?.Report(new OperationProgress(
            "Testing Archives", "Completed", groups.Count, Math.Max(1, groups.Count), 0, 0, 0, 0, 0));

        return results;
    }

    // ─── Advanced Archive Creation (.7z, .zip, .tar.zst, .tar.gz) ─────────────

    public static async Task<ArchiveBatchResult> CreateArchiveAsync(
        IReadOnlyList<string> inputPaths,
        ArchiveCreateOptions options,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (inputPaths is null || inputPaths.Count == 0)
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], ["No files or folders were selected to compress."]);
        }

        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], ["Output archive path is required."]);
        }

        var outputPath = Path.GetFullPath(options.OutputPath);
        var outputDir = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [$"Cannot determine parent directory for '{outputPath}'."]);
        }

        // Collect all files and empty directories preserving relative layout
        var (fileMap, emptyDirs, totalInputBytes, largestInputFile, collectErrors) = await Task.Run(
            () => CollectArchiveInputs(inputPaths, outputPath, ct), ct).ConfigureAwait(false);

        if (fileMap.Count == 0 && emptyDirs.Count == 0)
        {
            var errs = collectErrors.Count > 0 ? collectErrors : ["No readable files or folders found to compress."];
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], errs);
        }

        // Pre-flight disk space check (conservative: 1x uncompressed input bytes)
        Directory.CreateDirectory(outputDir);
        if (totalInputBytes > 0)
        {
            var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(
                outputDir, totalInputBytes, largestInputFile > 0 ? [largestInputFile] : null);
            if (!spaceCheck.HasEnoughSpace)
            {
                LiveTerminalBus.Error(spaceCheck.SummaryMessage);
                return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [spaceCheck.SummaryMessage]);
            }
        }

        LiveTerminalBus.Info(
            $"Creating {options.Format} archive '{Path.GetFileName(outputPath)}' ({fileMap.Count} file(s), {DiskSpacePreflightService.FormatBytes(totalInputBytes)})...");

        var normalizedOptions = options with { OutputPath = outputPath };
        ArchiveBatchResult result;
        if (normalizedOptions.Format is ArchiveOutputFormat.TarZst or ArchiveOutputFormat.TarGz or ArchiveOutputFormat.Tar)
        {
            result = await CreateTarCompressedArchiveAsync(
                fileMap, emptyDirs, totalInputBytes, normalizedOptions, progress, ct).ConfigureAwait(false);
        }
        else if (normalizedOptions.Format is ArchiveOutputFormat.TarXz or ArchiveOutputFormat.TarBz2)
        {
            result = await CreateTwoStageTarSevenZipAsync(
                fileMap, emptyDirs, totalInputBytes, normalizedOptions, progress, ct).ConfigureAwait(false);
        }
        else
        {
            result = await Task.Run(
                () => CreateSevenZipOrZipArchive(
                    fileMap, emptyDirs, totalInputBytes, normalizedOptions, progress, ct),
                ct).ConfigureAwait(false);
        }

        if (result.FailedCount > 0 || result.CreatedPaths.Count == 0)
        {
            return result;
        }

        // Optional automatic CRC/SHA verification immediately after creation
        var verified = false;
        if (normalizedOptions.VerifyAfterCreate)
        {
            LiveTerminalBus.Info($"Verifying newly created archive '{Path.GetFileName(outputPath)}' (CRC/SHA)...");
            var testRes = await TestArchivesAsync([result.CreatedPaths[0]], normalizedOptions.Password, progress, ct).ConfigureAwait(false);
            verified = testRes.Count > 0 && testRes.All(t => t.Passed);
            if (!verified)
            {
                var errMsg = testRes.FirstOrDefault()?.Message ?? "Post-creation archive CRC test failed.";
                LiveTerminalBus.Error($"Post-creation verification FAILED: {errMsg}");
                return result with
                {
                    FailedCount = result.FailedCount + 1,
                    Errors = [.. result.Errors, $"Post-creation verification failed: {errMsg}"],
                    VerifiedIntact = false
                };
            }
            LiveTerminalBus.Success($"Post-creation verification PASSED for '{Path.GetFileName(outputPath)}'.");
        }

        // Optional safe Recycle-Bin removal of source files ONLY after 100% successful archive creation (+ verify if enabled)
        if (normalizedOptions.DeleteSourcesAfterSuccess)
        {
            var toRecycle = inputPaths
                .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                .Where(p => !result.CreatedPaths.Contains(Path.GetFullPath(p), StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (toRecycle.Count > 0)
            {
                LiveTerminalBus.Info($"Moving {toRecycle.Count} archived source item(s) to Recycle Bin...");
                await Task.Run(() => FileManagementService.DeleteToRecycleBin(toRecycle), ct).ConfigureAwait(false);
            }
        }

        return result with { VerifiedIntact = verified };
    }

    // ─── Internal 7-Zip Implementation ────────────────────────────────────────

    private static ArchiveBatchResult ExtractSevenZipGroup(
        string anchorPath,
        string destinationDir,
        List<ArchiveEntryInfo> plannedEntries,
        FileCollisionBehavior collision,
        string? password,
        IReadOnlySet<int>? specificEntryIndices,
        long zipBombLimitBytes,
        int overallTotalEntries,
        long overallTotalBytes,
        int baseCompletedEntries,
        long baseCompletedBytes,
        Stopwatch sw,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [initErr ?? "7z.dll native engine unavailable."]);
        }

        var createdPaths = new List<string>();
        var errors = new List<string>();
        var extractedCount = 0;
        var skippedCount = 0;
        long groupBytesExtracted = 0;
        var normDestRoot = EnsureTrailingSlash(Path.GetFullPath(destinationDir));

        try
        {
            using var extractor = CreateExtractor(anchorPath, password);
            extractor.PreserveDirectoryStructure = true;

            var plannedByIndex = plannedEntries.ToDictionary(e => e.Index);

            extractor.FileExtractionStarted += (_, e) =>
            {
                if (ct.IsCancellationRequested)
                {
                    e.Cancel = true;
                    return;
                }

                if (specificEntryIndices is not null && !specificEntryIndices.Contains(e.FileInfo.Index))
                {
                    e.Skip = true;
                    return;
                }

                var rel = NormalizeInternalPath(e.FileInfo.FileName).Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rel))
                {
                    return;
                }

                var targetPath = Path.GetFullPath(Path.Combine(destinationDir, rel));
                if (!targetPath.StartsWith(normDestRoot, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(EnsureTrailingSlash(targetPath), normDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    errors.Add($"Blocked Zip-Slip path during extraction: '{e.FileInfo.FileName}'.");
                    return;
                }

                // Clear ReadOnly on existing destination when Overwrite is selected
                if (!e.FileInfo.IsDirectory && collision == FileCollisionBehavior.Overwrite && File.Exists(targetPath))
                {
                    try
                    {
                        var attrs = File.GetAttributes(targetPath);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(targetPath, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch { }
                }
            };

            extractor.FileExists += (_, e) =>
            {
                if (ct.IsCancellationRequested)
                {
                    e.Cancel = true;
                    return;
                }

                switch (collision)
                {
                    case FileCollisionBehavior.Skip:
                        e.FileName = null!;
                        skippedCount++;
                        break;
                    case FileCollisionBehavior.AutoRename:
                        e.FileName = BuildUniqueExtractionPath(e.FileName);
                        break;
                    case FileCollisionBehavior.Overwrite:
                    default:
                        try
                        {
                            if (File.Exists(e.FileName))
                            {
                                var attrs = File.GetAttributes(e.FileName);
                                if ((attrs & FileAttributes.ReadOnly) != 0)
                                {
                                    File.SetAttributes(e.FileName, attrs & ~FileAttributes.ReadOnly);
                                }
                            }
                        }
                        catch { }
                        break;
                }
            };

            extractor.FileExtractionFinished += (_, e) =>
            {
                if (e.Skip) return;
                if (ct.IsCancellationRequested)
                {
                    e.Cancel = true;
                    return;
                }

                var size = unchecked((long)e.FileInfo.Size);
                if (!e.FileInfo.IsDirectory)
                {
                    extractedCount++;
                    groupBytesExtracted += Math.Max(0L, size);

                    if (zipBombLimitBytes > 0 && groupBytesExtracted > zipBombLimitBytes)
                    {
                        e.Cancel = true;
                        errors.Add(
                            $"Aborted extraction of '{Path.GetFileName(anchorPath)}': extracted data exceeded Zip-Bomb safety limit ({DiskSpacePreflightService.FormatBytes(zipBombLimitBytes)}).");
                        return;
                    }
                }

                var rel = NormalizeInternalPath(e.FileInfo.FileName).Replace('/', Path.DirectorySeparatorChar);
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    var fullOut = Path.GetFullPath(Path.Combine(destinationDir, rel));
                    if (File.Exists(fullOut) || Directory.Exists(fullOut))
                    {
                        createdPaths.Add(fullOut);
                    }
                }

                var totalDoneBytes = baseCompletedBytes + groupBytesExtracted;
                var speed = sw.Elapsed.TotalSeconds > 0.05
                    ? (totalDoneBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                    : 0;
                progress?.Report(new OperationProgress(
                    "Extracting Archives",
                    e.FileInfo.FileName,
                    Math.Min(overallTotalEntries, baseCompletedEntries + extractedCount),
                    overallTotalEntries,
                    totalDoneBytes,
                    Math.Max(overallTotalBytes, totalDoneBytes),
                    speed,
                    0,
                    skippedCount));
            };

            extractor.Extracting += (_, e) =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            };

            if (specificEntryIndices is not null && specificEntryIndices.Count > 0)
            {
                var idxArray = specificEntryIndices.OrderBy(x => x).ToArray();
                extractor.ExtractFiles(destinationDir, idxArray);
            }
            else
            {
                extractor.ExtractArchive(destinationDir);
            }

            ct.ThrowIfCancellationRequested();

            if (errors.Count > 0)
            {
                return new ArchiveBatchResult(0, extractedCount, skippedCount, errors.Count, groupBytesExtracted, createdPaths, errors);
            }

            return new ArchiveBatchResult(1, extractedCount, skippedCount, 0, groupBytesExtracted, createdPaths, errors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            if (IsPasswordException(ex, password))
            {
                return new ArchiveBatchResult(
                    0, extractedCount, skippedCount, 1, groupBytesExtracted, createdPaths,
                    [string.IsNullOrEmpty(password) ? "Archive password required." : "Incorrect archive password."],
                    PasswordRequired: true);
            }

            var msg = $"Extraction failed for '{Path.GetFileName(anchorPath)}': {ex.Message}";
            LiveTerminalBus.Error(msg);
            errors.Add(msg);
            return new ArchiveBatchResult(0, extractedCount, skippedCount, 1, groupBytesExtracted, createdPaths, errors);
        }
    }

    private static ArchiveBatchResult CreateSevenZipOrZipArchive(
        Dictionary<string, string> fileMap,
        List<string> emptyDirs,
        long totalInputBytes,
        ArchiveCreateOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [initErr ?? "7z.dll native engine unavailable."]);
        }

        // Remove stale output before creating
        TryDeleteFileQuietly(options.OutputPath);

        try
        {
            var chosenMethod = ResolveCompressionMethod(options);
            var compressor = new SharpSevenZipCompressor
            {
                ArchiveFormat = options.Format == ArchiveOutputFormat.Zip
                    ? OutArchiveFormat.Zip
                    : OutArchiveFormat.SevenZip,
                CompressionLevel = options.Level switch
                {
                    ArchiveCompressionLevel.Store => SharpSevenZip.CompressionLevel.None,
                    ArchiveCompressionLevel.Fast => SharpSevenZip.CompressionLevel.Fast,
                    ArchiveCompressionLevel.High => SharpSevenZip.CompressionLevel.High,
                    ArchiveCompressionLevel.Ultra => SharpSevenZip.CompressionLevel.Ultra,
                    _ => SharpSevenZip.CompressionLevel.Normal
                },
                CompressionMethod = chosenMethod,
                DirectoryStructure = true,
                IncludeEmptyDirectories = true,
                PreserveDirectoryRoot = false
            };

            if (options.SplitVolumeBytes > 0)
            {
                compressor.VolumeSize = options.SplitVolumeBytes;
            }

            if (options.Format == ArchiveOutputFormat.SevenZip)
            {
                compressor.CustomParameters["s"] = options.SolidMode ? "on" : "off";
                if (options.DictionarySizeMb > 0 && chosenMethod is CompressionMethod.Lzma or CompressionMethod.Lzma2)
                {
                    compressor.CustomParameters["d"] = $"{options.DictionarySizeMb}m";
                }
                if (options.ThreadCount > 0)
                {
                    compressor.CustomParameters["mt"] = options.ThreadCount.ToString();
                }
                if (!string.IsNullOrEmpty(options.Password) && options.EncryptHeaders)
                {
                    compressor.EncryptHeaders = true;
                }
            }
            else if (options.Format == ArchiveOutputFormat.Zip)
            {
                if (!string.IsNullOrEmpty(options.Password))
                {
                    compressor.ZipEncryptionMethod = options.ZipEncryption switch
                    {
                        ArchiveZipEncryptionOption.Aes192 => ZipEncryptionMethod.Aes192,
                        ArchiveZipEncryptionOption.Aes128 => ZipEncryptionMethod.Aes128,
                        ArchiveZipEncryptionOption.ZipCrypto => ZipEncryptionMethod.ZipCrypto,
                        _ => ZipEncryptionMethod.Aes256
                    };
                }
                if (options.ThreadCount > 0)
                {
                    compressor.CustomParameters["mt"] = options.ThreadCount.ToString();
                }
            }

            var sw = Stopwatch.StartNew();
            var filesDone = 0;
            var totalFiles = Math.Max(1, fileMap.Count);

            compressor.FileCompressionStarted += (_, e) =>
            {
                if (ct.IsCancellationRequested)
                {
                    e.Cancel = true;
                    return;
                }

                filesDone++;
                progress?.Report(new OperationProgress(
                    $"Compressing {options.Format}",
                    e.FileName,
                    Math.Min(totalFiles, filesDone),
                    totalFiles,
                    (long)(totalInputBytes * (e.PercentDone / 100.0)),
                    totalInputBytes,
                    0, 0, 0));
            };

            compressor.Compressing += (_, e) =>
            {
                var approxBytes = (long)(totalInputBytes * (e.PercentDone / 100.0));
                var speed = sw.Elapsed.TotalSeconds > 0.05
                    ? (approxBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                    : 0;
                progress?.Report(new OperationProgress(
                    $"Compressing {options.Format}",
                    Path.GetFileName(options.OutputPath),
                    Math.Min(totalFiles, filesDone),
                    totalFiles,
                    approxBytes,
                    totalInputBytes,
                    speed, 0, 0));
            };

            InvokeCompressFileDictionary(compressor, fileMap, options.OutputPath, options.Password ?? string.Empty);
            // Release any pending COM stream wrappers created by SharpSevenZip so source files are immediately unlocked
            compressor = null!;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            ct.ThrowIfCancellationRequested();

            // Discover created file(s) — split volumes produce OutputPath.001, .002, ...
            var created = DiscoverCreatedArchiveOutputs(options.OutputPath);
            long totalOutBytes = 0;
            foreach (var f in created)
            {
                try { totalOutBytes += new FileInfo(f).Length; } catch { }
            }

            progress?.Report(new OperationProgress(
                $"Compressing {options.Format}",
                Path.GetFileName(options.OutputPath),
                totalFiles, totalFiles, totalInputBytes, totalInputBytes, 0, 0, 0));

            LiveTerminalBus.Success(
                $"Created {options.Format} archive '{Path.GetFileName(options.OutputPath)}' " +
                $"({created.Count} file(s), {DiskSpacePreflightService.FormatBytes(totalOutBytes)}).");

            return new ArchiveBatchResult(1, fileMap.Count, 0, 0, totalOutBytes, created, []);
        }
        catch (OperationCanceledException)
        {
            CleanupCreatedArchiveOutputs(options.OutputPath);
            throw;
        }
        catch (Exception ex)
        {
            CleanupCreatedArchiveOutputs(options.OutputPath);
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            var msg = $"Failed to create archive '{Path.GetFileName(options.OutputPath)}': {ex.Message}";
            LiveTerminalBus.Error(msg);
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [msg]);
        }
    }

    private static ArchiveTestResult TestSingleArchive(string archivePath, string? password, CancellationToken ct)
    {
        if (IsTarZst(archivePath) || IsTarGz(archivePath))
        {
            return TestTarCompressedArchive(archivePath, ct);
        }

        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            return new ArchiveTestResult(archivePath, false, 0, 0, initErr ?? "7z.dll native engine unavailable.");
        }

        try
        {
            using var extractor = CreateExtractor(archivePath, password);
            var count = (int)extractor.FilesCount;
            var unpacked = extractor.UnpackedSize;
            var ok = extractor.Check();
            ct.ThrowIfCancellationRequested();

            return ok
                ? new ArchiveTestResult(
                    archivePath, true, count, unpacked,
                    $"All {count} entry/entries passed CRC/integrity verification ({DiskSpacePreflightService.FormatBytes(unpacked)}).")
                : new ArchiveTestResult(
                    archivePath, false, count, unpacked,
                    string.IsNullOrWhiteSpace(extractor.ErrorMessage)
                        ? "CRC or data integrity check failed."
                        : extractor.ErrorMessage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ArchiveTestResult(archivePath, false, 0, 0, ex.Message);
        }
    }

    // ─── Streaming .tar.zst & .tar.gz Implementation ──────────────────────────

    private static List<ArchiveEntryInfo> ListTarCompressedEntries(string archivePath, out string? error)
    {
        error = null;
        var entries = new List<ArchiveEntryInfo>();
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using Stream decomp = IsTarZst(archivePath)
                ? new DecompressionStream(fs)
                : new GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new TarReader(decomp, leaveOpen: false);

            var index = 0;
            while (reader.GetNextEntry() is { } entry)
            {
                var normPath = NormalizeInternalPath(entry.Name);
                var isDir = entry.EntryType == TarEntryType.Directory;
                entries.Add(new ArchiveEntryInfo(
                    Index: index++,
                    InternalPath: normPath,
                    Name: GetEntryDisplayName(normPath),
                    IsDirectory: isDir,
                    UncompressedSize: Math.Max(0L, entry.Length),
                    PackedSize: 0,
                    LastWriteUtc: entry.ModificationTime.ToUniversalTime(),
                    IsEncrypted: false,
                    Crc: 0));
            }
            return entries;
        }
        catch (Exception ex)
        {
            error = $"Failed to read TAR archive '{Path.GetFileName(archivePath)}': {ex.Message}";
            return [];
        }
    }

    private static (byte[]? Bytes, bool Truncated, bool PasswordRequired, string? Error) ExtractTarSingleEntryToBytes(
        string archivePath, int entryIndex, long maxBytes)
    {
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using Stream decomp = IsTarZst(archivePath)
                ? new DecompressionStream(fs)
                : new GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new TarReader(decomp, leaveOpen: false);

            var index = 0;
            while (reader.GetNextEntry() is { } entry)
            {
                if (index++ != entryIndex) continue;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    return (null, false, false, "Entry is a directory.");
                }
                if (entry.DataStream is null)
                {
                    return ([], false, false, null);
                }

                using var ms = new MemoryStream();
                var buffer = new byte[65536];
                long remaining = Math.Max(1024, maxBytes);
                var truncated = false;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = entry.DataStream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                    remaining -= read;
                }
                if (remaining == 0 && entry.DataStream.ReadByte() != -1)
                {
                    truncated = true;
                }

                return (ms.ToArray(), truncated, false, null);
            }

            return (null, false, false, "Archive entry index not found.");
        }
        catch (Exception ex)
        {
            return (null, false, false, $"Preview failed: {ex.Message}");
        }
    }

    private static async Task<ArchiveBatchResult> ExtractTarCompressedAsync(
        string archivePath,
        string destinationDir,
        FileCollisionBehavior collision,
        IReadOnlySet<int>? specificEntryIndices,
        long zipBombLimitBytes,
        int overallTotalEntries,
        long overallTotalBytes,
        int baseCompletedEntries,
        long baseCompletedBytes,
        Stopwatch sw,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var created = new List<string>();
        var errors = new List<string>();
        var extracted = 0;
        var skipped = 0;
        long bytesExtracted = 0;
        var normDestRoot = EnsureTrailingSlash(Path.GetFullPath(destinationDir));

        try
        {
            await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, true);
            await using Stream decomp = IsTarZst(archivePath)
                ? new DecompressionStream(fs)
                : new GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
            await using var reader = new TarReader(decomp, leaveOpen: false);

            var index = 0;
            var buffer = new byte[65536];
            while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                var currentIdx = index++;

                if (specificEntryIndices is not null && !specificEntryIndices.Contains(currentIdx))
                {
                    continue;
                }

                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                {
                    errors.Add($"Blocked symbolic/hard link entry '{entry.Name}' in '{Path.GetFileName(archivePath)}'.");
                    return new ArchiveBatchResult(0, extracted, skipped, 1, bytesExtracted, created, errors);
                }

                var rel = NormalizeInternalPath(entry.Name).Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rel)) continue;

                var targetPath = Path.GetFullPath(Path.Combine(destinationDir, rel));
                if (!targetPath.StartsWith(normDestRoot, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(EnsureTrailingSlash(targetPath), normDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Blocked Zip-Slip TAR entry '{entry.Name}'.");
                    return new ArchiveBatchResult(0, extracted, skipped, 1, bytesExtracted, created, errors);
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(targetPath);
                    created.Add(targetPath);
                    continue;
                }

                if (File.Exists(targetPath))
                {
                    if (collision == FileCollisionBehavior.Skip)
                    {
                        skipped++;
                        continue;
                    }
                    if (collision == FileCollisionBehavior.AutoRename)
                    {
                        targetPath = BuildUniqueExtractionPath(targetPath);
                    }
                    else
                    {
                        try
                        {
                            var attrs = File.GetAttributes(targetPath);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                            {
                                File.SetAttributes(targetPath, attrs & ~FileAttributes.ReadOnly);
                            }
                        }
                        catch { }
                    }
                }

                var parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                await using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    if (entry.DataStream is not null)
                    {
                        int read;
                        while ((read = await entry.DataStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            bytesExtracted += read;
                            if (zipBombLimitBytes > 0 && bytesExtracted > zipBombLimitBytes)
                            {
                                throw new InvalidDataException(
                                    $"TAR extraction exceeded Zip-Bomb safety limit ({DiskSpacePreflightService.FormatBytes(zipBombLimitBytes)}).");
                            }
                            await outFs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        }
                    }
                }

                try
                {
                    if (entry.ModificationTime != DateTimeOffset.MinValue)
                    {
                        File.SetLastWriteTimeUtc(targetPath, entry.ModificationTime.UtcDateTime);
                    }
                }
                catch { }

                created.Add(targetPath);
                extracted++;

                var doneBytes = baseCompletedBytes + bytesExtracted;
                var speed = sw.Elapsed.TotalSeconds > 0.05
                    ? (doneBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                    : 0;
                progress?.Report(new OperationProgress(
                    "Extracting Archives", entry.Name,
                    Math.Min(overallTotalEntries, baseCompletedEntries + extracted),
                    overallTotalEntries, doneBytes, Math.Max(overallTotalBytes, doneBytes),
                    speed, 0, skipped));
            }

            return new ArchiveBatchResult(1, extracted, skipped, 0, bytesExtracted, created, errors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var msg = $"Failed to extract TAR archive '{Path.GetFileName(archivePath)}': {ex.Message}";
            LiveTerminalBus.Error(msg);
            errors.Add(msg);
            return new ArchiveBatchResult(0, extracted, skipped, 1, bytesExtracted, created, errors);
        }
    }

    private static ArchiveTestResult TestTarCompressedArchive(string archivePath, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using Stream decomp = IsTarZst(archivePath)
                ? new DecompressionStream(fs)
                : new GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new TarReader(decomp, leaveOpen: false);

            var count = 0;
            long totalBytes = 0;
            var scratch = new byte[65536];
            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                count++;
                if (entry.DataStream is not null)
                {
                    int read;
                    while ((read = entry.DataStream.Read(scratch, 0, scratch.Length)) > 0)
                    {
                        totalBytes += read;
                    }
                }
            }

            return new ArchiveTestResult(
                archivePath, true, count, totalBytes,
                $"Stream & TAR structure verified intact ({count} entry/entries, {DiskSpacePreflightService.FormatBytes(totalBytes)}).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ArchiveTestResult(archivePath, false, 0, 0, $"Integrity test failed: {ex.Message}");
        }
    }

    private static async Task<ArchiveBatchResult> CreateTarCompressedArchiveAsync(
        Dictionary<string, string> fileMap,
        List<string> emptyDirs,
        long totalInputBytes,
        ArchiveCreateOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var tempPath = options.OutputPath + $".waom_tmp_{Guid.NewGuid():N}";
        var sw = Stopwatch.StartNew();
        long bytesProcessed = 0;
        var filesDone = 0;
        var totalFiles = Math.Max(1, fileMap.Count);

        try
        {
            await using (var outFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            await using (Stream? comp = options.Format switch
            {
                ArchiveOutputFormat.TarZst => new CompressionStream(outFs, level: MapZstdLevel(options.Level)),
                ArchiveOutputFormat.TarGz => new GZipStream(outFs, MapGzipLevel(options.Level), leaveOpen: true),
                _ => null
            })
            await using (var writer = new TarWriter(comp ?? outFs, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var dir in emptyDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    var dirName = NormalizeInternalPath(dir).TrimEnd('/') + "/";
                    var dirEntry = new PaxTarEntry(TarEntryType.Directory, dirName);
                    await writer.WriteEntryAsync(dirEntry, ct).ConfigureAwait(false);
                }

                foreach (var (relName, diskPath) in fileMap)
                {
                    ct.ThrowIfCancellationRequested();
                    var entryName = NormalizeInternalPath(relName);
                    await writer.WriteEntryAsync(diskPath, entryName, ct).ConfigureAwait(false);

                    try { bytesProcessed += new FileInfo(diskPath).Length; } catch { }
                    filesDone++;
                    var speed = sw.Elapsed.TotalSeconds > 0.05
                        ? (bytesProcessed / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                        : 0;
                    progress?.Report(new OperationProgress(
                        $"Compressing {options.Format}",
                        entryName, filesDone, totalFiles,
                        bytesProcessed, Math.Max(totalInputBytes, bytesProcessed),
                        speed, 0, 0));
                }
            }

            File.Move(tempPath, options.OutputPath, overwrite: true);
            var outSize = new FileInfo(options.OutputPath).Length;

            LiveTerminalBus.Success(
                $"Created {options.Format} archive '{Path.GetFileName(options.OutputPath)}' " +
                $"({fileMap.Count} file(s), {DiskSpacePreflightService.FormatBytes(outSize)}).");

            return new ArchiveBatchResult(1, fileMap.Count, 0, 0, outSize, [options.OutputPath], []);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(tempPath);
            var msg = $"Failed to create {options.Format} archive: {ex.Message}";
            LiveTerminalBus.Error(msg);
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [msg]);
        }
    }

    // ─── Helpers & Security Guards ────────────────────────────────────────────

    private static SharpSevenZipExtractor CreateExtractor(string archivePath, string? password) =>
        string.IsNullOrEmpty(password)
            ? new SharpSevenZipExtractor(archivePath)
            : new SharpSevenZipExtractor(archivePath, password);

    private static bool VerifyNoSymlinksInSevenZipArchive(
        string archivePath,
        string? password,
        IReadOnlySet<int>? specificEntryIndices,
        out string? error)
    {
        error = null;
        if (!ArchiveNativeHost.EnsureInitialized(out _, out _)) return true;

        try
        {
            using var extractor = CreateExtractor(archivePath, password);
            foreach (var info in extractor.ArchiveFileData)
            {
                if (specificEntryIndices is not null && !specificEntryIndices.Contains(info.Index)) continue;

                var attrs = info.Attributes;
                var isWinReparse = (attrs & WinReparsePointFlag) != 0;
                var posixMode = (attrs >> 16) & PosixFileTypeMask;
                var isPosixSymlink = posixMode == PosixSymlinkType;

                if (isWinReparse || isPosixSymlink)
                {
                    error = $"Blocked archive '{Path.GetFileName(archivePath)}': entry '{info.FileName}' is a symbolic link/reparse point.";
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return true;
        }
    }

    public static bool ValidateArchiveEntryPathsStrict(
        IEnumerable<string> entryPaths,
        string destinationDirectory,
        out string? violationReason)
    {
        if (!FileManagementService.ValidateExternalArchiveEntryPaths(entryPaths, destinationDirectory, out violationReason))
        {
            return false;
        }

        foreach (var raw in entryPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            // Reject NTFS Alternate Data Stream colons anywhere inside entry path
            if (raw.Contains(':'))
            {
                violationReason = $"Archive entry '{raw}' contains a colon (':'), blocked for NTFS ADS / drive-path safety.";
                return false;
            }
        }

        violationReason = null;
        return true;
    }

    private static long ComputeZipBombLimitBytes(long reportedUncompressed, long packedBytes)
    {
        // Only engage strict ratio cap above 1 GB to avoid false positives on tiny highly-compressible text/JSON files
        const long OneGb = 1024L * 1024L * 1024L;
        var byReported = reportedUncompressed > 0
            ? (long)(reportedUncompressed * 1.25) + (128L * 1024L * 1024L)
            : 0L;
        var byRatio = packedBytes > 0
            ? Math.Max(OneGb, packedBytes * 250L)
            : 0L;

        return Math.Max(OneGb, Math.Max(byReported, byRatio));
    }

    private static string ResolveGroupDestination(
        string baseDestination,
        ArchiveVolumeGroup group,
        ArchiveExtractionMode mode) =>
        mode == ArchiveExtractionMode.SubfolderPerArchive
            ? Path.Combine(baseDestination, group.SuggestedSubfolderName)
            : baseDestination;

    private static (Dictionary<string, string> FileMap, List<string> EmptyDirs, long TotalBytes, long LargestFile, List<string> Errors)
        CollectArchiveInputs(IReadOnlyList<string> inputPaths, string excludedOutputPath, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var emptyDirs = new List<string>();
        var errors = new List<string>();
        long totalBytes = 0;
        long largestFile = 0;

        foreach (var raw in inputPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var full = Path.GetFullPath(raw);
            if (string.Equals(full, excludedOutputPath, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Skipped output archive '{full}' from its own input list.");
                continue;
            }

            if (File.Exists(full))
            {
                var rel = Path.GetFileName(full);
                var uniqueRel = EnsureUniqueDictionaryKey(map, rel);
                map[uniqueRel] = full;
                try
                {
                    var len = new FileInfo(full).Length;
                    totalBytes += len;
                    if (len > largestFile) largestFile = len;
                }
                catch { }
            }
            else if (Directory.Exists(full))
            {
                var parent = Path.GetDirectoryName(full) ?? full;
                WalkDirectoryForArchive(full, parent, excludedOutputPath, map, emptyDirs, ref totalBytes, ref largestFile, ct);
            }
            else
            {
                errors.Add($"Input path not found: '{full}'.");
            }
        }

        return (map, emptyDirs, totalBytes, largestFile, errors);
    }

    private static void WalkDirectoryForArchive(
        string dirPath,
        string relativeBase,
        string excludedOutputPath,
        Dictionary<string, string> map,
        List<string> emptyDirs,
        ref long totalBytes,
        ref long largestFile,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var hasContent = false;

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dirPath); }
        catch { return; }

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var fullFile = Path.GetFullPath(file);
            if (string.Equals(fullFile, excludedOutputPath, StringComparison.OrdinalIgnoreCase)) continue;

            var rel = NormalizeInternalPath(Path.GetRelativePath(relativeBase, fullFile));
            map[EnsureUniqueDictionaryKey(map, rel)] = fullFile;
            hasContent = true;

            try
            {
                var len = new FileInfo(fullFile).Length;
                totalBytes += len;
                if (len > largestFile) largestFile = len;
            }
            catch { }
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(dirPath); }
        catch { return; }

        foreach (var sub in subDirs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }

            hasContent = true;
            WalkDirectoryForArchive(sub, relativeBase, excludedOutputPath, map, emptyDirs, ref totalBytes, ref largestFile, ct);
        }

        if (!hasContent)
        {
            var relDir = NormalizeInternalPath(Path.GetRelativePath(relativeBase, dirPath));
            if (!string.IsNullOrWhiteSpace(relDir) && relDir != ".")
            {
                emptyDirs.Add(relDir);
            }
        }
    }

    private static string EnsureUniqueDictionaryKey(Dictionary<string, string> map, string key)
    {
        if (!map.ContainsKey(key)) return key;
        var dir = Path.GetDirectoryName(key) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(key);
        var ext = Path.GetExtension(key);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = string.IsNullOrEmpty(dir) ? $"{stem} ({i}){ext}" : $"{dir}/{stem} ({i}){ext}";
            if (!map.ContainsKey(candidate)) return candidate;
        }
        return $"{key}_{Guid.NewGuid():N}";
    }

    private static List<string> DiscoverCreatedArchiveOutputs(string baseOutputPath)
    {
        var results = new List<string>();
        if (File.Exists(baseOutputPath))
        {
            results.Add(baseOutputPath);
        }

        var dir = Path.GetDirectoryName(baseOutputPath);
        var name = Path.GetFileName(baseOutputPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            foreach (var f in Directory.EnumerateFiles(dir, name + ".*").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!results.Contains(f, StringComparer.OrdinalIgnoreCase))
                {
                    results.Add(f);
                }
            }
        }
        return results;
    }

    private static void CleanupCreatedArchiveOutputs(string baseOutputPath)
    {
        foreach (var path in DiscoverCreatedArchiveOutputs(baseOutputPath))
        {
            TryDeleteFileQuietly(path);
        }
    }

    private static string BuildUniqueExtractionPath(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void InvokeCompressFileDictionary(
        SharpSevenZipCompressor compressor,
        Dictionary<string, string> fileMap,
        string outputPath,
        string password)
    {
        compressor.CompressFileDictionary(fileMap, outputPath, password);
    }

    private static CompressionMethod ResolveCompressionMethod(ArchiveCreateOptions options)
    {
        if (options.Level == ArchiveCompressionLevel.Store) return CompressionMethod.Copy;
        if (options.Method != ArchiveCompressionMethodOption.Auto)
        {
            return options.Method switch
            {
                ArchiveCompressionMethodOption.Lzma2 => CompressionMethod.Lzma2,
                ArchiveCompressionMethodOption.Lzma => CompressionMethod.Lzma,
                ArchiveCompressionMethodOption.Ppmd => CompressionMethod.Ppmd,
                ArchiveCompressionMethodOption.BZip2 => CompressionMethod.BZip2,
                ArchiveCompressionMethodOption.Deflate => CompressionMethod.Deflate,
                ArchiveCompressionMethodOption.Deflate64 => CompressionMethod.Deflate64,
                ArchiveCompressionMethodOption.Copy => CompressionMethod.Copy,
                _ => options.Format == ArchiveOutputFormat.Zip ? CompressionMethod.Deflate : CompressionMethod.Lzma2
            };
        }
        return options.Format == ArchiveOutputFormat.Zip ? CompressionMethod.Deflate : CompressionMethod.Lzma2;
    }

    private static async Task<ArchiveBatchResult> CreateTwoStageTarSevenZipAsync(
        Dictionary<string, string> fileMap,
        List<string> emptyDirs,
        long totalInputBytes,
        ArchiveCreateOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        if (!ArchiveNativeHost.EnsureInitialized(out _, out var initErr))
        {
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [initErr ?? "7z.dll native engine unavailable."]);
        }

        var tempTar = options.OutputPath + $".waom_stage_{Guid.NewGuid():N}.tar";
        try
        {
            var tarStage = await CreateTarCompressedArchiveAsync(
                fileMap, emptyDirs, totalInputBytes,
                options with { OutputPath = tempTar, Format = ArchiveOutputFormat.Tar },
                progress, ct).ConfigureAwait(false);
            if (tarStage.FailedCount > 0) return tarStage;

            await Task.Run(() =>
            {
                TryDeleteFileQuietly(options.OutputPath);
                var comp = new SharpSevenZipCompressor
                {
                    ArchiveFormat = options.Format == ArchiveOutputFormat.TarXz ? OutArchiveFormat.XZ : OutArchiveFormat.BZip2,
                    CompressionLevel = options.Level switch
                    {
                        ArchiveCompressionLevel.Store => SharpSevenZip.CompressionLevel.None,
                        ArchiveCompressionLevel.Fast => SharpSevenZip.CompressionLevel.Fast,
                        ArchiveCompressionLevel.High => SharpSevenZip.CompressionLevel.High,
                        ArchiveCompressionLevel.Ultra => SharpSevenZip.CompressionLevel.Ultra,
                        _ => SharpSevenZip.CompressionLevel.Normal
                    }
                };
                if (options.ThreadCount > 0) comp.CustomParameters["mt"] = options.ThreadCount.ToString();
                comp.CompressFiles(options.OutputPath, tempTar);
            }, ct).ConfigureAwait(false);

            var outSize = File.Exists(options.OutputPath) ? new FileInfo(options.OutputPath).Length : 0;
            LiveTerminalBus.Success($"Created {options.Format} archive '{Path.GetFileName(options.OutputPath)}' ({DiskSpacePreflightService.FormatBytes(outSize)}).");
            return new ArchiveBatchResult(1, fileMap.Count, 0, 0, outSize, [options.OutputPath], []);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(options.OutputPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(options.OutputPath);
            var msg = $"Failed to create {options.Format} archive: {ex.Message}";
            LiveTerminalBus.Error(msg);
            return new ArchiveBatchResult(0, 0, 0, 1, 0, [], [msg]);
        }
        finally
        {
            TryDeleteFileQuietly(tempTar);
        }
    }

    private static bool IsGenuinePasswordException(Exception ex, string? providedPassword)
    {
        var msg = ex.ToString();
        return msg.Contains("wrong password", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Can not open encrypted archive", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("encrypted and a wrong password", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(providedPassword) && msg.Contains("Data Error", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPasswordException(Exception ex, string? providedPassword) =>
        IsGenuinePasswordException(ex, providedPassword)
        || ex.ToString().Contains("password", StringComparison.OrdinalIgnoreCase);

    private static bool IsTarZst(string path) =>
        path.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase);

    private static bool IsTarGz(string path) =>
        path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

    private static int MapZstdLevel(ArchiveCompressionLevel level) => level switch
    {
        ArchiveCompressionLevel.Store => 1,
        ArchiveCompressionLevel.Fast => 1,
        ArchiveCompressionLevel.High => 9,
        ArchiveCompressionLevel.Ultra => 15,
        _ => 3
    };

    private static System.IO.Compression.CompressionLevel MapGzipLevel(ArchiveCompressionLevel level) => level switch
    {
        ArchiveCompressionLevel.Store => System.IO.Compression.CompressionLevel.NoCompression,
        ArchiveCompressionLevel.Fast => System.IO.Compression.CompressionLevel.Fastest,
        ArchiveCompressionLevel.High or ArchiveCompressionLevel.Ultra => System.IO.Compression.CompressionLevel.SmallestSize,
        _ => System.IO.Compression.CompressionLevel.Optimal
    };

    private static string NormalizeInternalPath(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? string.Empty
            : raw.Replace('\\', '/').Trim().TrimStart('/');

    private static string GetEntryDisplayName(string normalizedPath)
    {
        var trimmed = normalizedPath.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string EnsureTrailingSlash(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private sealed class BoundedCaptureStream(long maxBytes) : Stream
    {
        private readonly MemoryStream _inner = new();
        public bool WasTruncated { get; private set; }

        public byte[] ToArray() => _inner.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            // Never throw inside Stream.Write — native 7z.dll COM callbacks turn managed exceptions into false "encrypted archive" errors!
            var remaining = maxBytes - _inner.Length;
            if (remaining <= 0)
            {
                WasTruncated = true;
                return;
            }

            var toWrite = (int)Math.Min(count, remaining);
            _inner.Write(buffer, offset, toWrite);
            if (toWrite < count)
            {
                WasTruncated = true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
