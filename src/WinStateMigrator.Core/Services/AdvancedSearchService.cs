using System.Buffers;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace WinStateMigrator.Core.Services;

public sealed record AdvancedSearchQuery(
    IReadOnlyList<string> SearchRoots,
    string? NameQuery = null,
    bool UseRegex = false,
    bool CaseSensitive = false,
    bool MatchFullPath = false,
    IReadOnlyCollection<string>? Extensions = null,
    long? MinSizeBytes = null,
    long? MaxSizeBytes = null,
    DateTimeOffset? ModifiedAfterUtc = null,
    DateTimeOffset? ModifiedBeforeUtc = null,
    bool IncludeHidden = false,
    bool ExcludeSystemFolders = true,
    int MaxResults = 5000,
    bool IncludeFolders = false);

public sealed record SearchMatch(
    string Name,
    string FullPath,
    string DirectoryPath,
    string DriveRoot,
    string Extension,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    bool IsDirectory = false);

public sealed record FileTransferProgress(
    int CompletedCount,
    int TotalCount,
    long BytesTransferred,
    string CurrentFile);

public sealed record FileTransferSummary(
    int SucceededCount,
    int SkippedCount,
    int FailedCount,
    long TotalBytesTransferred,
    IReadOnlyList<string> Errors);

