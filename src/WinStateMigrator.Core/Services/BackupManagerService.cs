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

public sealed record SnapshotMergeSummary(
    bool Succeeded,
    string OutputSnapshotDirectory,
    int InputSnapshotsMerged,
    int TotalUniqueFilesKept,
    int DuplicateFilesDeduplicated,
    int RegistryKeysMerged,
    long TotalUncompressedBytes,
    int OldSnapshotsDeleted);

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

    public static async Task<SnapshotMergeSummary> MergeSnapshotsKeepLatestAsync(
        IReadOnlyList<string> sourceSnapshotDirectories,
        string outputSnapshotDirectory,
        bool useZstdCompression = true,
        bool deleteSourceSnapshotsAfterMerge = false,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceSnapshotDirectories.Count < 2)
        {
            throw new ArgumentException("Select at least 2 backup snapshots to merge.", nameof(sourceSnapshotDirectories));
        }

        var loadedSnapshots = new List<(string Dir, BackupManifest Manifest)>();
        foreach (var dir in sourceSnapshotDirectories)
        {
            var (snapDir, manifest) = await SmartRestoreEngine.LoadSnapshotAsync(dir, cancellationToken);
            loadedSnapshots.Add((snapDir, manifest));
        }

        // Order oldest -> newest so newer timestamps & newer snapshots naturally win ties
        loadedSnapshots = loadedSnapshots.OrderBy(s => s.Manifest.CreatedUtc).ToList();

        statusProgress?.Report($"Comparing files across {loadedSnapshots.Count} snapshots to keep only the latest copy...");

        var winnersByDest = new Dictionary<string, (string SourceDir, BackupManifest SourceManifest, ManifestFileEntry Entry)>(StringComparer.OrdinalIgnoreCase);
        var duplicatesSkipped = 0;

        foreach (var (srcDir, manifest) in loadedSnapshots)
        {
            foreach (var file in manifest.Files)
            {
                var srcArchive = Path.Combine(srcDir, file.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(srcArchive))
                {
                    continue;
                }

                if (winnersByDest.TryGetValue(file.TokenizedDestination, out var existing))
                {
                    duplicatesSkipped++;
                    // Keep strictly latest LastWriteUtc; on tie, prefer newer snapshot CreatedUtc
                    if (file.LastWriteUtc > existing.Entry.LastWriteUtc ||
                        (file.LastWriteUtc == existing.Entry.LastWriteUtc && manifest.CreatedUtc >= existing.SourceManifest.CreatedUtc))
                    {
                        winnersByDest[file.TokenizedDestination] = (srcDir, manifest, file);
                    }
                }
                else
                {
                    winnersByDest[file.TokenizedDestination] = (srcDir, manifest, file);
                }
            }
        }

        // Write into a staging directory first if output overlaps one of the source snapshots
        var normalizedOut = PathTokenizer.NormalizePath(outputSnapshotDirectory);
        var overlapsSource = loadedSnapshots.Any(s =>
            PathTokenizer.NormalizePath(s.Dir).Equals(normalizedOut, StringComparison.OrdinalIgnoreCase));
        var workingDir = overlapsSource
            ? Path.Combine(Path.GetDirectoryName(normalizedOut)!, $"_merge_stage_{Guid.NewGuid():N}")
            : normalizedOut;

        Directory.CreateDirectory(workingDir);

        var targetCompression = useZstdCompression ? "zstd" : "none";
        var mergedFiles = new List<ManifestFileEntry>(winnersByDest.Count);
        var processed = 0;

        foreach (var (_, (srcDir, srcManifest, entry)) in winnersByDest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            if (processed % 25 == 0 || processed == winnersByDest.Count)
            {
                statusProgress?.Report($"Merging latest files ({processed:N0} / {winnersByDest.Count:N0})...");
            }

            var srcArchive = Path.Combine(srcDir, entry.RelativeArchivePath.Replace('/', Path.DirectorySeparatorChar));
            var srcIsZstd = string.Equals(srcManifest.Compression, "zstd", StringComparison.OrdinalIgnoreCase);
            var destRelArchive = PathTokenizer.ToArchiveRelativePath(entry.TokenizedDestination, zstdCompressed: useZstdCompression);
            var destFullArchive = Path.Combine(workingDir, destRelArchive.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destFullArchive)!);

            if (srcIsZstd == useZstdCompression)
            {
                File.Copy(srcArchive, destFullArchive, overwrite: true);
            }
            else
            {
                await TranscodePayloadAsync(srcArchive, srcIsZstd, destFullArchive, useZstdCompression, cancellationToken);
            }

            mergedFiles.Add(entry with
            {
                RelativeArchivePath = destRelArchive,
                Category = CategoryMapper.Normalize(entry.Category)
            });
        }

        // Merge HKCU Registry Keys (newest snapshot wins per KeyPath)
        var regMap = new Dictionary<string, ManifestRegistryKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, manifest) in loadedSnapshots)
        {
            foreach (var reg in manifest.RegistryKeys)
            {
                regMap[reg.KeyPath] = reg;
            }
        }

        var mergedRegistry = regMap.Values.ToList();
        if (mergedRegistry.Count > 0)
        {
            RegistryExportImportService.WriteRegBackupFile(
                Path.Combine(workingDir, "registry", "hkcu_export.reg"),
                mergedRegistry);
        }

        // Carry over newest installed_apps.json if present
        string? installedAppsRel = null;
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

        var newestSource = loadedSnapshots[^1].Manifest;
        var mergedManifest = new BackupManifest(
            SchemaVersion: BackupManifest.CurrentSchemaVersion,
            SnapshotId: $"merged-{DateTimeOffset.UtcNow:yyyy-MM-ddTHHmmssZ}",
            CreatedUtc: DateTimeOffset.UtcNow,
            SourceMachine: newestSource.SourceMachine,
            Compression: targetCompression,
            InstalledAppsFile: installedAppsRel,
            Files: mergedFiles,
            RegistryKeys: mergedRegistry);

        var manifestPath = Path.Combine(workingDir, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            JsonSerializer.Serialize(mergedManifest, BackupManifest.JsonOptions),
            Encoding.UTF8,
            cancellationToken);

        statusProgress?.Report($"Verifying SHA-256 integrity of {mergedFiles.Count:N0} merged file(s)...");
        var verified = await BackupEngine.VerifySnapshotAsync(workingDir, mergedManifest, null, cancellationToken);

        if (overlapsSource && verified)
        {
            AdvancedSearchService.TryDeleteToRecycleBin(normalizedOut);
            Directory.Move(workingDir, normalizedOut);
        }

        var deletedOld = 0;
        if (deleteSourceSnapshotsAfterMerge && verified)
        {
            foreach (var (srcDir, _) in loadedSnapshots)
            {
                var normSrc = PathTokenizer.NormalizePath(srcDir);
                if (!normSrc.Equals(normalizedOut, StringComparison.OrdinalIgnoreCase) && Directory.Exists(normSrc))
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
            OldSnapshotsDeleted: deletedOld);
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
                .Select(f => CategoryMapper.Normalize(f.Category))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            info = new ManagedSnapshotInfo(
                SnapshotDirectory: dir,
                SnapshotId: manifest.SnapshotId,
                CreatedUtc: manifest.CreatedUtc,
                SourceMachineSummary: $"{manifest.SourceMachine.UserName}@{manifest.SourceMachine.MachineName}",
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
