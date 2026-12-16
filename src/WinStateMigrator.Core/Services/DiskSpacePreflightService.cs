using System.Runtime.InteropServices;

namespace WinStateMigrator.Core.Services;

public sealed record SpaceRequirementPart(
    string Label,
    long RequiredBytes,
    int FileCount);

public sealed record DiskSpaceCheckResult(
    bool HasEnoughSpace,
    bool IsTightSpace,
    string TargetRoot,
    long AvailableBytes,
    long EstimatedRequiredBytes,
    long SafetyBufferBytes,
    long ShortfallBytes,
    string DriveFormat,
    int OversizedFat32FileCount,
    string SummaryMessage);

/// <summary>
/// Pre-flight disk-space validator and disk-full exception detector.
/// Uses Win32 GetDiskFreeSpaceExW (supporting local drives, mount points, and UNC shares)
/// so backup, combine, and restore operations verify available capacity BEFORE writing a single byte.
/// </summary>
public static class DiskSpacePreflightService
{
    private const int HResultErrorDiskFull = unchecked((int)0x80070070);
    private const int HResultErrorHandleDiskFull = unchecked((int)0x80070027);
    private const long Fat32MaxFileBytes = 4_294_967_295L; // 4 GiB - 1 byte
    private const long MinSafetyBufferBytes = 64L * 1024 * 1024; // 64 MB minimum headroom
    private const long MaxSafetyBufferBytes = 512L * 1024 * 1024; // 512 MB cap on safety headroom

    /// <summary>
    /// Checks whether the volume hosting <paramref name="destinationPath"/> has enough free space
    /// for <paramref name="estimatedRequiredBytes"/> plus a safety buffer (10%, clamped 64–512 MB).
    /// </summary>
    public static DiskSpaceCheckResult CheckDestinationSpace(
        string destinationPath,
        long estimatedRequiredBytes,
        IEnumerable<long>? individualFileSizes = null,
        long? availableBytesOverride = null,
        string? driveFormatOverride = null)
    {
        var normalized = string.IsNullOrWhiteSpace(destinationPath)
            ? string.Empty
            : Path.GetFullPath(destinationPath);
        var root = string.IsNullOrWhiteSpace(normalized)
            ? string.Empty
            : (Path.GetPathRoot(normalized) ?? normalized);

        long availableBytes;
        string driveFormat = driveFormatOverride ?? "Unknown";

        if (availableBytesOverride.HasValue)
        {
            availableBytes = availableBytesOverride.Value;
        }
        else if (!TryGetAvailableFreeSpace(normalized, out availableBytes))
        {
            return new DiskSpaceCheckResult(
                HasEnoughSpace: true,
                IsTightSpace: false,
                TargetRoot: root,
                AvailableBytes: -1,
                EstimatedRequiredBytes: Math.Max(0, estimatedRequiredBytes),
                SafetyBufferBytes: 0,
                ShortfallBytes: 0,
                DriveFormat: driveFormat,
                OversizedFat32FileCount: 0,
                SummaryMessage: $"Could not query free space for '{root}'.");
        }

        if (driveFormatOverride is null && !string.IsNullOrWhiteSpace(root))
        {
            try
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                {
                    driveFormat = di.DriveFormat;
                }
            }
            catch
            {
                // Ignore DriveInfo failure on UNC/virtual paths
            }
        }

        var required = Math.Max(0, estimatedRequiredBytes);
        var safetyBuffer = required == 0
            ? 0
            : Math.Clamp(required / 10, MinSafetyBufferBytes, MaxSafetyBufferBytes);
        var totalNeeded = required + safetyBuffer;
        var hasEnough = availableBytes >= totalNeeded;
        var shortfall = hasEnough ? 0 : (totalNeeded - availableBytes);
        var isTight = hasEnough && (availableBytes - required) < (1024L * 1024 * 1024); // < 1 GB left after op

        var fat32Oversized = 0;
        if (driveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && individualFileSizes is not null)
        {
            fat32Oversized = individualFileSizes.Count(sz => sz > Fat32MaxFileBytes);
        }