/// <summary>
/// High-performance streaming multi-drive file search engine &amp; safe cross-drive file mover.
/// Evaluates filters directly on FileSystemEntry metadata (zero FileInfo allocations for non-matches)
/// and streams results through a bounded Channel to prevent UI freezes or OOM.
/// </summary>
public static class AdvancedSearchService
{
    public static readonly IReadOnlyDictionary<string, string[]> ExtensionPresets =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Videos"] = [".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".m4v", ".ts", ".mts", ".m2ts", ".vob", ".mpg", ".mpeg", ".3gp", ".ogv"],
            ["Images"] = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tiff", ".tif", ".psd", ".raw", ".cr2", ".nef", ".heic", ".svg"],
            ["Audio"] = [".mp3", ".flac", ".wav", ".ogg", ".aac", ".m4a", ".opus", ".wma"],
            ["Archives"] = [".zip", ".7z", ".rar", ".tar", ".gz", ".xz", ".zst", ".iso"],
            ["Documents"] = [".pdf", ".docx", ".doc", ".xlsx", ".xls", ".pptx", ".ppt", ".txt", ".md", ".csv", ".epub"],
            ["Executables"] = [".exe", ".msi", ".msix", ".bat", ".ps1", ".cmd"],
            ["Game Saves"] = [".sav", ".save", ".sl2", ".srm", ".ps2", ".mcr", ".ess", ".fos", ".gci", ".dsv"],
            ["Code & Configs"] = [".json", ".ini", ".cfg", ".xml", ".toml", ".yaml", ".yml", ".cs", ".py", ".js", ".ts", ".cpp", ".h"]
        };

    private static readonly HashSet<string> ExcludedSystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "$WinREAgent", "System Volume Information", "Recovery",
        "PerfLogs", "MSOCache", "Config.Msi", "WinSxS", "node_modules", ".git", ".venv"
    };

    public static async IAsyncEnumerable<SearchMatch> SearchAsync(
        AdvancedSearchQuery query,
        Action<long>? onScannedCountChanged = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<SearchMatch>(new BoundedChannelOptions(2048)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var extSet = query.Extensions is { Count: > 0 }
            ? query.Extensions
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.StartsWith('.') ? e.Trim() : "." + e.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        Regex? compiledRegex = null;
        string? trimmedQuery = string.IsNullOrWhiteSpace(query.NameQuery) ? null : query.NameQuery.Trim();
        var stringComparison = query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        if (trimmedQuery is not null)
        {
            if (query.UseRegex)
            {
                var regexOpts = RegexOptions.Compiled | (query.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                compiledRegex = new Regex(trimmedQuery, regexOpts, TimeSpan.FromMilliseconds(200));
            }
            else if (trimmedQuery.Contains('*') || trimmedQuery.Contains('?'))
            {
                var pattern = "^" + Regex.Escape(trimmedQuery).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                var regexOpts = RegexOptions.Compiled | (query.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                compiledRegex = new Regex(pattern, regexOpts, TimeSpan.FromMilliseconds(200));
            }
        }

        var producer = Task.Run(async () =>
        {
            long scannedFiles = 0;
            var matchedCount = 0;
            var lastReportedTick = Environment.TickCount64;

            var enumOpts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | (query.IncludeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System),
                RecurseSubdirectories = false
            };

            try
            {
                // Round-robin across all valid roots so multi-drive searches scan C:, D:, E:, etc.
                // fairly instead of exhausting MaxResults on the first drive before touching the rest.
                var activeRoots = new Queue<(string DriveRoot, Stack<string> Stack)>();
                foreach (var root in query.SearchRoots)
                {
                    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    {
                        continue;
                    }

                    var driveRoot = Path.GetPathRoot(root)?.TrimEnd('\\') ?? root;
                    var stack = new Stack<string>();
                    stack.Push(root);
                    activeRoots.Enqueue((driveRoot, stack));
                }

                var foldersEligible = query.IncludeFolders &&
                                      extSet is null &&
                                      (!query.MinSizeBytes.HasValue || query.MinSizeBytes.Value <= 0);

                var initialRootCount = Math.Max(1, activeRoots.Count);
                var perTurnMatchCap = Math.Max(1, Math.Min(64, query.MaxResults / initialRootCount));

                while (activeRoots.Count > 0 && matchedCount < query.MaxResults)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (driveRoot, stack) = activeRoots.Dequeue();

                    // Process a bounded burst of directories/matches per drive turn for good I/O locality + multi-drive fairness
                    var dirsThisTurn = 0;
                    var matchesThisTurn = 0;
                    while (stack.Count > 0 && dirsThisTurn < 16 && matchesThisTurn < perTurnMatchCap && matchedCount < query.MaxResults)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var currentDir = stack.Pop();
                        dirsThisTurn++;

                        var subDirs = new List<string>();
                        var matchesInDir = new List<SearchMatch>();

                        try
                        {
                            var enumerable = new FileSystemEnumerable<bool>(
                                currentDir,
                                (ref FileSystemEntry entry) =>
                                {
                                    if (entry.IsDirectory)
                                    {
                                        var dirName = entry.FileName.ToString();
                                        if (query.ExcludeSystemFolders && ExcludedSystemFolderNames.Contains(dirName))
                                        {
                                            return false;
                                        }

                                        var dirFullPath = entry.ToFullPath();
                                        subDirs.Add(dirFullPath);

                                        if (foldersEligible && matchedCount + matchesInDir.Count < query.MaxResults)
                                        {
                                            var dirMtime = entry.LastWriteTimeUtc;
                                            if (query.ModifiedAfterUtc.HasValue && dirMtime < query.ModifiedAfterUtc.Value) return false;
                                            if (query.ModifiedBeforeUtc.HasValue && dirMtime > query.ModifiedBeforeUtc.Value) return false;

                                            if (MatchesNameQuery(dirName, dirFullPath, trimmedQuery, query.MatchFullPath, compiledRegex, stringComparison))
                                            {
                                                matchesInDir.Add(new SearchMatch(
                                                    Name: dirName,
                                                    FullPath: dirFullPath,
                                                    DirectoryPath: currentDir,
                                                    DriveRoot: driveRoot,
                                                    Extension: "DIR",
                                                    SizeBytes: 0,
                                                    LastWriteUtc: dirMtime,
                                                    IsDirectory: true));
                                            }
                                        }

                                        return false;
                                    }

                                    scannedFiles++;
                                    if (matchedCount + matchesInDir.Count >= query.MaxResults)
                                    {
                                        return false;
                                    }

                                    // 1. Size check (cheapest metadata check)
                                    var len = entry.Length;
                                    if (query.MinSizeBytes.HasValue && len < query.MinSizeBytes.Value) return false;
                                    if (query.MaxSizeBytes.HasValue && len > query.MaxSizeBytes.Value) return false;

                                    // 2. Date check
                                    var mtime = entry.LastWriteTimeUtc;
                                    if (query.ModifiedAfterUtc.HasValue && mtime < query.ModifiedAfterUtc.Value) return false;
                                    if (query.ModifiedBeforeUtc.HasValue && mtime > query.ModifiedBeforeUtc.Value) return false;

                                    // 3. Extension check
                                    var fileName = entry.FileName.ToString();
                                    var ext = Path.GetExtension(fileName);
                                    if (extSet is not null && !extSet.Contains(ext)) return false;

                                    // 4. Name / Path query check
                                    string? fullPath = null;
                                    if (trimmedQuery is not null)
                                    {
                                        fullPath = query.MatchFullPath ? entry.ToFullPath() : null;
                                        if (!MatchesNameQuery(fileName, fullPath ?? fileName, trimmedQuery, query.MatchFullPath, compiledRegex, stringComparison))
                                        {
                                            return false;
                                        }
                                    }

                                    fullPath ??= entry.ToFullPath();
                                    matchesInDir.Add(new SearchMatch(
                                        Name: fileName,
                                        FullPath: fullPath,
                                        DirectoryPath: currentDir,
                                        DriveRoot: driveRoot,
                                        Extension: ext,
                                        SizeBytes: len,
                                        LastWriteUtc: mtime,
                                        IsDirectory: false));
                                    return true;
                                },
                                enumOpts);

                            foreach (var _ in enumerable)
                            {
                                // Enumeration drives the transform callback
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            // Skip inaccessible directory
                        }

                        foreach (var m in matchesInDir)
                        {
                            await channel.Writer.WriteAsync(m, cancellationToken);
                            matchedCount++;
                            matchesThisTurn++;
                            if (matchedCount >= query.MaxResults)
                            {
                                break;
                            }
                        }

                        for (var i = subDirs.Count - 1; i >= 0; i--)
                        {
                            stack.Push(subDirs[i]);
                        }

                        var now = Environment.TickCount64;
                        if (now - lastReportedTick >= 200)
                        {
                            lastReportedTick = now;
                            onScannedCountChanged?.Invoke(scannedFiles);
                        }
                    }

                    if (stack.Count > 0 && matchedCount < query.MaxResults)
                    {
                        activeRoots.Enqueue((driveRoot, stack));
                    }
                }

                onScannedCountChanged?.Invoke(scannedFiles);
            }
            catch (OperationCanceledException)
            {
                // Clean cancellation
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, cancellationToken);

        await foreach (var match in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return match;
        }

        await producer;
    }

    public static async Task<FileTransferSummary> MoveOrCopyFilesAsync(
        IReadOnlyList<string> sourceFiles,
        string destinationDirectory,
        bool moveFiles,
        bool overwriteExisting = false,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);

        // Pre-flight disk space & FAT32 check before transferring any bytes
        long requiredBytes = 0;
        long largestFileBytes = 0;
        var destRoot = Path.GetPathRoot(Path.GetFullPath(destinationDirectory)) ?? string.Empty;
        foreach (var src in sourceFiles)
        {
            if (!File.Exists(src)) continue;
            var sameVol = moveFiles && string.Equals(Path.GetPathRoot(Path.GetFullPath(src)), destRoot, StringComparison.OrdinalIgnoreCase);
            if (sameVol) continue;
            try
            {
                var len = new FileInfo(src).Length;
                requiredBytes += len;
                if (len > largestFileBytes) largestFileBytes = len;
            }
            catch { }
        }

        if (requiredBytes > 0)
        {
            var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(
                destinationDirectory,
                requiredBytes,
                largestFileBytes > 0 ? [largestFileBytes] : null);

            if (!spaceCheck.HasEnoughSpace)
            {
                return new FileTransferSummary(0, 0, sourceFiles.Count, 0, [spaceCheck.SummaryMessage]);
            }
        }

        var succeeded = 0;
        var skipped = 0;
        var failed = 0;
        long totalBytes = 0;
        var errors = new List<string>();
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);

        try
        {
            for (var i = 0; i < sourceFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var src = sourceFiles[i];
                if (Directory.Exists(src))
                {
                    var dirResult = await FileManagementService.CopyOrMoveEntriesAsync(
                        [src],
                        destinationDirectory,
                        isMove: moveFiles,
                        collision: overwriteExisting ? FileCollisionBehavior.Overwrite : FileCollisionBehavior.AutoRename,
                        progress: null,
                        ct: cancellationToken).ConfigureAwait(false);
                    succeeded += dirResult.SucceededCount;
                    skipped += dirResult.SkippedCount;
                    failed += dirResult.FailedCount;
                    errors.AddRange(dirResult.Errors);
                    continue;
                }

                if (!File.Exists(src))
                {
                    skipped++;
                    continue;
                }

                var fileName = Path.GetFileName(src);
                var dest = Path.Combine(destinationDirectory, fileName);

                if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                if (File.Exists(dest) && !overwriteExisting)
                {
                    dest = GetUniqueDestinationPath(destinationDirectory, fileName);
                }

                progress?.Report(new FileTransferProgress(i, sourceFiles.Count, totalBytes, fileName));

                try
                {
                    var srcInfo = new FileInfo(src);
                    var srcSize = srcInfo.Length;
                    var sameVolume = string.Equals(
                        Path.GetPathRoot(src),
                        Path.GetPathRoot(dest),
                        StringComparison.OrdinalIgnoreCase);

                    if (moveFiles && sameVolume)
                    {
                        File.Move(src, dest, overwrite: true);
                        totalBytes += srcSize;
                        succeeded++;
                        continue;
                    }

                    // Safe cross-drive stream copy -> verify -> atomic rename -> clear ReadOnly & delete source (if Move)
                    var tempDest = dest + $".wsmtmp_{Guid.NewGuid():N}";
                    try
                    {
                        long copiedForFile = 0;
                        var lastProgressTick = Environment.TickCount64;
                        await using (var inStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan | FileOptions.Asynchronous))
                        await using (var outStream = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                        {
                            int read;
                            while ((read = await inStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                            {
                                await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                                copiedForFile += read;

                                var nowTick = Environment.TickCount64;
                                if (progress is not null && nowTick - lastProgressTick >= 150)
                                {
                                    lastProgressTick = nowTick;
                                    var pct = srcSize > 0 ? (int)Math.Clamp((copiedForFile * 100L) / srcSize, 0, 100) : 100;
                                    progress.Report(new FileTransferProgress(i, sourceFiles.Count, totalBytes + copiedForFile, $"{fileName} ({pct}%)"));
                                }
                            }
                            await outStream.FlushAsync(cancellationToken);
                        }

                        var destInfo = new FileInfo(tempDest);
                        if (destInfo.Length != srcSize)
                        {
                            throw new IOException($"Size mismatch after copy ({destInfo.Length} != {srcSize}).");
                        }

                        File.SetLastWriteTimeUtc(tempDest, srcInfo.LastWriteTimeUtc);
                        if (File.Exists(dest))
                        {
                            ClearReadOnlyIfSet(dest);
                        }
                        File.Move(tempDest, dest, overwrite: true);

                        if (moveFiles)
                        {
                            ClearReadOnlyIfSet(src);
                            File.Delete(src);
                        }

                        totalBytes += srcSize;
                        succeeded++;
                    }
                    catch (IOException ioEx) when (DiskSpacePreflightService.IsDiskFullException(ioEx))
                    {
                        try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                        errors.Add($"Transfer aborted: destination drive ran out of disk space ({ioEx.Message}).");
                        failed += sourceFiles.Count - i;
                        break;
                    }
                    catch
                    {
                        try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{fileName}: {ex.Message}");
                }
            }

            progress?.Report(new FileTransferProgress(sourceFiles.Count, sourceFiles.Count, totalBytes, "Complete"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new FileTransferSummary(succeeded, skipped, failed, totalBytes, errors);
    }

    /// <summary>
    /// Routes single-path Recycle Bin deletion through FileManagementService's STA-safe
    /// COM IFileOperation engine (with >260-char path support and clean error reporting).
    /// </summary>
    public static bool TryDeleteToRecycleBin(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return false;
        }

        var result = FileManagementService.DeleteToRecycleBin([path]);
        return result.SucceededCount > 0 && result.FailedCount == 0 && !result.ExceededRecycleBinOrAborted;
    }

    /// <summary>
    /// Parses a user size input such as "100" (with dropdown unit) OR "100MB" / "2.5 GB" / "500 KB".
    /// Returns false with a user-facing error message if the text is non-empty and invalid.
    /// </summary>
    public static bool TryParseSizeFilter(string? text, string defaultUnit, out long? bytes, out string? errorMessage)
    {
        bytes = null;
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var trimmed = text.Trim();
        var unit = defaultUnit;

        var match = Regex.Match(trimmed, @"^(?<num>[+-]?\d+(?:[.,]\d+)?)\s*(?<unit>TB|GB|MB|KB|B)?$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            errorMessage = $"Invalid size filter '{trimmed}'. Enter a number (e.g. 100 or 2.5 GB).";
            return false;
        }

        var numPart = match.Groups["num"].Value.Replace(',', '.');
        if (match.Groups["unit"].Success && !string.IsNullOrWhiteSpace(match.Groups["unit"].Value))
        {
            unit = match.Groups["unit"].Value.ToUpperInvariant();
        }

        if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val < 0 || double.IsNaN(val) || double.IsInfinity(val))
        {
            errorMessage = $"Invalid size filter '{trimmed}'. Size must be a non-negative number.";
            return false;
        }

        var mult = unit.ToUpperInvariant() switch
        {
            "KB" => 1024d,
            "MB" => 1024d * 1024d,
            "GB" => 1024d * 1024d * 1024d,
            "TB" => 1024d * 1024d * 1024d * 1024d,
            _ => 1d
        };

        bytes = (long)(val * mult);
        return true;
    }

    /// <summary>
    /// Resolves date presets using local midnight for "Today" so late-night users in negative UTC offsets
    /// see files modified today in their local timezone.
    /// </summary>
    public static (DateTimeOffset? AfterUtc, DateTimeOffset? BeforeUtc) ResolveDatePreset(
        string preset,
        DateTimeOffset? localNowOverride = null)
    {
        var localNow = localNowOverride ?? DateTimeOffset.Now;
        var utcNow = localNow.ToUniversalTime();
        var localMidnightUtc = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, localNow.Offset).ToUniversalTime();

        return preset switch
        {
            "Today" => (localMidnightUtc, null),
            "Last 7 days" => (utcNow.AddDays(-7), null),
            "Last 30 days" => (utcNow.AddDays(-30), null),
            "Last 6 months" => (utcNow.AddMonths(-6), null),
            "Last year" => (utcNow.AddYears(-1), null),
            "Older than 1 year" => (null, utcNow.AddYears(-1)),
            _ => (null, null)
        };
    }

    private static bool MatchesNameQuery(
        string name,
        string fullPath,
        string? trimmedQuery,
        bool matchFullPath,
        Regex? compiledRegex,
        StringComparison stringComparison)
    {
        if (trimmedQuery is null)
        {
            return true;
        }

        var targetText = matchFullPath ? fullPath : name;
        if (compiledRegex is not null)
        {
            try
            {
                return compiledRegex.IsMatch(targetText);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return targetText.Contains(trimmedQuery, stringComparison);
    }

    private static void ClearReadOnlyIfSet(string filePath)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
    }

    private static string GetUniqueDestinationPath(string dir, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem} ({counter++}){ext}");
        }
        while (File.Exists(candidate));

        return candidate;
    }
}
