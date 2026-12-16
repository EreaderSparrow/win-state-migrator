using System.Buffers;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace WinStateMigrator.Core.Services;

public sealed record FileSystemEntryInfo(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsParentLink,
    bool IsHidden,
    bool IsSymlink,
    string UnixMode,
    string WinAttrs,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    string Extension,
    FileAttributes Attributes = FileAttributes.Normal,
    bool IsSystem = false,
    bool IsReadOnly = false);

public sealed record FilePreviewResult(
    string FullPath,
    bool IsBinaryHex,
    bool IsTruncated,
    long TotalBytes,
    string Content,
    string SummaryHeader);

/// <summary>
/// Safe, async, Linux-inspired filesystem inspector for WinState Migrator:
/// - Enumerates directories with Unix-style mode strings (drwxr-xr-x / -rw-r--r-- / lrwxrwxrwx)
/// - Bounded text preview (with line numbers) or automatic xxd-style 16-byte hex+ASCII dump for binary saves
/// - Reparse-point &amp; cloud-placeholder safe
/// - Non-blocking ArrayPool SHA-256 computation
/// </summary>
public static class FileInspectorService
{
    private const int MaxTextPreviewBytes = 128 * 1024; // 128 KB max text preview
    private const int MaxHexPreviewBytes = 4 * 1024;    // 4 KB (256 lines of xxd 16-byte rows)
    private const int MaxLineDisplayLength = 240;

    public static IReadOnlyList<FileSystemEntryInfo> ListDirectory(
        string directoryPath,
        bool showHidden,
        string? filterText = null,
        string sortBy = "Name",
        CancellationToken cancellationToken = default)
    {
        var results = new List<FileSystemEntryInfo>();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return results;
        }

        var dirInfo = new DirectoryInfo(directoryPath);
        if (dirInfo.Parent is not null)
        {
            results.Add(new FileSystemEntryInfo(
                Name: "..",
                FullPath: dirInfo.Parent.FullName,
                IsDirectory: true,
                IsParentLink: true,
                IsHidden: false,
                IsSymlink: false,
                UnixMode: "drwxr-xr-x",
                WinAttrs: "D---",
                SizeBytes: 0,
                LastWriteUtc: SafeGetLastWriteUtc(dirInfo.Parent),
                Extension: string.Empty,
                Attributes: FileAttributes.Directory,
                IsSystem: false,
                IsReadOnly: false));
        }

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        var dirs = new List<FileSystemEntryInfo>();
        var files = new List<FileSystemEntryInfo>();

        try
        {
            foreach (var subDir in dirInfo.EnumerateDirectories("*", enumOpts))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = subDir.Name;
                    var attrs = SafeGetAttributes(subDir, FileAttributes.Directory);
                    var isSystem = (attrs & FileAttributes.System) != 0;
                    var isReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
                    var isHidden = IsHiddenEntry(attrs, name);
                    if (!showHidden && isHidden)
                    {
                        continue;
                    }

                    if (!MatchesFilter(name, filterText))
                    {
                        continue;
                    }

                    var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                    dirs.Add(new FileSystemEntryInfo(
                        Name: name + "/",
                        FullPath: subDir.FullName,
                        IsDirectory: true,
                        IsParentLink: false,
                        IsHidden: isHidden,
                        IsSymlink: isSymlink,
                        UnixMode: FormatUnixMode(attrs, isDirectory: true, string.Empty),
                        WinAttrs: FormatWinAttrs(attrs, isDirectory: true),
                        SizeBytes: 0,
                        LastWriteUtc: SafeGetLastWriteUtc(subDir),
                        Extension: string.Empty,
                        Attributes: attrs,
                        IsSystem: isSystem,
                        IsReadOnly: isReadOnly));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip broken/inaccessible directory entry or junction without aborting remaining entries
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Return accessible directory entries gathered before enumeration error
        }