        string summary;
        if (!hasEnough)
        {
            summary =
                $"Not enough free space on {root}!\n" +
                $"• Estimated needed: {FormatBytes(required)} (+ {FormatBytes(safetyBuffer)} safety headroom = {FormatBytes(totalNeeded)})\n" +
                $"• Available free space on {root}: {FormatBytes(availableBytes)}\n" +
                $"• Short by: {FormatBytes(shortfall)}";
        }
        else if (fat32Oversized > 0)
        {
            summary =
                $"Drive {root} uses FAT32, which cannot store files larger than 4 GB ({fat32Oversized} file(s) exceed 4 GB). Use an NTFS or exFAT drive.";
        }
        else
        {
            summary = $"Free on {root}: {FormatBytes(availableBytes)} (needed ~{FormatBytes(required)})";
        }

        return new DiskSpaceCheckResult(
            HasEnoughSpace: hasEnough && fat32Oversized == 0,
            IsTightSpace: isTight,
            TargetRoot: root,
            AvailableBytes: availableBytes,
            EstimatedRequiredBytes: required,
            SafetyBufferBytes: safetyBuffer,
            ShortfallBytes: shortfall,
            DriveFormat: driveFormat,
            OversizedFat32FileCount: fat32Oversized,
            SummaryMessage: summary);
    }

    /// <summary>
    /// Validates aggregate free space across multiple per-instance backup parts (and an optional
    /// combined copy) before writing any bytes to disk.
    /// </summary>
    public static DiskSpaceCheckResult CheckAggregateDestinationSpace(
        string destinationPath,
        IReadOnlyList<SpaceRequirementPart> parts,
        bool includeCombinedCopy,
        out List<string> breakdownLines,
        IEnumerable<long>? individualFileSizes = null,
        long? availableBytesOverride = null,
        string? driveFormatOverride = null)
    {
        breakdownLines = new List<string>();
        long totalInstanceBytes = 0;

        foreach (var part in parts)
        {
            var bytes = Math.Max(0L, part.RequiredBytes);
            totalInstanceBytes += bytes;
            breakdownLines.Add($"• {part.Label}: {FormatBytes(bytes)} ({part.FileCount:N0} files)");
        }

        long totalRequired = totalInstanceBytes;
        if (includeCombinedCopy && parts.Count >= 2)
        {
            totalRequired += totalInstanceBytes;
            breakdownLines.Add($"• Combined unified backup copy: up to {FormatBytes(totalInstanceBytes)}");
        }

        return CheckDestinationSpace(
            destinationPath,
            totalRequired,
            individualFileSizes,
            availableBytesOverride,
            driveFormatOverride);
    }

    public static bool TryGetAvailableFreeSpace(string path, out long availableBytes)
    {
        availableBytes = 0;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var probe = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                probe = parent;
            }

            if (string.IsNullOrEmpty(probe))
            {
                probe = Path.GetPathRoot(Path.GetFullPath(path));
            }

            if (string.IsNullOrEmpty(probe))
            {
                return false;
            }

            if (OperatingSystem.IsWindows() &&
                GetDiskFreeSpaceExW(probe, out var freeBytesAvailable, out _, out _))
            {
                availableBytes = (long)Math.Min(freeBytesAvailable, (ulong)long.MaxValue);
                return true;
            }

            var root = Path.GetPathRoot(probe);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                {
                    availableBytes = di.AvailableFreeSpace;
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Detects Win32 ERROR_DISK_FULL (0x80070070) or ERROR_HANDLE_DISK_FULL (0x80070027)
    /// anywhere in the exception chain so engines abort immediately instead of flooding retries/logs.
    /// </summary>
    public static bool IsDiskFullException(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is IOException ioEx)
            {
                var hr = ioEx.HResult;
                if (hr == HResultErrorDiskFull || hr == HResultErrorHandleDiskFull)
                {
                    return true;
                }

                var msg = ioEx.Message;
                if (msg.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("disk is full", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("no space left on device", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            ex = ex.InnerException;
        }

        return false;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "Unknown";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}
