using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    int MaxResults = 5000);

public sealed record SearchMatch(
    string Name,
    string FullPath,
    string DirectoryPath,
    string DriveRoot,
    string Extension,
    long SizeBytes,
    DateTimeOffset LastWriteUtc);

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
                foreach (var root in query.SearchRoots)
                {
                    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    {
                        continue;
                    }

                    var driveRoot = Path.GetPathRoot(root)?.TrimEnd('\\') ?? root;
                    var stack = new Stack<string>();
                    stack.Push(root);

                    while (stack.Count > 0 && matchedCount < query.MaxResults)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var currentDir = stack.Pop();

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

                                        subDirs.Add(entry.ToFullPath());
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
                                        var targetText = query.MatchFullPath ? (fullPath = entry.ToFullPath()) : fileName;
                                        if (compiledRegex is not null)
                                        {
                                            try
                                            {
                                                if (!compiledRegex.IsMatch(targetText)) return false;
                                            }
                                            catch (RegexMatchTimeoutException)
                                            {
                                                return false;
                                            }
                                        }
                                        else if (!targetText.Contains(trimmedQuery, stringComparison))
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
                                        LastWriteUtc: mtime));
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

                    // Safe cross-drive stream copy -> verify -> atomic rename -> delete source (if Move)
                    var tempDest = dest + ".wsmtmp";
                    try
                    {
                        await using (var inStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan | FileOptions.Asynchronous))
                        await using (var outStream = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                        {
                            int read;
                            while ((read = await inStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                            {
                                await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            }
                            await outStream.FlushAsync(cancellationToken);
                        }

                        var destInfo = new FileInfo(tempDest);
                        if (destInfo.Length != srcSize)
                        {
                            throw new IOException($"Size mismatch after copy ({destInfo.Length} != {srcSize}).");
                        }

                        File.SetLastWriteTimeUtc(tempDest, srcInfo.LastWriteTimeUtc);
                        File.Move(tempDest, dest, overwrite: true);

                        if (moveFiles)
                        {
                            File.Delete(src);
                        }

                        totalBytes += srcSize;
                        succeeded++;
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

    public static bool TryDeleteToRecycleBin(string path)
    {
        if (!OperatingSystem.IsWindows() || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return false;
        }

        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
        };

        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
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

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public nint hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public nint hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