        try
        {
            foreach (var file in dirInfo.EnumerateFiles("*", enumOpts))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = file.Name;
                    var attrs = SafeGetAttributes(file, FileAttributes.Normal);
                    var isSystem = (attrs & FileAttributes.System) != 0;
                    var isReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
                    var isHidden = IsHiddenEntry(attrs, name);
                    if (!showHidden && isHidden)
                    {
                        continue;
                    }

                    if (!MatchesFilter(name, filterText))
                    {
                        continue;
                    }

                    var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                    var ext = file.Extension;
                    files.Add(new FileSystemEntryInfo(
                        Name: name,
                        FullPath: file.FullName,
                        IsDirectory: false,
                        IsParentLink: false,
                        IsHidden: isHidden,
                        IsSymlink: isSymlink,
                        UnixMode: FormatUnixMode(attrs, isDirectory: false, ext),
                        WinAttrs: FormatWinAttrs(attrs, isDirectory: false),
                        SizeBytes: SafeGetLength(file),
                        LastWriteUtc: SafeGetLastWriteUtc(file),
                        Extension: ext,
                        Attributes: attrs,
                        IsSystem: isSystem,
                        IsReadOnly: isReadOnly));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip inaccessible file entry without aborting remaining files
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Return accessible file entries gathered before enumeration error
        }

        IOrderedEnumerable<FileSystemEntryInfo> sortedDirs = sortBy switch
        {
            "Modified" => dirs.OrderByDescending(d => d.LastWriteUtc).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            _ => dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        };

        IOrderedEnumerable<FileSystemEntryInfo> sortedFiles = sortBy switch
        {
            "Size" => files.OrderByDescending(f => f.SizeBytes).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            "Modified" => files.OrderByDescending(f => f.LastWriteUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            _ => files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        };

        results.AddRange(sortedDirs);
        results.AddRange(sortedFiles);
        return results;
    }

    /// <summary>
    /// Loop-safe, zero-stream recursive directory size calculation using FileSystemEnumerable.
    /// Skips reparse points/symlinks and reads metadata only (never hydrates cloud-offline files).
    /// </summary>
    public static long ComputeDirectorySizeBytes(
        string directoryPath,
        CancellationToken cancellationToken = default,
        int maxDepth = 64)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0;
        }

        try
        {
            var rootAttrs = File.GetAttributes(directoryPath);
            if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }
        }
        catch
        {
            return 0;
        }

        long total = 0;
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((directoryPath, 0));

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, depth) = stack.Pop();

            try
            {
                var enumerable = new FileSystemEnumerable<(long Size, bool IsDir, string? SubPath)>(
                    current,
                    (ref FileSystemEntry entry) =>
                    {
                        if (entry.IsDirectory)
                        {
                            return (0L, true, depth < maxDepth ? entry.ToFullPath() : null);
                        }

                        return (entry.Length, false, null);
                    },
                    enumOpts);

                foreach (var item in enumerable)
                {
                    if (item.IsDir)
                    {
                        if (item.SubPath is not null)
                        {
                            stack.Push((item.SubPath, depth + 1));
                        }
                    }
                    else
                    {
                        total += item.Size;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip inaccessible subdirectories
            }
        }

        return total;
    }

    public static async Task<FilePreviewResult> ReadFilePreviewAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            return new FilePreviewResult(filePath, false, false, 0, "(File does not exist)", "Missing");
        }

        var info = new FileInfo(filePath);
        if (IsCloudOnlyPlaceholder(info.Attributes))
        {
            return new FilePreviewResult(
                filePath,
                false,
                false,
                info.Length,
                "(Cloud-only / Offline placeholder file — skipped auto-preview to avoid triggering cloud download.)",
                "Cloud Offline File");
        }

        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            var totalBytes = fs.Length;
            if (totalBytes == 0)
            {
                return new FilePreviewResult(filePath, false, false, 0, "(Empty file — 0 bytes)", "Empty");
            }

            // Probe first 8 KB to decide Text (UTF-8 / UTF-16 LE / UTF-16 BE) vs Binary (xxd hex dump)
            var probeLen = (int)Math.Min(8192, totalBytes);
            var probe = new byte[probeLen];
            var probeRead = await fs.ReadAsync(probe.AsMemory(0, probeLen), cancellationToken);
            var detectedEncoding = DetectTextEncoding(probe.AsSpan(0, probeRead), out var encodingLabel, out var bomLength);
            var isBinary = detectedEncoding is null;

            if (isBinary)
            {
                var hexLen = Math.Min(MaxHexPreviewBytes, probeRead);
                var hexDump = FormatXxdHexDump(probe.AsSpan(0, hexLen));
                var truncated = totalBytes > hexLen;
                var header = truncated
                    ? $"BINARY (xxd hex preview — first {hexLen:N0} of {totalBytes:N0} bytes)"
                    : $"BINARY (xxd hex dump — {totalBytes:N0} bytes)";
                return new FilePreviewResult(filePath, true, truncated, totalBytes, hexDump, header);
            }

            // Text file: read up to MaxTextPreviewBytes
            var targetLen = (int)Math.Min(MaxTextPreviewBytes, totalBytes);
            byte[] textBytes;
            if (targetLen <= probeRead)
            {
                textBytes = probe[..probeRead];
            }
            else
            {
                textBytes = new byte[targetLen];
                Buffer.BlockCopy(probe, 0, textBytes, 0, probeRead);
                var remaining = targetLen - probeRead;
                var extraRead = await fs.ReadAsync(textBytes.AsMemory(probeRead, remaining), cancellationToken);
                if (probeRead + extraRead < targetLen)
                {
                    Array.Resize(ref textBytes, probeRead + extraRead);
                }
            }

            var rawText = detectedEncoding!.GetString(textBytes, bomLength, Math.Max(0, textBytes.Length - bomLength));
            var numbered = FormatNumberedText(rawText);
            var isTruncated = totalBytes > textBytes.Length;
            var textHeader = isTruncated
                ? $"TEXT ({encodingLabel} — showing first {textBytes.Length:N0} of {totalBytes:N0} bytes)"
                : $"TEXT ({encodingLabel} — {totalBytes:N0} bytes)";

            return new FilePreviewResult(filePath, false, isTruncated, totalBytes, numbered, textHeader);
        }
        catch (Exception ex)
        {
            return new FilePreviewResult(filePath, false, false, 0, $"(Cannot preview file: {ex.Message})", "Unreadable");
        }
    }

    private const FileAttributes RecallOnDataAccessAttribute = (FileAttributes)0x00400000;
    private const FileAttributes RecallOnOpenAttribute = (FileAttributes)0x00040000;

    public static bool IsCloudOnlyPlaceholder(FileAttributes attrs) =>
        (attrs & (FileAttributes.Offline | RecallOnDataAccessAttribute | RecallOnOpenAttribute)) != 0;

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if (IsCloudOnlyPlaceholder(attrs))
            {
                throw new InvalidOperationException("Cloud-only / Offline placeholder file — skipped SHA-256 to avoid triggering a cloud download.");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Continue if attribute lookup fails
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                65536,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            int bytesRead;
            while ((bytesRead = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                hasher.AppendData(buffer, 0, bytesRead);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string FormatXxdHexDump(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 5);
        for (var offset = 0; offset < data.Length; offset += 16)
        {
            sb.AppendFormat("{0:x8}: ", offset);

            for (var i = 0; i < 16; i++)
            {
                if (offset + i < data.Length)
                {
                    sb.AppendFormat("{0:x2}", data[offset + i]);
                }
                else
                {
                    sb.Append("  ");
                }

                if (i % 2 == 1)
                {
                    sb.Append(' ');
                }
            }

            sb.Append(' ');
            for (var i = 0; i < 16 && offset + i < data.Length; i++)
            {
                var b = data[offset + i];
                sb.Append(b >= 32 && b <= 126 ? (char)b : '.');
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string FormatNumberedText(string rawText)
    {
        var sb = new StringBuilder(rawText.Length + 512);
        using var sr = new StringReader(rawText);
        string? line;
        var lineNum = 1;
        while ((line = sr.ReadLine()) is not null && lineNum <= 800)
        {
            if (line.Length > MaxLineDisplayLength)
            {
                line = line[..MaxLineDisplayLength] + " …";
            }

            sb.AppendFormat("{0,4} │ {1}", lineNum++, line);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static Encoding? DetectTextEncoding(ReadOnlySpan<byte> probe, out string encodingLabel, out int bomLength)
    {
        encodingLabel = "UTF-8";
        bomLength = 0;

        if (probe.IsEmpty)
        {
            return Encoding.UTF8;
        }

        // UTF-8 BOM
        if (probe.Length >= 3 && probe[0] == 0xEF && probe[1] == 0xBB && probe[2] == 0xBF)
        {
            encodingLabel = "UTF-8";
            bomLength = 3;
            return LooksBinary(probe[3..]) ? null : Encoding.UTF8;
        }

        // UTF-16 LE BOM (e.g., Windows .reg files, PowerShell exports)
        if (probe.Length >= 2 && probe[0] == 0xFF && probe[1] == 0xFE)
        {
            // Exclude UTF-32 LE BOM (FF FE 00 00)
            if (!(probe.Length >= 4 && probe[2] == 0x00 && probe[3] == 0x00))
            {
                encodingLabel = "UTF-16 LE";
                bomLength = 2;
                return Encoding.Unicode;
            }
        }

        // UTF-16 BE BOM
        if (probe.Length >= 2 && probe[0] == 0xFE && probe[1] == 0xFF)
        {
            encodingLabel = "UTF-16 BE";
            bomLength = 2;
            return Encoding.BigEndianUnicode;
        }

        // Heuristic for BOM-less UTF-16 LE text (printable ASCII in even bytes, 0x00 in odd bytes)
        if (probe.Length >= 8)
        {
            var pairs = Math.Min(probe.Length / 2, 256);
            var zeroOdd = 0;
            var zeroEven = 0;
            var printableEven = 0;
            for (var i = 0; i < pairs; i++)
            {
                var even = probe[i * 2];
                var odd = probe[i * 2 + 1];
                if (odd == 0) zeroOdd++;
                if (even == 0) zeroEven++;
                if ((even >= 32 && even <= 126) || even is 9 or 10 or 13) printableEven++;
            }

            if (zeroOdd >= pairs * 0.65 && zeroEven <= pairs * 0.05 && printableEven >= pairs * 0.65)
            {
                encodingLabel = "UTF-16 LE";
                bomLength = 0;
                return Encoding.Unicode;
            }
        }

        return LooksBinary(probe) ? null : Encoding.UTF8;
    }

    private static bool LooksBinary(ReadOnlySpan<byte> probe)
    {
        if (probe.IsEmpty)
        {
            return false;
        }

        var controlCount = 0;
        for (var i = 0; i < probe.Length; i++)
        {
            var b = probe[i];
            if (b == 0)
            {
                return true;
            }

            if (b < 9 || (b > 13 && b < 32))
            {
                controlCount++;
            }
        }

        return controlCount > probe.Length * 0.15;
    }

    private static string FormatUnixMode(FileAttributes attrs, bool isDirectory, string ext)
    {
        var typeChar = (attrs & FileAttributes.ReparsePoint) != 0
            ? 'l'
            : isDirectory ? 'd' : '-';
        var isReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
        var isExec = isDirectory ||
                     ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase);

        var w = isReadOnly ? '-' : 'w';
        var x = isExec ? 'x' : '-';
        return $"{typeChar}r{w}{x}r-{x}r-{x}";
    }

    private static string FormatWinAttrs(FileAttributes attrs, bool isDirectory)
    {
        var d = isDirectory ? 'D' : '-';
        var r = (attrs & FileAttributes.ReadOnly) != 0 ? 'R' : '-';
        var h = (attrs & FileAttributes.Hidden) != 0 ? 'H' : '-';
        var s = (attrs & FileAttributes.System) != 0 ? 'S' : '-';
        return $"{d}{r}{h}{s}";
    }

    private static bool MatchesFilter(string name, string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return true;
        }

        return name.Contains(filterText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHiddenEntry(FileAttributes attrs, string name) =>
        (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
        name.StartsWith('.');

    private static FileAttributes SafeGetAttributes(FileSystemInfo info, FileAttributes fallback)
    {
        try
        {
            var attrs = info.Attributes;
            return attrs == (FileAttributes)(-1) ? fallback : attrs;
        }
        catch
        {
            return fallback;
        }
    }

    private static long SafeGetLength(FileInfo file)
    {
        try { return file.Length; } catch { return 0; }
    }

    private static DateTimeOffset SafeGetLastWriteUtc(FileSystemInfo info)
    {
        try { return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero); } catch { return DateTimeOffset.MinValue; }
    }
}
