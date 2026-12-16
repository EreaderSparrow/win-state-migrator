using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WinStateMigrator.Core.Models;

[assembly: InternalsVisibleTo("WinStateMigrator.Core.Tests")]

namespace WinStateMigrator.Core.Services;

public enum FileCollisionBehavior
{
    AutoRename,
    Overwrite,
    Skip
}

public enum ArchiveFormat
{
    Zip,
    SevenZip
}

public sealed record FileOperationBatchResult(
    int SucceededCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<string> CreatedOrUpdatedPaths,
    IReadOnlyList<string> Errors,
    bool ExceededRecycleBinOrAborted = false);

public sealed record LockingProcessInfo(
    int ProcessId,
    string ApplicationName,
    string ExecutableOrServiceName);

public sealed record FilePropertiesReport(
    string DisplayName,
    string FullPath,
    string ParentDirectory,
    bool IsMultiSelection,
    int ItemCount,
    int FileCount,
    int DirectoryCount,
    bool IsDirectory,
    bool IsSymlink,
    string? LinkTarget,
    long LogicalSizeBytes,
    long SizeOnDiskBytes,
    DateTimeOffset? CreatedUtc,
    DateTimeOffset? ModifiedUtc,
    DateTimeOffset? AccessedUtc,
    FileAttributes Attributes,
    bool IsReadOnly,
    bool IsHidden,
    bool IsSystem,
    bool IsArchive,
    bool IsCompressed,
    bool IsEncrypted);

/// <summary>
/// Thread-safe Win32 &amp; .NET 9 filesystem engine for Module 1 (File Explorer):
/// - Soft-delete via COM IFileOperation (STA-safe, &gt;260-char path support) with SHFileOperationW fallback
/// - Permanent recursive delete (clears ReadOnly on .git objects, never follows directory junctions)
/// - Case-only NTFS rename via 2-step move, collision-free creation &amp; duplication
/// - ArrayPool 1 MB streamed copy / cross-drive verified move with cycle &amp; same-folder guards
/// - True NTFS Size-on-Disk inspection (GetCompressedFileSizeW + GetDiskFreeSpaceW)
/// - Archive compression &amp; Zip-Slip-safe extraction (.zip via ZipArchive, .7z/other via 7z.exe or tar.exe)
/// </summary>
public static class FileManagementService
{
    private const int CopyBufferSizeBytes = 1024 * 1024; // 1 MB
    private const long ProgressReportIntervalMs = 65;

    private const FileAttributes PreservedFileAttributesMask =
        FileAttributes.ReadOnly |
        FileAttributes.Hidden |
        FileAttributes.System |
        FileAttributes.Archive |
        FileAttributes.NotContentIndexed;

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> SupportedArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst", ".rar"
    };

    private static readonly HashSet<string> DiskImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".img", ".vhd", ".vhdx"
    };

    // ─── Validation & Safety Guards ───────────────────────────────────────────

    public static bool IsValidFileName(string? name) => IsValidFileName(name, out _);

    public static bool IsValidFileName(string? name, out string? errorReason)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            errorReason = "Filename cannot be empty or whitespace.";
            return false;
        }

        if (name is "." or "..")
        {
            errorReason = "'.' and '..' are reserved navigation names.";
            return false;
        }

        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            errorReason = "Windows filenames cannot end with a period or space.";
            return false;
        }

        if (name.IndexOfAny(InvalidFileNameChars) >= 0 || name.Contains('/') || name.Contains('\\'))
        {
            errorReason = "Filename contains invalid characters (\\ / : * ? \" < > | or control chars).";
            return false;
        }

        var dotIndex = name.IndexOf('.');
        var baseStem = (dotIndex >= 0 ? name[..dotIndex] : name).TrimEnd();
        if (ReservedWindowsDeviceNames.Contains(baseStem))
        {
            errorReason = $"'{baseStem.ToUpperInvariant()}' is a reserved Windows device name.";
            return false;
        }

        errorReason = null;
        return true;
    }

    private static bool TryNormalizeTargetPath(
        string? rawPath,
        bool allowDriveRoot,
        out string fullPath,
        out string? errorReason)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorReason = "Path cannot be empty.";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed is "." or ".." ||
            trimmed.EndsWith("\\..", StringComparison.Ordinal) ||
            trimmed.EndsWith("/..", StringComparison.Ordinal) ||
            trimmed.EndsWith("\\.", StringComparison.Ordinal) ||
            trimmed.EndsWith("/.", StringComparison.Ordinal))
        {
            errorReason = $"Refusing operation on relative navigation entry '{trimmed}'.";
            return false;
        }

        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex)
        {
            errorReason = $"Invalid path '{trimmed}': {ex.Message}";
            return false;
        }

        if (!allowDriveRoot && IsDriveOrShareRoot(fullPath))
        {
            errorReason = $"Refusing destructive or rename operation on drive root '{fullPath}'.";
            return false;
        }

        errorReason = null;
        return true;
    }

    private static bool IsDriveOrShareRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        return string.Equals(
            Path.TrimEndingDirectorySeparator(root),
            Path.TrimEndingDirectorySeparator(fullPath),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool EntryExistsOnDisk(string fullPath) =>
        TryGetEntryAttributes(fullPath, out _);

    private static bool TryGetEntryAttributes(string fullPath, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(fullPath);
            return attributes != (FileAttributes)(-1);
        }
        catch
        {
            attributes = default;
            return false;
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private static string EnsureExtendedPathPrefix(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + path[2..];
        }

        return @"\\?\" + path;
    }

    private static string StripExtendedPathPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path[4..];
        }

        return path;
    }

    // ─── Mounted Disk Image & Process Lock Diagnostics ──────────────────────

    public static bool CanOpenExclusively(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return true;
        }

        try
        {
            var cleanPath = Path.GetFullPath(filePath);
            if (!File.Exists(cleanPath))
            {
                return true;
            }

            using var fs = new FileStream(
                cleanPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return true;
        }
    }

    public static List<string> FindCandidateDiskImages(IReadOnlyList<string> targetPaths)
    {
        var results = new List<string>();
        if (targetPaths is null || targetPaths.Count == 0)
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in targetPaths)
        {
            if (!TryNormalizeTargetPath(raw, allowDriveRoot: true, out var fullPath, out _))
            {
                continue;
            }

            if (File.Exists(fullPath))
            {
                if (IsDiskImagePath(fullPath) && !CanOpenExclusively(fullPath) && seen.Add(fullPath))
                {
                    results.Add(fullPath);
                }
                continue;
            }

            if (!Directory.Exists(fullPath))
            {
                continue;
            }

            foreach (var file in EnumerateFilesSafeNoJunctionFollow(fullPath, maxFiles: 20000))
            {
                if (IsDiskImagePath(file) && !CanOpenExclusively(file) && seen.Add(file))
                {
                    results.Add(file);
                }
            }
        }

        return results;
    }

    public static bool TryUnmountVirtualDiskImage(string imagePath, out string message)
    {
        if (!OperatingSystem.IsWindows())
        {
            message = "Virtual disk unmounting is only supported on Windows.";
            return false;
        }

        if (!TryNormalizeTargetPath(imagePath, allowDriveRoot: false, out var fullPath, out var pathError))
        {
            message = pathError ?? "Invalid disk image path.";
            return false;
        }

        fullPath = StripExtendedPathPrefix(fullPath);
        if (!File.Exists(fullPath))
        {
            message = $"Disk image not found: '{fullPath}'.";
            return false;
        }

        var fileName = Path.GetFileName(fullPath);

        // 1. Try native Win32 virtdisk.dll first
        if (TryDetachViaVirtDisk(fullPath, out var virtDiskError))
        {
            if (WaitForExclusiveAccess(fullPath, timeoutMs: 800))
            {
                message = $"Unmounted virtual disk '{fileName}' via virtdisk.dll.";
                LiveTerminalBus.Success(message);
                return true;
            }
        }

        // 2. Fallback to PowerShell Storage module (handles Microsoft ISO mounts cleanly without elevation)
        var escapedPath = fullPath.Replace("'", "''", StringComparison.Ordinal);
        var psCommand = $"Dismount-DiskImage -ImagePath '{escapedPath}' -ErrorAction Stop";
        LiveTerminalBus.Command($"powershell.exe -NoProfile -NonInteractive -Command \"{psCommand}\"");

        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psCommand);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                message = string.IsNullOrEmpty(virtDiskError)
                    ? $"Failed to launch PowerShell to unmount '{fileName}'."
                    : $"Could not unmount '{fileName}': {virtDiskError}";
                return false;
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(6000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                message = $"Timed out while unmounting '{fileName}'.";
                LiveTerminalBus.Warn(message);
                return false;
            }

            Task.WaitAll([stdoutTask, stderrTask], 1500);
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result.Trim() : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : string.Empty;

            if (!string.IsNullOrWhiteSpace(stdout))
            {
                LiveTerminalBus.Output(stdout);
            }

            if (proc.ExitCode == 0)
            {
                if (WaitForExclusiveAccess(fullPath, timeoutMs: 800))
                {
                    message = $"Unmounted virtual disk '{fileName}'.";
                    LiveTerminalBus.Success(message);
                    return true;
                }

                message = $"Dismounted '{fileName}', but another process still holds an open handle to it.";
                LiveTerminalBus.Warn(message);
                return false;
            }

            var errDetail = !string.IsNullOrWhiteSpace(stderr)
                ? stderr
                : (!string.IsNullOrWhiteSpace(virtDiskError) ? virtDiskError : $"Exit code {proc.ExitCode}");
            message = $"Could not unmount '{fileName}': {errDetail}";
            LiveTerminalBus.Error(message);
            return false;
        }
        catch (Exception ex)
        {
            message = $"Could not unmount '{fileName}': {ex.Message}";
            LiveTerminalBus.Error(message);
            return false;
        }
    }

    public static List<LockingProcessInfo> DetectLockingProcesses(IReadOnlyList<string> targetPaths)
    {
        var results = new List<LockingProcessInfo>();
        if (!OperatingSystem.IsWindows() || targetPaths is null || targetPaths.Count == 0)
        {
            return results;
        }

        var lockedFiles = CollectLockedFiles(targetPaths, maxFiles: 32);
        if (lockedFiles.Count == 0)
        {
            return results;
        }

        uint sessionHandle = 0;
        var sessionStarted = false;
        try
        {
            var sessionKey = new char[33];
            if (RmStartSession(out sessionHandle, 0, sessionKey) != 0)
            {
                return results;
            }

            sessionStarted = true;
            var fileArray = lockedFiles.ToArray();
            if (RmRegisterResources(sessionHandle, (uint)fileArray.Length, fileArray, 0, 0, 0, 0) != 0)
            {
                return results;
            }

            uint procInfoNeeded = 0;
            uint procInfoCount = 0;
            uint rebootReasons = 0;

            var status = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, null, ref rebootReasons);
            if (status == ERROR_MORE_DATA && procInfoNeeded > 0)
            {
                for (var attempt = 0; attempt < 3 && status == ERROR_MORE_DATA && procInfoNeeded > 0; attempt++)
                {
                    var buffer = new RM_PROCESS_INFO[procInfoNeeded];
                    procInfoCount = procInfoNeeded;
                    status = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, buffer, ref rebootReasons);
                    if (status == 0)
                    {
                        var seenPids = new HashSet<int>();
                        for (var i = 0; i < procInfoCount && i < buffer.Length; i++)
                        {
                            var info = buffer[i];
                            var pid = unchecked((int)info.Process.dwProcessId);
                            if (pid <= 0 || !seenPids.Add(pid))
                            {
                                continue;
                            }

                            var appName = (info.strAppName ?? string.Empty).Trim('\0', ' ');
                            var svcOrExe = (info.strServiceShortName ?? string.Empty).Trim('\0', ' ');
                            if (string.IsNullOrWhiteSpace(svcOrExe) || string.IsNullOrWhiteSpace(appName))
                            {
                                ResolveProcessFallbackInfo(pid, ref appName, ref svcOrExe);
                            }

                            if (string.IsNullOrWhiteSpace(appName))
                            {
                                appName = $"Process {pid}";
                            }

                            results.Add(new LockingProcessInfo(pid, appName, svcOrExe));
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
            // Defensive: Restart Manager queries must never throw to callers
        }
        finally
        {
            if (sessionStarted)
            {
                try { _ = RmEndSession(sessionHandle); } catch { }
            }
        }

        return results;
    }

    public static bool HasAnyLockedFiles(IReadOnlyList<string> targetPaths) =>
        CollectLockedFiles(targetPaths, maxFiles: 1).Count > 0;

    private static List<string> CollectLockedFiles(IReadOnlyList<string> targetPaths, int maxFiles)
    {
        var lockedFiles = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in targetPaths)
        {
            if (lockedFiles.Count >= maxFiles)
            {
                break;
            }

            if (!TryNormalizeTargetPath(raw, allowDriveRoot: true, out var fullPath, out _))
            {
                continue;
            }

            fullPath = StripExtendedPathPrefix(fullPath);

            if (File.Exists(fullPath))
            {
                if (!CanOpenExclusively(fullPath) && seen.Add(fullPath))
                {
                    lockedFiles.Add(fullPath);
                }
                continue;
            }

            if (!Directory.Exists(fullPath))
            {
                continue;
            }

            foreach (var file in EnumerateFilesSafeNoJunctionFollow(fullPath, maxFiles: 20000))
            {
                if (!CanOpenExclusively(file) && seen.Add(file))
                {
                    lockedFiles.Add(file);
                    if (lockedFiles.Count >= maxFiles)
                    {
                        break;
                    }
                }
            }
        }

        return lockedFiles;
    }

    private static IEnumerable<string> EnumerateFilesSafeNoJunctionFollow(string rootDir, int maxFiles)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        var yielded = 0;

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0 && yielded < maxFiles)
        {
            var dir = stack.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", enumOpts);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
                yielded++;
                if (yielded >= maxFiles)
                {
                    yield break;
                }
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir, "*", enumOpts);
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                try
                {
                    if (TryGetEntryAttributes(subDir, out var attrs) && (attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                    stack.Push(subDir);
                }
                catch
                {
                }
            }
        }
    }

    private static bool IsDiskImagePath(string filePath) =>
        DiskImageExtensions.Contains(Path.GetExtension(filePath));

    private static bool WaitForExclusiveAccess(string filePath, int timeoutMs = 800)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (CanOpenExclusively(filePath))
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return CanOpenExclusively(filePath);
    }

    private static bool TryDetachViaVirtDisk(string fullPath, out string? errorMessage)
    {
        errorMessage = null;
        var ext = Path.GetExtension(fullPath);

        var preferredStorageType = ext.ToLowerInvariant() switch
        {
            ".iso" => new VIRTUAL_STORAGE_TYPE { DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_ISO, VendorId = VirtualStorageTypeVendorMicrosoft },
            ".vhd" => new VIRTUAL_STORAGE_TYPE { DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHD, VendorId = VirtualStorageTypeVendorMicrosoft },
            ".vhdx" => new VIRTUAL_STORAGE_TYPE { DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX, VendorId = VirtualStorageTypeVendorMicrosoft },
            _ => new VIRTUAL_STORAGE_TYPE { DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN, VendorId = Guid.Empty }
        };

        var unknownStorageType = new VIRTUAL_STORAGE_TYPE
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN,
            VendorId = Guid.Empty
        };

        (VIRTUAL_STORAGE_TYPE StorageType, uint AccessMask)[] attempts =
        [
            (preferredStorageType, VIRTUAL_DISK_ACCESS_DETACH),
            (unknownStorageType, VIRTUAL_DISK_ACCESS_DETACH),
            (preferredStorageType, VIRTUAL_DISK_ACCESS_ALL),
            (unknownStorageType, VIRTUAL_DISK_ACCESS_ALL)
        ];

        uint lastError = 0;
        foreach (var (storageType, accessMask) in attempts)
        {
            var st = storageType;
            var openCode = OpenVirtualDisk(ref st, fullPath, accessMask, 0, nint.Zero, out var handle);
            using (handle)
            {
                if (openCode != 0 || handle.IsInvalid)
                {
                    lastError = openCode;
                    continue;
                }

                var detachCode = DetachVirtualDisk(handle, 0, 0);
                if (detachCode == 0)
                {
                    return true;
                }

                lastError = detachCode;
            }
        }

        if (lastError != 0)
        {
            errorMessage = new Win32Exception(unchecked((int)lastError)).Message;
        }

        return false;
    }

    private static void ResolveProcessFallbackInfo(int pid, ref string appName, ref string svcOrExe)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (string.IsNullOrWhiteSpace(appName))
            {
                appName = proc.ProcessName;
            }

            if (string.IsNullOrWhiteSpace(svcOrExe))
            {
                try
                {
                    svcOrExe = proc.MainModule?.FileName ?? proc.ProcessName;
                }
                catch
                {
                    svcOrExe = proc.ProcessName;
                }
            }
        }
        catch
        {
        }
    }

    // ─── Delete & Recycle Bin Restore Operations ──────────────────────────────

    /// <summary>
    /// Restores recently deleted files/folders back out of the current user's Windows Recycle Bin
    /// ($Recycle.Bin\&lt;SID&gt;\$I* / $R* pairs) to support Ctrl+Z Undo after Recycle Bin deletion.
    /// </summary>
    public static FileOperationBatchResult RestoreFromRecycleBin(IReadOnlyList<string> originalPaths)
    {
        if (!OperatingSystem.IsWindows() || originalPaths is null || originalPaths.Count == 0)
        {
            return new FileOperationBatchResult(0, 0, 0, [], []);
        }

        string? userSid;
        try
        {
            userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        }
        catch
        {
            userSid = null;
        }

        if (string.IsNullOrWhiteSpace(userSid))
        {
            return new FileOperationBatchResult(0, 0, originalPaths.Count, [], ["Could not resolve current user SID for Recycle Bin restore."]);
        }

        var succeeded = 0;
        var failed = 0;
        var restoredPaths = new List<string>();
        var errors = new List<string>();

        foreach (var rawPath in originalPaths)
        {
            try
            {
                var fullOrig = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
                var driveRoot = Path.GetPathRoot(fullOrig);
                if (string.IsNullOrWhiteSpace(driveRoot))
                {
                    failed++;
                    errors.Add($"Invalid path: '{rawPath}'.");
                    continue;
                }

                var binDir = Path.Combine(driveRoot, "$Recycle.Bin", userSid);
                if (!Directory.Exists(binDir))
                {
                    failed++;
                    errors.Add($"Recycle Bin folder not found for '{driveRoot}'.");
                    continue;
                }

                string? bestMetaFile = null;
                long bestDeleteTicks = long.MinValue;

                foreach (var metaFile in Directory.EnumerateFiles(binDir, "$I*"))
                {
                    if (!TryParseRecycleBinInfoFile(metaFile, out var parsedOrigPath, out var deleteFileTime))
                    {
                        continue;
                    }

                    var normalizedParsed = Path.TrimEndingDirectorySeparator(parsedOrigPath);
                    if (string.Equals(normalizedParsed, fullOrig, StringComparison.OrdinalIgnoreCase) &&
                        deleteFileTime >= bestDeleteTicks)
                    {
                        bestDeleteTicks = deleteFileTime;
                        bestMetaFile = metaFile;
                    }
                }

                if (bestMetaFile is null)
                {
                    failed++;
                    errors.Add($"Could not find '{Path.GetFileName(fullOrig)}' in the Recycle Bin (it may have been emptied or already restored).");
                    continue;
                }

                var metaName = Path.GetFileName(bestMetaFile);
                var payloadPath = Path.Combine(binDir, "$R" + metaName[2..]);
                var isDir = Directory.Exists(payloadPath);
                var isFile = File.Exists(payloadPath);

                if (!isDir && !isFile)
                {
                    failed++;
                    errors.Add($"Recycle Bin payload missing for '{Path.GetFileName(fullOrig)}'.");
                    continue;
                }

                var parentDir = Path.GetDirectoryName(fullOrig);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                var destPath = fullOrig;
                if (File.Exists(destPath) || Directory.Exists(destPath))
                {
                    destPath = GenerateUniquePath(parentDir ?? driveRoot, Path.GetFileName(fullOrig), isDir, "{0} ({1})");
                }

                if (isDir)
                {
                    Directory.Move(payloadPath, destPath);
                }
                else
                {
                    File.Move(payloadPath, destPath);
                }

                try { File.Delete(bestMetaFile); } catch { }
                succeeded++;
                restoredPaths.Add(destPath);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Restore '{Path.GetFileName(rawPath)}' failed: {ex.Message}");
            }
        }

        return new FileOperationBatchResult(succeeded, 0, failed, restoredPaths, errors);
    }

    internal static bool TryParseRecycleBinInfoFile(string metaFilePath, out string originalPath, out long deletionFileTime)
    {
        originalPath = string.Empty;
        deletionFileTime = 0;
        try
        {
            var bytes = File.ReadAllBytes(metaFilePath);
            if (bytes.Length < 28)
            {
                return false;
            }

            var version = BitConverter.ToInt64(bytes, 0);
            deletionFileTime = BitConverter.ToInt64(bytes, 16);

            if (version == 2)
            {
                var charCount = BitConverter.ToInt32(bytes, 24);
                var byteLen = Math.Min(bytes.Length - 28, Math.Max(0, charCount * 2));
                if (byteLen <= 0) return false;
                originalPath = System.Text.Encoding.Unicode.GetString(bytes, 28, byteLen).TrimEnd('\0');
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            if (version == 1)
            {
                originalPath = System.Text.Encoding.Unicode.GetString(bytes, 24, bytes.Length - 24).TrimEnd('\0');
                return !string.IsNullOrWhiteSpace(originalPath);
            }
        }
        catch
        {
            // Ignore unreadable metadata file
        }

        return false;
    }

    public static FileOperationBatchResult DeleteToRecycleBin(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return new FileOperationBatchResult(0, 0, 0, [], []);
        }

        if (!OperatingSystem.IsWindows())
        {
            return new FileOperationBatchResult(0, 0, paths.Count, [], ["Recycle Bin is only supported on Windows."]);
        }

        var errors = new List<string>();
        var validPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var failed = 0;

        foreach (var raw in paths)
        {
            if (!TryNormalizeTargetPath(raw, allowDriveRoot: false, out var fullPath, out var pathError))
            {
                failed++;
                errors.Add(pathError ?? $"Invalid path '{raw}'.");
                continue;
            }

            if (!seen.Add(fullPath))
            {
                skipped++;
                continue;
            }

            if (!EntryExistsOnDisk(fullPath))
            {
                failed++;
                errors.Add($"Path does not exist: '{fullPath}'.");
                continue;
            }

            validPaths.Add(fullPath);
        }

        if (validPaths.Count == 0)
        {
            return new FileOperationBatchResult(0, skipped, failed, [], errors);
        }

        var succeeded = 0;
        var remainingForFallback = new List<string>();
        var exceededRecycleBinOrAborted = false;

        try
        {
            var comResult = RunOnStaThread(() => TryDeleteViaIFileOperation(validPaths));
            foreach (var item in validPaths)
            {
                if (!EntryExistsOnDisk(item))
                {
                    succeeded++;
                }
                else
                {
                    remainingForFallback.Add(item);
                }
            }

            if (remainingForFallback.Count > 0 && !comResult.AllSucceeded)
            {
                LiveTerminalBus.Warn($"IFileOperation left {remainingForFallback.Count} item(s) ({comResult.Diagnostic}); retrying via SHFileOperationW.");
            }
        }
        catch (Exception ex)
        {
            remainingForFallback.Clear();
            foreach (var item in validPaths)
            {
                if (!EntryExistsOnDisk(item))
                {
                    succeeded++;
                }
                else
                {
                    remainingForFallback.Add(item);
                }
            }

            LiveTerminalBus.Warn($"IFileOperation unavailable ({ex.Message}); falling back to SHFileOperationW.");
        }

        if (remainingForFallback.Count > 0)
        {
            var fallbackDiagnostic = TryDeleteViaSHFileOperation(remainingForFallback);
            if (!string.IsNullOrWhiteSpace(fallbackDiagnostic))
            {
                LiveTerminalBus.Warn($"SHFileOperationW diagnostic: {fallbackDiagnostic}");
            }

            foreach (var item in remainingForFallback)
            {
                if (!EntryExistsOnDisk(item))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    var diagnostic = BuildHumanReadableDeleteDiagnostic(
                        item,
                        fallbackDiagnostic,
                        out var itemExceededOrAborted);
                    if (itemExceededOrAborted)
                    {
                        exceededRecycleBinOrAborted = true;
                    }
                    errors.Add($"Could not move '{Path.GetFileName(item)}' to Recycle Bin: {diagnostic}");
                }
            }
        }

        if (succeeded > 0)
        {
            LiveTerminalBus.Info($"Moved {succeeded} item(s) to Recycle Bin.");
        }

        if (errors.Count > 0)
        {
            LiveTerminalBus.Warn($"Recycle Bin completed with {errors.Count} error(s): {errors[0]}");
        }

        return new FileOperationBatchResult(succeeded, skipped, failed, [], errors, exceededRecycleBinOrAborted);
    }

    private static string BuildHumanReadableDeleteDiagnostic(
        string itemPath,
        string? shellDiagnostic,
        out bool exceededRecycleBinOrAborted)
    {
        exceededRecycleBinOrAborted = false;

        var candidateIsos = FindCandidateDiskImages([itemPath]);
        if (candidateIsos.Count > 0)
        {
            var isoNames = string.Join(", ", candidateIsos.Take(3).Select(Path.GetFileName));
            return $"Locked by mounted disk image '{isoNames}'.";
        }

        var lockingProcs = DetectLockingProcesses([itemPath]);
        if (lockingProcs.Count > 0)
        {
            var procDesc = string.Join(", ", lockingProcs.Take(3).Select(p => $"{p.ApplicationName} (PID {p.ProcessId})"));
            return $"File is in use by {procDesc}.";
        }

        if (HasAnyLockedFiles([itemPath]))
        {
            return "File is locked by another process or kernel driver.";
        }

        if (!string.IsNullOrWhiteSpace(shellDiagnostic) &&
            shellDiagnostic.Contains("Access denied", StringComparison.OrdinalIgnoreCase))
        {
            return "Access denied (check folder permissions or open handles).";
        }

        exceededRecycleBinOrAborted = true;
        return "Item may exceed Recycle Bin size capacity on this drive.";
    }

    private static (bool AllSucceeded, string? Diagnostic) TryDeleteViaIFileOperation(IReadOnlyList<string> paths)
    {
        object? comObj = null;
        var shellItems = new List<IShellItem>(paths.Count);
        try
        {
            comObj = new FileOperationComClass();
            if (comObj is not IFileOperation fileOp)
            {
                return (false, "Could not QueryInterface IFileOperation.");
            }

            const uint flags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD;
            var hrFlags = fileOp.SetOperationFlags(flags);
            if (hrFlags < 0)
            {
                return (false, $"SetOperationFlags failed ({FormatComHResult(hrFlags)}).");
            }

            var iidShellItem = typeof(IShellItem).GUID;
            var queued = 0;
            string? firstCreateError = null;

            foreach (var path in paths)
            {
                if (TryCreateShellItem(path, ref iidShellItem, out var shellItem, out var createHr))
                {
                    shellItems.Add(shellItem!);
                    var hrDelete = fileOp.DeleteItem(shellItem!, 0);
                    if (hrDelete >= 0)
                    {
                        queued++;
                    }
                    else
                    {
                        firstCreateError ??= $"DeleteItem failed for '{Path.GetFileName(path)}' ({FormatComHResult(hrDelete)}).";
                    }
                }
                else
                {
                    firstCreateError ??= $"Could not bind shell item for '{Path.GetFileName(path)}' ({FormatComHResult(createHr)}).";
                }
            }

            if (queued == 0)
            {
                return (false, firstCreateError ?? "No items queued.");
            }

            var hrPerform = fileOp.PerformOperations();
            _ = fileOp.GetAnyOperationsAborted(out var aborted);

            if (hrPerform < 0)
            {
                return (false, FormatComHResult(hrPerform));
            }

            if (aborted)
            {
                return (false, "Operation was aborted by system or user.");
            }

            return (firstCreateError is null, firstCreateError);
        }
        finally
        {
            foreach (var item in shellItems)
            {
                try
                {
                    if (Marshal.IsComObject(item))
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
                catch
                {
                }
            }

            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }
    }

    private static string FormatComHResult(int hr) => unchecked((uint)hr) switch
    {
        0x80270000 => "Shell copy engine cancelled (likely exceeds Recycle Bin limit or locked).",
        0x80270007 => "Sharing violation (file is locked by another process).",
        0x8027000B => "Recycle Bin is unavailable or disabled on this volume.",
        0x80270025 => "Item exceeds Recycle Bin size capacity on this drive.",
        0x80070005 => "Access denied.",
        0x80070020 => "File is in use by another process.",
        _ => new Win32Exception(hr).Message
    };

    private static bool TryCreateShellItem(
        string fullPath,
        ref Guid iidShellItem,
        out IShellItem? shellItem,
        out int hr)
    {
        var shellPath = StripExtendedPathPrefix(fullPath);
        hr = SHCreateItemFromParsingName(shellPath, 0, ref iidShellItem, out shellItem);
        if (hr >= 0 && shellItem is not null)
        {
            return true;
        }

        // For >260 char paths on systems without shell long-path parsing, try 8.3 short path if enabled on volume
        if (shellPath.Length >= 260 && TryGetShortPath(EnsureExtendedPathPrefix(shellPath), out var shortPath))
        {
            var cleanShort = StripExtendedPathPrefix(shortPath);
            hr = SHCreateItemFromParsingName(cleanShort, 0, ref iidShellItem, out shellItem);
            if (hr >= 0 && shellItem is not null)
            {
                return true;
            }
        }

        return false;
    }

    internal static string? TryDeleteViaSHFileOperationDirect(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            return "Recycle Bin is only supported on Windows.";
        }

        var cleanPaths = new List<string>(paths.Count);
        foreach (var raw in paths)
        {
            if (!TryNormalizeTargetPath(raw, allowDriveRoot: false, out var fullPath, out var pathError))
            {
                return pathError ?? $"Invalid path '{raw}'.";
            }

            cleanPaths.Add(fullPath);
        }

        return TryDeleteViaSHFileOperation(cleanPaths);
    }

    private static string? TryDeleteViaSHFileOperation(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return null;
        }

        var cleanPaths = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            var clean = Path.TrimEndingDirectorySeparator(StripExtendedPathPrefix(path));
            if (clean.Length >= 260 && TryGetShortPath(EnsureExtendedPathPrefix(clean), out var shortPath))
            {
                clean = Path.TrimEndingDirectorySeparator(StripExtendedPathPrefix(shortPath));
            }

            cleanPaths.Add(clean);
        }

        var pFrom = string.Join('\0', cleanPaths) + "\0\0";
        const ushort flags = (ushort)(FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI);

        if (nint.Size == 4)
        {
            var op32 = new SHFILEOPSTRUCTW32
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = null,
                fFlags = flags,
                lpszProgressTitle = null
            };
            var code = SHFileOperationW32(ref op32);
            if (code != 0)
            {
                return FormatShellFileOpError(code);
            }

            return op32.fAnyOperationsAborted ? "Operation aborted by system or user." : null;
        }
        else
        {
            var op64 = new SHFILEOPSTRUCTW64
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = null,
                fFlags = flags,
                lpszProgressTitle = null
            };
            var code = SHFileOperationW64(ref op64);
            if (code != 0)
            {
                return FormatShellFileOpError(code);
            }

            return op64.fAnyOperationsAborted ? "Operation aborted by system or user." : null;
        }
    }

    internal static string FormatShellFileOpError(int code)
    {
        return code switch
        {
            0x71 => "Source and destination are the same file (DE_SAMEFILE).",
            0x72 => "Multiple source paths specified for a single destination (DE_MANYSRC1DEST).",
            0x73 => "Cannot rename across different directories (DE_DIFFDIR).",
            0x74 => "Cannot move or rename a root directory (DE_ROOTDIR).",
            0x75 => "Operation was cancelled by user or system (DE_OPCANCELLED).",
            0x76 => "Destination is a subfolder of the source (DE_DESTSUBTREE).",
            0x78 => "Access denied to source item or item is in use (DE_ACCESSDENIEDSRC).",
            0x79 => "Path exceeds Windows MAX_PATH limit (DE_PATHTOODEEP).",
            0x7A => "Multiple destination paths specified unexpectedly (DE_MANYDEST).",
            0x7C => "Invalid path, or file is locked/mounted or exceeds Recycle Bin size limit (DE_INVALIDFILES).",
            0x7D => "Source and destination share the same directory tree (DE_DESTSAMETREE).",
            0x7E => "Destination path is an existing file (DE_FLDDESTISFILE).",
            0x80 => "Destination file or folder already exists (DE_FILEDESTISFLD).",
            0x81 => "Filename exceeds Windows MAX_PATH limit (DE_FILENAMETOOLONG).",
            0x82 => "Destination is a read-only CD-ROM (DE_DEST_IS_CDROM).",
            0x83 => "Destination is a read-only DVD (DE_DEST_IS_DVD).",
            0x84 => "Destination is a writable CD-ROM (DE_DEST_IS_CDRECORD).",
            0x85 => "Item is too large for the destination or Recycle Bin (DE_FILE_TOO_LARGE).",
            0x86 => "Source is a read-only CD-ROM (DE_SRC_IS_CDROM).",
            0x87 => "Source is a read-only DVD (DE_SRC_IS_DVD).",
            0x88 => "Source is a writable CD-ROM (DE_SRC_IS_CDRECORD).",
            0xB7 => "MAX_PATH was exceeded during the shell operation (DE_ERROR_MAX).",
            0x402 => "Unknown shell error or invalid/locked path (0x402).",
            0x10000 => "Unspecified error occurred on the destination (ERRORONDEST).",
            >= 0x71 and <= 0xFE => $"Shell file operation error (code 0x{code:X}).",
            > 0x10000 when (code & 0xFFFF) is >= 0x71 and <= 0xFE =>
                $"Destination shell error: {FormatShellFileOpError(code & 0xFFFF)}",
            _ => new Win32Exception(code).Message
        };
    }

    private static T RunOnStaThread<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return action();
        }

        T result = default!;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }

        return result;
    }

    public static Task<FileOperationBatchResult> DeletePermanentlyAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        if (paths is null || paths.Count == 0)
        {
            return Task.FromResult(new FileOperationBatchResult(0, 0, 0, [], []));
        }

        return Task.Run(() =>
        {
            var errors = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var succeeded = 0;
            var skipped = 0;
            var failed = 0;

            foreach (var raw in paths)
            {
                ct.ThrowIfCancellationRequested();

                if (!TryNormalizeTargetPath(raw, allowDriveRoot: false, out var fullPath, out var pathError))
                {
                    failed++;
                    errors.Add(pathError ?? $"Invalid path '{raw}'.");
                    continue;
                }

                if (!seen.Add(fullPath))
                {
                    skipped++;
                    continue;
                }

                if (!TryGetEntryAttributes(fullPath, out var attrs))
                {
                    failed++;
                    errors.Add($"Path not found: '{fullPath}'.");
                    continue;
                }

                try
                {
                    var isDir = (attrs & FileAttributes.Directory) != 0;
                    var isReparse = (attrs & FileAttributes.ReparsePoint) != 0;

                    if (isDir && isReparse)
                    {
                        // Never follow directory junctions/symlinks into target contents
                        Directory.Delete(fullPath, recursive: false);
                    }
                    else if (isDir)
                    {
                        DeleteDirectoryPermanentlyRecursive(fullPath, ct);
                    }
                    else
                    {
                        if (!isReparse && (attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(fullPath, NormalizeWritableAttributes(attrs));
                        }

                        File.Delete(fullPath);
                    }

                    succeeded++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    var candidateIsos = FindCandidateDiskImages([fullPath]);
                    if (candidateIsos.Count > 0)
                    {
                        var isoNames = string.Join(", ", candidateIsos.Take(3).Select(Path.GetFileName));
                        errors.Add($"Failed to permanently delete '{Path.GetFileName(fullPath)}': Locked by mounted disk image '{isoNames}'.");
                    }
                    else
                    {
                        var lockingProcs = DetectLockingProcesses([fullPath]);
                        if (lockingProcs.Count > 0)
                        {
                            var procDesc = string.Join(", ", lockingProcs.Take(3).Select(p => $"{p.ApplicationName} (PID {p.ProcessId})"));
                            errors.Add($"Failed to permanently delete '{Path.GetFileName(fullPath)}': File is in use by {procDesc}.");
                        }
                        else
                        {
                            errors.Add($"Failed to permanently delete '{Path.GetFileName(fullPath)}': {ex.Message}");
                        }
                    }
                }
            }

            if (succeeded > 0)
            {
                LiveTerminalBus.Info($"Permanently deleted {succeeded} item(s).");
            }

            if (errors.Count > 0)
            {
                LiveTerminalBus.Error($"Permanent delete reported {errors.Count} error(s): {errors[0]}");
            }

            return new FileOperationBatchResult(succeeded, skipped, failed, [], errors);
        }, ct);
    }

    private static void DeleteDirectoryPermanentlyRecursive(string directoryPath, CancellationToken ct)
    {
        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetEntryAttributes(file, out var fileAttrs))
            {
                var isReparse = (fileAttrs & FileAttributes.ReparsePoint) != 0;
                if (!isReparse && (fileAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, NormalizeWritableAttributes(fileAttrs));
                }
            }

            File.Delete(file);
        }

        foreach (var subDir in Directory.EnumerateDirectories(directoryPath, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetEntryAttributes(subDir, out var subAttrs) && (subAttrs & FileAttributes.ReparsePoint) != 0)
            {
                // Unlink junction / directory symlink without traversing target contents
                Directory.Delete(subDir, recursive: false);
            }
            else
            {
                DeleteDirectoryPermanentlyRecursive(subDir, ct);
            }
        }

        if (TryGetEntryAttributes(directoryPath, out var dirAttrs) && (dirAttrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(directoryPath, NormalizeWritableAttributes(dirAttrs));
        }

        Directory.Delete(directoryPath, recursive: false);
    }

    private static FileAttributes NormalizeWritableAttributes(FileAttributes attrs)
    {
        var updated = attrs & ~FileAttributes.ReadOnly;
        return updated == 0 ? FileAttributes.Normal : updated;
    }

    // ─── Inline Rename, New Folder, New File, Duplicate ───────────────────────

    public static string RenameEntry(string fullPath, string newName)
    {
        if (!TryNormalizeTargetPath(fullPath, allowDriveRoot: false, out var sourcePath, out var pathError))
        {
            throw new ArgumentException(pathError ?? "Invalid source path.", nameof(fullPath));
        }

        if (!IsValidFileName(newName, out var nameError))
        {
            throw new ArgumentException(nameError ?? "Invalid target filename.", nameof(newName));
        }

        if (!TryGetEntryAttributes(sourcePath, out var attrs))
        {
            throw new FileNotFoundException($"Entry not found: '{sourcePath}'.", sourcePath);
        }

        var parentDir = Path.GetDirectoryName(sourcePath)
            ?? throw new InvalidOperationException($"Cannot determine parent directory for '{sourcePath}'.");
        var oldName = Path.GetFileName(sourcePath);
        var targetPath = Path.Combine(parentDir, newName);

        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return sourcePath;
        }

        var isDir = (attrs & FileAttributes.Directory) != 0;
        var isCaseOnlyRename = string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase);

        if (isCaseOnlyRename)
        {
            // NTFS preserves case on move only if source and destination do not collide case-insensitively
            var tempPath = Path.Combine(parentDir, $".wsm_rename_{Guid.NewGuid():N}");
            if (isDir)
            {
                Directory.Move(sourcePath, tempPath);
                try
                {
                    Directory.Move(tempPath, targetPath);
                }
                catch
                {
                    try { Directory.Move(tempPath, sourcePath); } catch { }
                    throw;
                }
            }
            else
            {
                File.Move(sourcePath, tempPath);
                try
                {
                    File.Move(tempPath, targetPath);
                }
                catch
                {
                    try { File.Move(tempPath, sourcePath); } catch { }
                    throw;
                }
            }
        }
        else
        {
            if (EntryExistsOnDisk(targetPath))
            {
                throw new IOException($"An item named '{newName}' already exists in '{parentDir}'.");
            }

            if (isDir)
            {
                Directory.Move(sourcePath, targetPath);
            }
            else
            {
                File.Move(sourcePath, targetPath);
            }
        }

        LiveTerminalBus.Info($"Renamed '{oldName}' -> '{newName}'.");
        return targetPath;
    }

    public static string CreateNewFolder(string parentDirectory, string? baseName = "New folder")
    {
        if (!TryNormalizeTargetPath(parentDirectory, allowDriveRoot: true, out var parentPath, out var pathError))
        {
            throw new ArgumentException(pathError ?? "Invalid parent directory.", nameof(parentDirectory));
        }

        if (!Directory.Exists(parentPath))
        {
            throw new DirectoryNotFoundException($"Parent directory does not exist: '{parentPath}'.");
        }

        var effectiveName = string.IsNullOrEmpty(baseName) ? "New folder" : baseName;
        if (!IsValidFileName(effectiveName, out var nameError))
        {
            throw new ArgumentException(nameError ?? "Invalid folder name.", nameof(baseName));
        }

        var candidate = GenerateUniquePath(parentPath, effectiveName, isDirectory: true, suffixFormat: "{0} ({1})");
        Directory.CreateDirectory(candidate);
        LiveTerminalBus.Info($"Created folder '{candidate}'.");
        return candidate;
    }

    public static string CreateNewFile(string parentDirectory, string? baseName = "New Text Document.txt")
    {
        if (!TryNormalizeTargetPath(parentDirectory, allowDriveRoot: true, out var parentPath, out var pathError))
        {
            throw new ArgumentException(pathError ?? "Invalid parent directory.", nameof(parentDirectory));
        }

        if (!Directory.Exists(parentPath))
        {
            throw new DirectoryNotFoundException($"Parent directory does not exist: '{parentPath}'.");
        }

        var effectiveName = string.IsNullOrEmpty(baseName) ? "New Text Document.txt" : baseName;
        if (!IsValidFileName(effectiveName, out var nameError))
        {
            throw new ArgumentException(nameError ?? "Invalid filename.", nameof(baseName));
        }

        SplitNameAndExtension(effectiveName, isDirectory: false, out var stem, out var ext);
        var counter = 1;
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var fileName = counter == 1
                ? effectiveName
                : $"{stem} ({counter}){ext}";
            counter++;

            var candidate = Path.Combine(parentPath, fileName);
            if (EntryExistsOnDisk(candidate))
            {
                continue;
            }

            try
            {
                using var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                LiveTerminalBus.Info($"Created file '{candidate}'.");
                return candidate;
            }
            catch (IOException) when (attempt < 9999)
            {
                // Lost race with concurrent creation; try next suffix
            }
        }

        throw new IOException($"Could not allocate a unique filename in '{parentPath}' for '{effectiveName}'.");
    }

    public static async Task<FileOperationBatchResult> DuplicateEntriesAsync(
        IReadOnlyList<string> sourcePaths,
        CancellationToken ct = default)
    {
        if (sourcePaths is null || sourcePaths.Count == 0)
        {
            return new FileOperationBatchResult(0, 0, 0, [], []);
        }

        var createdPaths = new List<string>();
        var errors = new List<string>();
        var succeeded = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var raw in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryNormalizeTargetPath(raw, allowDriveRoot: false, out var sourcePath, out var pathError))
            {
                failed++;
                errors.Add(pathError ?? $"Invalid path '{raw}'.");
                continue;
            }

            if (!TryGetEntryAttributes(sourcePath, out var attrs))
            {
                failed++;
                errors.Add($"Source not found: '{sourcePath}'.");
                continue;
            }

            var parentDir = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(parentDir))
            {
                failed++;
                errors.Add($"Cannot determine parent directory for '{sourcePath}'.");
                continue;
            }

            var isDir = (attrs & FileAttributes.Directory) != 0;
            var itemName = Path.GetFileName(sourcePath);
            var targetPath = GenerateCopySuffixPath(parentDir, itemName, isDir);

            try
            {
                if (isDir)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        skipped++;
                        continue;
                    }

                    await CopyDirectoryTreeAsync(
                        sourcePath,
                        targetPath,
                        FileCollisionBehavior.AutoRename,
                        progressState: null,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    await CopyFileVerifiedAsync(
                        sourcePath,
                        targetPath,
                        overwriteExisting: false,
                        progressState: null,
                        ct).ConfigureAwait(false);
                }

                succeeded++;
                createdPaths.Add(targetPath);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed to duplicate '{sourcePath}': {ex.Message}");
            }
        }

        if (succeeded > 0)
        {
            LiveTerminalBus.Info($"Duplicated {succeeded} item(s).");
        }

        return new FileOperationBatchResult(succeeded, skipped, failed, createdPaths, errors);
    }

    // ─── Copy / Cut-Move / Paste ──────────────────────────────────────────────

    public static async Task<FileOperationBatchResult> CopyOrMoveEntriesAsync(
        IReadOnlyList<string> sourcePaths,
        string destinationDirectory,
        bool isMove,
        FileCollisionBehavior collision = FileCollisionBehavior.AutoRename,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (sourcePaths is null || sourcePaths.Count == 0)
        {
            return new FileOperationBatchResult(0, 0, 0, [], []);
        }

        if (!TryNormalizeTargetPath(destinationDirectory, allowDriveRoot: true, out var destDir, out var destError))
        {
            return new FileOperationBatchResult(0, 0, sourcePaths.Count, [], [destError ?? "Invalid destination directory."]);
        }

        if (!Directory.Exists(destDir))
        {
            return new FileOperationBatchResult(0, 0, sourcePaths.Count, [], [$"Destination directory does not exist: '{destDir}'."]);
        }

        var errors = new List<string>();
        var createdPaths = new List<string>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<(string SourcePath, string TargetPath, bool IsDirectory, bool IsReparsePoint, bool IsSameVolume)>();

        var succeeded = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var rawSource in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryNormalizeTargetPath(rawSource, allowDriveRoot: false, out var sourcePath, out var sourceError))
            {
                failed++;
                errors.Add(sourceError ?? $"Invalid source path '{rawSource}'.");
                continue;
            }

            if (!seenSources.Add(sourcePath))
            {
                skipped++;
                continue;
            }

            if (!TryGetEntryAttributes(sourcePath, out var sourceAttrs))
            {
                failed++;
                errors.Add($"Source not found: '{sourcePath}'.");
                continue;
            }

            var sourceIsDir = (sourceAttrs & FileAttributes.Directory) != 0;
            var sourceIsReparse = (sourceAttrs & FileAttributes.ReparsePoint) != 0;

            // Cycle guard: block moving or copying a directory into itself or any descendant subfolder
            if (sourceIsDir && IsSelfOrDescendant(sourcePath, destDir))
            {
                failed++;
                errors.Add($"Cannot {(isMove ? "move" : "copy")} folder '{sourcePath}' into itself or a subfolder ('{destDir}').");
                continue;
            }

            var sourceParent = Path.GetDirectoryName(sourcePath);
            var isSameFolder = !string.IsNullOrEmpty(sourceParent) &&
                               string.Equals(
                                   Path.TrimEndingDirectorySeparator(sourceParent),
                                   Path.TrimEndingDirectorySeparator(destDir),
                                   StringComparison.OrdinalIgnoreCase);

            var itemName = Path.GetFileName(sourcePath);
            string targetPath;

            if (isSameFolder)
            {
                if (isMove)
                {
                    skipped++;
                    continue;
                }

                if (collision == FileCollisionBehavior.AutoRename)
                {
                    targetPath = GenerateCopySuffixPath(destDir, itemName, sourceIsDir);
                }
                else
                {
                    // Skip self-overwrite to never truncate source
                    skipped++;
                    continue;
                }
            }
            else
            {
                targetPath = Path.Combine(destDir, itemName);
                if (TryGetEntryAttributes(targetPath, out var existingTargetAttrs))
                {
                    if (collision == FileCollisionBehavior.Skip)
                    {
                        skipped++;
                        continue;
                    }

                    if (collision == FileCollisionBehavior.AutoRename)
                    {
                        targetPath = GenerateUniquePath(destDir, itemName, sourceIsDir, suffixFormat: "{0} ({1})");
                    }
                    else
                    {
                        var existingIsDir = (existingTargetAttrs & FileAttributes.Directory) != 0;
                        if (existingIsDir != sourceIsDir)
                        {
                            failed++;
                            errors.Add($"Type mismatch at '{targetPath}': cannot overwrite {(existingIsDir ? "directory" : "file")} with {(sourceIsDir ? "directory" : "file")}.");
                            continue;
                        }
                    }
                }
            }

            var sameVolume = isMove && AreSameVolume(sourcePath, destDir);
            plan.Add((sourcePath, targetPath, sourceIsDir, sourceIsReparse, sameVolume));
        }

        if (plan.Count == 0)
        {
            return new FileOperationBatchResult(succeeded, skipped, failed, createdPaths, errors);
        }

        // Pre-scan byte totals only for items that actually stream bytes
        var (totalFiles, totalBytes, largestFileBytes) = await Task.Run(() =>
        {
            var files = 0;
            var bytes = 0L;
            var maxFile = 0L;
            foreach (var item in plan)
            {
                ct.ThrowIfCancellationRequested();
                if (item.IsSameVolume && !EntryExistsOnDisk(item.TargetPath))
                {
                    files++;
                    continue;
                }

                if (item.IsDirectory)
                {
                    if (!item.IsReparsePoint)
                    {
                        CountFilesAndBytes(item.SourcePath, ref files, ref bytes, ct);
                    }
                }
                else
                {
                    files++;
                    var len = SafeGetFileLength(item.SourcePath);
                    bytes += len;
                    if (len > maxFile) maxFile = len;
                }
            }

            return (files, bytes, maxFile);
        }, ct).ConfigureAwait(false);

        if (totalBytes > 0)
        {
            var spaceCheck = DiskSpacePreflightService.CheckDestinationSpace(
                destDir,
                totalBytes,
                largestFileBytes > 0 ? [largestFileBytes] : null);

            if (!spaceCheck.HasEnoughSpace)
            {
                errors.Add(spaceCheck.SummaryMessage);
                LiveTerminalBus.Error($"Aborted {(isMove ? "move" : "copy")}: {spaceCheck.SummaryMessage}");
                return new FileOperationBatchResult(
                    succeeded,
                    skipped,
                    failed + plan.Count,
                    createdPaths,
                    errors,
                    ExceededRecycleBinOrAborted: true);
            }
        }

        var phase = isMove ? "Moving" : "Copying";
        var progressState = new TransferProgressTracker(phase, Math.Max(1, totalFiles), totalBytes, progress);
        progressState.Report(plan[0].SourcePath, force: true);

        foreach (var item in plan)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (item.IsDirectory && item.IsReparsePoint)
                {
                    if (isMove && item.IsSameVolume && !EntryExistsOnDisk(item.TargetPath))
                    {
                        Directory.Move(item.SourcePath, item.TargetPath);
                        progressState.AdvanceFile(0, item.TargetPath);
                        succeeded++;
                        createdPaths.Add(item.TargetPath);
                    }
                    else
                    {
                        skipped++;
                        LiveTerminalBus.Warn($"Skipped directory symlink/junction '{item.SourcePath}' during recursive transfer.");
                    }

                    continue;
                }

                if (isMove && item.IsSameVolume && !EntryExistsOnDisk(item.TargetPath))
                {
                    try
                    {
                        if (item.IsDirectory)
                        {
                            Directory.Move(item.SourcePath, item.TargetPath);
                        }
                        else
                        {
                            File.Move(item.SourcePath, item.TargetPath);
                        }

                        progressState.AdvanceFile(0, item.TargetPath);
                        succeeded++;
                        createdPaths.Add(item.TargetPath);
                        continue;
                    }
                    catch (IOException ex) when (ex.HResult == unchecked((int)0x80070011))
                    {
                        // ERROR_NOT_SAME_DEVICE: fall through to verified cross-volume copy + delete
                    }
                }

                if (item.IsDirectory)
                {
                    if (isMove)
                    {
                        var treeResult = await MoveDirectoryCrossVolumeOrMergeAsync(
                            item.SourcePath,
                            item.TargetPath,
                            collision,
                            progressState,
                            ct).ConfigureAwait(false);

                        if (treeResult.Errors.Count > 0)
                        {
                            errors.AddRange(treeResult.Errors);
                        }

                        if (treeResult.HadFailures)
                        {
                            failed++;
                        }
                        else
                        {
                            succeeded++;
                            createdPaths.Add(item.TargetPath);
                        }
                    }
                    else
                    {
                        await CopyDirectoryTreeAsync(
                            item.SourcePath,
                            item.TargetPath,
                            collision,
                            progressState,
                            ct).ConfigureAwait(false);

                        succeeded++;
                        createdPaths.Add(item.TargetPath);
                    }
                }
                else
                {
                    await CopyFileVerifiedAsync(
                        item.SourcePath,
                        item.TargetPath,
                        overwriteExisting: collision == FileCollisionBehavior.Overwrite,
                        progressState,
                        ct).ConfigureAwait(false);

                    if (isMove)
                    {
                        DeleteSourceFileAfterVerifiedMove(item.SourcePath);
                    }

                    succeeded++;
                    createdPaths.Add(item.TargetPath);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"Failed to {(isMove ? "move" : "copy")} '{item.SourcePath}': {ex.Message}");
            }
        }

        progressState.Report(destDir, force: true);
        if (succeeded > 0)
        {
            LiveTerminalBus.Info($"{(isMove ? "Moved" : "Copied")} {succeeded} item(s) to '{destDir}'.");
        }

        return new FileOperationBatchResult(succeeded, skipped, failed, createdPaths, errors);
    }

    private static bool IsSelfOrDescendant(string directoryPath, string candidateSubPath)
    {
        var dirNorm = Path.TrimEndingDirectorySeparator(directoryPath);
        var candNorm = Path.TrimEndingDirectorySeparator(candidateSubPath);
        if (string.Equals(dirNorm, candNorm, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return EnsureTrailingSeparator(candNorm)
            .StartsWith(EnsureTrailingSeparator(dirNorm), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyDirectoryTreeAsync(
        string sourceDir,
        string destinationDir,
        FileCollisionBehavior collision,
        TransferProgressTracker? progressState,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destinationDir);

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();

            var fileName = Path.GetFileName(file);
            var targetFile = Path.Combine(destinationDir, fileName);

            if (EntryExistsOnDisk(targetFile))
            {
                if (collision == FileCollisionBehavior.Skip)
                {
                    continue;
                }

                if (collision == FileCollisionBehavior.AutoRename)
                {
                    targetFile = GenerateUniquePath(destinationDir, fileName, isDirectory: false, suffixFormat: "{0} ({1})");
                }
            }

            await CopyFileVerifiedAsync(
                file,
                targetFile,
                overwriteExisting: collision == FileCollisionBehavior.Overwrite,
                progressState,
                ct).ConfigureAwait(false);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();

            if (TryGetEntryAttributes(subDir, out var subAttrs) && (subAttrs & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var subName = Path.GetFileName(subDir);
            var targetSubDir = Path.Combine(destinationDir, subName);

            if (TryGetEntryAttributes(targetSubDir, out var existingAttrs))
            {
                if (collision == FileCollisionBehavior.Skip)
                {
                    continue;
                }

                if (collision == FileCollisionBehavior.AutoRename)
                {
                    targetSubDir = GenerateUniquePath(destinationDir, subName, isDirectory: true, suffixFormat: "{0} ({1})");
                }
                else if ((existingAttrs & FileAttributes.Directory) == 0)
                {
                    throw new IOException($"Cannot overwrite file '{targetSubDir}' with directory '{subDir}'.");
                }
            }

            await CopyDirectoryTreeAsync(subDir, targetSubDir, collision, progressState, ct).ConfigureAwait(false);
        }

        PreserveDirectoryMetadata(sourceDir, destinationDir);
    }

    private static async Task<(bool HadFailures, List<string> Errors)> MoveDirectoryCrossVolumeOrMergeAsync(
        string sourceDir,
        string destinationDir,
        FileCollisionBehavior collision,
        TransferProgressTracker? progressState,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var hadFailures = false;
        var allChildrenRemoved = true;

        Directory.CreateDirectory(destinationDir);

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();

            var fileName = Path.GetFileName(file);
            var targetFile = Path.Combine(destinationDir, fileName);

            if (EntryExistsOnDisk(targetFile))
            {
                if (collision == FileCollisionBehavior.Skip)
                {
                    allChildrenRemoved = false;
                    continue;
                }

                if (collision == FileCollisionBehavior.AutoRename)
                {
                    targetFile = GenerateUniquePath(destinationDir, fileName, isDirectory: false, suffixFormat: "{0} ({1})");
                }
            }

            try
            {
                await CopyFileVerifiedAsync(
                    file,
                    targetFile,
                    overwriteExisting: collision == FileCollisionBehavior.Overwrite,
                    progressState,
                    ct).ConfigureAwait(false);

                DeleteSourceFileAfterVerifiedMove(file);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                hadFailures = true;
                allChildrenRemoved = false;
                errors.Add($"Failed to move '{file}': {ex.Message}");
            }
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();

            if (TryGetEntryAttributes(subDir, out var subAttrs) && (subAttrs & FileAttributes.ReparsePoint) != 0)
            {
                allChildrenRemoved = false;
                continue;
            }

            var subName = Path.GetFileName(subDir);
            var targetSubDir = Path.Combine(destinationDir, subName);

            if (TryGetEntryAttributes(targetSubDir, out var existingAttrs))
            {
                if (collision == FileCollisionBehavior.Skip)
                {
                    allChildrenRemoved = false;
                    continue;
                }

                if (collision == FileCollisionBehavior.AutoRename)
                {
                    targetSubDir = GenerateUniquePath(destinationDir, subName, isDirectory: true, suffixFormat: "{0} ({1})");
                }
                else if ((existingAttrs & FileAttributes.Directory) == 0)
                {
                    hadFailures = true;
                    allChildrenRemoved = false;
                    errors.Add($"Type mismatch: cannot overwrite file '{targetSubDir}' with directory '{subDir}'.");
                    continue;
                }
            }

            var subResult = await MoveDirectoryCrossVolumeOrMergeAsync(
                subDir,
                targetSubDir,
                collision,
                progressState,
                ct).ConfigureAwait(false);

            if (subResult.Errors.Count > 0)
            {
                errors.AddRange(subResult.Errors);
            }

            if (subResult.HadFailures || Directory.Exists(subDir))
            {
                hadFailures |= subResult.HadFailures;
                allChildrenRemoved = false;
            }
        }

        PreserveDirectoryMetadata(sourceDir, destinationDir);

        if (allChildrenRemoved && !Directory.EnumerateFileSystemEntries(sourceDir).Any())
        {
            try
            {
                if (TryGetEntryAttributes(sourceDir, out var dirAttrs) && (dirAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(sourceDir, NormalizeWritableAttributes(dirAttrs));
                }

                Directory.Delete(sourceDir, recursive: false);
            }
            catch (Exception ex)
            {
                hadFailures = true;
                errors.Add($"Moved contents, but failed to remove source directory '{sourceDir}': {ex.Message}");
            }
        }

        return (hadFailures, errors);
    }

    private static async Task CopyFileVerifiedAsync(
        string sourceFile,
        string destinationFile,
        bool overwriteExisting,
        TransferProgressTracker? progressState,
        CancellationToken ct)
    {
        var sourceInfo = new FileInfo(sourceFile);
        var sourceAttrs = TryGetEntryAttributes(sourceFile, out var attrs) ? attrs : FileAttributes.Normal;
        var expectedLength = sourceInfo.Length;
        var createdUtc = SafeGetUtc(() => sourceInfo.CreationTimeUtc);
        var modifiedUtc = SafeGetUtc(() => sourceInfo.LastWriteTimeUtc);

        if (overwriteExisting && TryGetEntryAttributes(destinationFile, out var destAttrs) && (destAttrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(destinationFile, NormalizeWritableAttributes(destAttrs));
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSizeBytes);
        long totalCopied = 0;

        // Always stream into a temp sibling when overwriting an existing file so cancel/disk-full
        // NEVER truncates or destroys the user's pre-existing destination file!
        var useTempStaging = overwriteExisting && File.Exists(destinationFile);
        var writeTargetPath = useTempStaging
            ? destinationFile + $".wsmcopy_{Guid.NewGuid():N}.tmp"
            : destinationFile;

        try
        {
            await using (var srcStream = new FileStream(
                sourceFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                65536,
                FileOptions.SequentialScan | FileOptions.Asynchronous))
            await using (var dstStream = new FileStream(
                writeTargetPath,
                useTempStaging ? FileMode.CreateNew : (overwriteExisting ? FileMode.Create : FileMode.CreateNew),
                FileAccess.Write,
                FileShare.None,
                65536,
                FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                int bytesRead;
                while ((bytesRead = await srcStream.ReadAsync(buffer.AsMemory(0, CopyBufferSizeBytes), ct).ConfigureAwait(false)) > 0)
                {
                    await dstStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalCopied += bytesRead;
                    progressState?.AddBytes(bytesRead, sourceFile);
                }

                await dstStream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (totalCopied != expectedLength)
            {
                throw new IOException(
                    $"Size verification failed copying '{sourceFile}' to '{destinationFile}': expected {expectedLength} bytes, copied {totalCopied} bytes.");
            }

            if (useTempStaging)
            {
                if (TryGetEntryAttributes(destinationFile, out var existingAttrs) && (existingAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(destinationFile, NormalizeWritableAttributes(existingAttrs));
                }

                File.Move(writeTargetPath, destinationFile, overwrite: true);
            }
        }
        catch
        {
            // Delete ONLY the temp/new partial file — never destroy a pre-existing destinationFile!
            try
            {
                if (File.Exists(writeTargetPath))
                {
                    if (TryGetEntryAttributes(writeTargetPath, out var partialAttrs) && (partialAttrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(writeTargetPath, NormalizeWritableAttributes(partialAttrs));
                    }

                    File.Delete(writeTargetPath);
                }
            }
            catch
            {
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // Set timestamps BEFORE ReadOnly attribute so SetLastWriteTimeUtc never fails with AccessDenied
        try
        {
            if (createdUtc.HasValue)
            {
                File.SetCreationTimeUtc(destinationFile, createdUtc.Value);
            }

            if (modifiedUtc.HasValue)
            {
                File.SetLastWriteTimeUtc(destinationFile, modifiedUtc.Value);
            }
        }
        catch
        {
        }

        var preserved = sourceAttrs & PreservedFileAttributesMask;
        if (preserved != 0)
        {
            try
            {
                File.SetAttributes(destinationFile, preserved);
            }
            catch
            {
            }
        }

        progressState?.AdvanceFile(0, destinationFile);
    }

    private static void DeleteSourceFileAfterVerifiedMove(string sourceFile)
    {
        if (TryGetEntryAttributes(sourceFile, out var attrs) &&
            (attrs & FileAttributes.ReparsePoint) == 0 &&
            (attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(sourceFile, NormalizeWritableAttributes(attrs));
        }

        File.Delete(sourceFile);
    }

    private static void PreserveDirectoryMetadata(string sourceDir, string destinationDir)
    {
        try
        {
            var srcInfo = new DirectoryInfo(sourceDir);
            var created = SafeGetUtc(() => srcInfo.CreationTimeUtc);
            var modified = SafeGetUtc(() => srcInfo.LastWriteTimeUtc);

            if (created.HasValue)
            {
                Directory.SetCreationTimeUtc(destinationDir, created.Value);
            }

            if (modified.HasValue)
            {
                Directory.SetLastWriteTimeUtc(destinationDir, modified.Value);
            }

            if (TryGetEntryAttributes(sourceDir, out var srcAttrs))
            {
                var preserved = (srcAttrs & PreservedFileAttributesMask) | FileAttributes.Directory;
                File.SetAttributes(destinationDir, preserved);
            }
        }
        catch
        {
        }
    }

    private static bool AreSameVolume(string existingPathA, string existingPathB)
    {
        if (OperatingSystem.IsWindows() &&
            TryGetVolumePathName(existingPathA, out var volA) &&
            TryGetVolumePathName(existingPathB, out var volB))
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(volA),
                Path.TrimEndingDirectorySeparator(volB),
                StringComparison.OrdinalIgnoreCase);
        }

        var rootA = Path.GetPathRoot(existingPathA);
        var rootB = Path.GetPathRoot(existingPathB);
        return !string.IsNullOrEmpty(rootA) &&
               !string.IsNullOrEmpty(rootB) &&
               string.Equals(
                   Path.TrimEndingDirectorySeparator(rootA),
                   Path.TrimEndingDirectorySeparator(rootB),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static void CountFilesAndBytes(string directoryPath, ref int totalFiles, ref long totalBytes, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(directoryPath);

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            try
            {
                var enumerable = new FileSystemEnumerable<(long Size, bool IsDir, string? Path)>(
                    current,
                    (ref FileSystemEntry entry) => entry.IsDirectory
                        ? (0L, true, entry.ToFullPath())
                        : (entry.Length, false, null),
                    enumOpts);

                foreach (var entry in enumerable)
                {
                    if (entry.IsDir)
                    {
                        if (entry.Path is not null)
                        {
                            stack.Push(entry.Path);
                        }
                    }
                    else
                    {
                        totalFiles++;
                        totalBytes += entry.Size;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }
    }

    // ─── Properties & Attributes ──────────────────────────────────────────────

    public static Task<FilePropertiesReport> GetDetailedPropertiesAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        if (paths is null || paths.Count == 0)
        {
            throw new ArgumentException("At least one path must be provided.", nameof(paths));
        }

        return Task.Run(() =>
        {
            var validItems = new List<(string FullPath, FileAttributes Attributes)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryNormalizeTargetPath(raw, allowDriveRoot: true, out var fullPath, out _))
                {
                    continue;
                }

                if (!seen.Add(fullPath))
                {
                    continue;
                }

                if (TryGetEntryAttributes(fullPath, out var attrs))
                {
                    validItems.Add((fullPath, attrs));
                }
            }

            if (validItems.Count == 0)
            {
                throw new FileNotFoundException("None of the requested paths exist on disk.");
            }

            var clusterCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            if (validItems.Count == 1)
            {
                var (fullPath, attrs) = validItems[0];
                var isDir = (attrs & FileAttributes.Directory) != 0;
                var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                var linkTarget = isSymlink ? SafeResolveLinkTarget(fullPath, isDir) : null;
                var parentDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
                var name = Path.GetFileName(fullPath);
                var displayName = string.IsNullOrEmpty(name) ? fullPath : name;

                long logicalBytes = 0;
                long sizeOnDisk = 0;
                int fileCount = 0;
                int dirCount = 0;
                DateTimeOffset? createdUtc;
                DateTimeOffset? modifiedUtc;
                DateTimeOffset? accessedUtc;

                if (isDir)
                {
                    var dirInfo = new DirectoryInfo(fullPath);
                    createdUtc = SafeGetDateTimeOffset(() => dirInfo.CreationTimeUtc);
                    modifiedUtc = SafeGetDateTimeOffset(() => dirInfo.LastWriteTimeUtc);
                    accessedUtc = SafeGetDateTimeOffset(() => dirInfo.LastAccessTimeUtc);

                    if (!isSymlink)
                    {
                        AccumulateDirectoryStats(
                            fullPath,
                            clusterCache,
                            ref fileCount,
                            ref dirCount,
                            ref logicalBytes,
                            ref sizeOnDisk,
                            ct);
                    }
                }
                else
                {
                    var fileInfo = new FileInfo(fullPath);
                    fileCount = 1;
                    logicalBytes = SafeGetFileLength(fullPath);
                    sizeOnDisk = GetFileSizeOnDiskBytes(fullPath, logicalBytes, attrs, clusterCache);
                    createdUtc = SafeGetDateTimeOffset(() => fileInfo.CreationTimeUtc);
                    modifiedUtc = SafeGetDateTimeOffset(() => fileInfo.LastWriteTimeUtc);
                    accessedUtc = SafeGetDateTimeOffset(() => fileInfo.LastAccessTimeUtc);
                }

                return CreatePropertiesReport(
                    displayName,
                    fullPath,
                    parentDir,
                    isMultiSelection: false,
                    itemCount: 1,
                    fileCount,
                    dirCount,
                    isDir,
                    isSymlink,
                    linkTarget,
                    logicalBytes,
                    sizeOnDisk,
                    createdUtc,
                    modifiedUtc,
                    accessedUtc,
                    attrs);
            }

            // Multi-selection aggregation
            long totalLogical = 0;
            long totalOnDisk = 0;
            int totalFiles = 0;
            int totalDirs = 0;
            bool allDirs = true;
            FileAttributes commonAttrs = validItems[0].Attributes;

            foreach (var (fullPath, attrs) in validItems)
            {
                ct.ThrowIfCancellationRequested();
                commonAttrs &= attrs;

                var isDir = (attrs & FileAttributes.Directory) != 0;
                var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                if (isDir)
                {
                    totalDirs++;
                    if (!isSymlink)
                    {
                        AccumulateDirectoryStats(
                            fullPath,
                            clusterCache,
                            ref totalFiles,
                            ref totalDirs,
                            ref totalLogical,
                            ref totalOnDisk,
                            ct);
                    }
                }
                else
                {
                    allDirs = false;
                    totalFiles++;
                    var len = SafeGetFileLength(fullPath);
                    totalLogical += len;
                    totalOnDisk += GetFileSizeOnDiskBytes(fullPath, len, attrs, clusterCache);
                }
            }

            var commonParent = ComputeCommonParentDirectory(validItems.Select(v => v.FullPath).ToList()) ?? string.Empty;
            return CreatePropertiesReport(
                displayName: $"{validItems.Count} items selected",
                fullPath: commonParent,
                parentDirectory: commonParent,
                isMultiSelection: true,
                itemCount: validItems.Count,
                fileCount: totalFiles,
                directoryCount: totalDirs,
                isDirectory: allDirs,
                isSymlink: false,
                linkTarget: null,
                logicalSizeBytes: totalLogical,
                sizeOnDiskBytes: totalOnDisk,
                createdUtc: null,
                modifiedUtc: null,
                accessedUtc: null,
                attributes: commonAttrs);
        }, ct);
    }

    private static FilePropertiesReport CreatePropertiesReport(
        string displayName,
        string fullPath,
        string parentDirectory,
        bool isMultiSelection,
        int itemCount,
        int fileCount,
        int directoryCount,
        bool isDirectory,
        bool isSymlink,
        string? linkTarget,
        long logicalSizeBytes,
        long sizeOnDiskBytes,
        DateTimeOffset? createdUtc,
        DateTimeOffset? modifiedUtc,
        DateTimeOffset? accessedUtc,
        FileAttributes attributes) =>
        new(
            DisplayName: displayName,
            FullPath: fullPath,
            ParentDirectory: parentDirectory,
            IsMultiSelection: isMultiSelection,
            ItemCount: itemCount,
            FileCount: fileCount,
            DirectoryCount: directoryCount,
            IsDirectory: isDirectory,
            IsSymlink: isSymlink,
            LinkTarget: linkTarget,
            LogicalSizeBytes: logicalSizeBytes,
            SizeOnDiskBytes: sizeOnDiskBytes,
            CreatedUtc: createdUtc,
            ModifiedUtc: modifiedUtc,
            AccessedUtc: accessedUtc,
            Attributes: attributes,
            IsReadOnly: (attributes & FileAttributes.ReadOnly) != 0,
            IsHidden: (attributes & FileAttributes.Hidden) != 0,
            IsSystem: (attributes & FileAttributes.System) != 0,
            IsArchive: (attributes & FileAttributes.Archive) != 0,
            IsCompressed: (attributes & FileAttributes.Compressed) != 0,
            IsEncrypted: (attributes & FileAttributes.Encrypted) != 0);

    private static void AccumulateDirectoryStats(
        string rootDirectory,
        Dictionary<string, long> clusterCache,
        ref int fileCount,
        ref int dirCount,
        ref long logicalBytes,
        ref long sizeOnDiskBytes,
        CancellationToken ct)
    {
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((rootDirectory, 0));

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (current, depth) = stack.Pop();

            try
            {
                var enumerable = new FileSystemEnumerable<(bool IsDir, string FullPath, long Length, FileAttributes Attrs)>(
                    current,
                    (ref FileSystemEntry entry) => (entry.IsDirectory, entry.ToFullPath(), entry.IsDirectory ? 0L : entry.Length, entry.Attributes),
                    enumOpts);

                foreach (var entry in enumerable)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsDir)
                    {
                        dirCount++;
                        if (depth < 64)
                        {
                            stack.Push((entry.FullPath, depth + 1));
                        }
                    }
                    else
                    {
                        fileCount++;
                        logicalBytes += entry.Length;
                        sizeOnDiskBytes += GetFileSizeOnDiskBytes(entry.FullPath, entry.Length, entry.Attrs, clusterCache);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }
    }

    private static long GetFileSizeOnDiskBytes(
        string filePath,
        long logicalBytes,
        FileAttributes attrs,
        Dictionary<string, long> clusterCache)
    {
        if (logicalBytes <= 0)
        {
            return 0;
        }

        if (!OperatingSystem.IsWindows())
        {
            return RoundUpToCluster(logicalBytes, 4096);
        }

        var clusterSize = GetVolumeClusterSizeBytes(filePath, clusterCache);
        var win32Path = filePath.Length >= 260 ? EnsureExtendedPathPrefix(filePath) : filePath;

        var low = GetCompressedFileSizeW(win32Path, out var high);
        if (low == INVALID_FILE_SIZE && Marshal.GetLastWin32Error() != 0)
        {
            return RoundUpToCluster(logicalBytes, clusterSize);
        }

        var allocated = ((long)high << 32) | low;
        if ((attrs & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
        {
            return allocated;
        }

        return RoundUpToCluster(allocated > 0 ? allocated : logicalBytes, clusterSize);
    }

    private static long GetVolumeClusterSizeBytes(string path, Dictionary<string, long> clusterCache)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return 4096;
        }

        var normalizedRoot = EnsureTrailingSeparator(root);
        if (clusterCache.TryGetValue(normalizedRoot, out var cached))
        {
            return cached;
        }

        long clusterSize = 4096;
        if (GetDiskFreeSpaceW(normalizedRoot, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
        {
            var computed = (long)sectorsPerCluster * bytesPerSector;
            if (computed > 0)
            {
                clusterSize = computed;
            }
        }

        clusterCache[normalizedRoot] = clusterSize;
        return clusterSize;
    }

    private static long RoundUpToCluster(long sizeBytes, long clusterSize)
    {
        if (sizeBytes <= 0)
        {
            return 0;
        }

        if (clusterSize <= 1)
        {
            return sizeBytes;
        }

        return ((sizeBytes + clusterSize - 1) / clusterSize) * clusterSize;
    }

    public static void SetEntryAttributes(string fullPath, bool isReadOnly, bool isHidden)
    {
        if (!TryNormalizeTargetPath(fullPath, allowDriveRoot: false, out var normalizedPath, out var pathError))
        {
            throw new ArgumentException(pathError ?? "Invalid path.", nameof(fullPath));
        }

        if (!TryGetEntryAttributes(normalizedPath, out var current))
        {
            throw new FileNotFoundException($"Entry not found: '{normalizedPath}'.", normalizedPath);
        }

        var updated = current;
        if (isReadOnly)
        {
            updated |= FileAttributes.ReadOnly;
        }
        else
        {
            updated &= ~FileAttributes.ReadOnly;
        }

        if (isHidden)
        {
            updated |= FileAttributes.Hidden;
        }
        else
        {
            updated &= ~FileAttributes.Hidden;
        }

        if (updated == 0)
        {
            updated = FileAttributes.Normal;
        }

        File.SetAttributes(normalizedPath, updated);
        LiveTerminalBus.Info($"Updated attributes on '{normalizedPath}' (ReadOnly={isReadOnly}, Hidden={isHidden}).");
    }

    // ─── Archive Compress & Extract ───────────────────────────────────────────

    public static bool IsArchiveFile(string? path) =>
        ArchiveVolumeGrouper.IsSupportedArchivePath(path);

    public static async Task<FileOperationBatchResult> CompressEntriesAsync(
        IReadOnlyList<string> sourcePaths,
        string destinationArchivePath,
        ArchiveFormat format,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (sourcePaths is null || sourcePaths.Count == 0)
        {
            return new FileOperationBatchResult(0, 0, 0, [], []);
        }

        if (!TryNormalizeTargetPath(destinationArchivePath, allowDriveRoot: false, out var archivePath, out var destError))
        {
            return new FileOperationBatchResult(0, 0, sourcePaths.Count, [], [destError ?? "Invalid destination archive path."]);
        }

        var archiveName = Path.GetFileName(archivePath);
        if (!IsValidFileName(archiveName, out var nameError))
        {
            return new FileOperationBatchResult(0, 0, sourcePaths.Count, [], [nameError ?? "Invalid archive filename."]);
        }

        var archiveParent = Path.GetDirectoryName(archivePath);
        if (string.IsNullOrEmpty(archiveParent))
        {
            return new FileOperationBatchResult(0, 0, sourcePaths.Count, [], [$"Cannot determine parent directory for '{archivePath}'."]);
        }

        var validSources = new List<string>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var failed = 0;

        foreach (var raw in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryNormalizeTargetPath(raw, allowDriveRoot: false, out var srcPath, out var srcErr))
            {
                failed++;
                errors.Add(srcErr ?? $"Invalid source path '{raw}'.");
                continue;
            }

            if (!seen.Add(srcPath))
            {
                skipped++;
                continue;
            }

            if (!EntryExistsOnDisk(srcPath))
            {
                failed++;
                errors.Add($"Source not found: '{srcPath}'.");
                continue;
            }

            if (string.Equals(srcPath, archivePath, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                errors.Add($"Destination archive '{archivePath}' cannot overwrite one of its own inputs.");
                continue;
            }

            validSources.Add(srcPath);
        }

        if (validSources.Count == 0)
        {
            return new FileOperationBatchResult(0, skipped, failed, [], errors);
        }

        Directory.CreateDirectory(archiveParent);

        if (format == ArchiveFormat.Zip)
        {
            return await CompressZipAsync(validSources, archivePath, skipped, failed, errors, progress, ct)
                .ConfigureAwait(false);
        }

        return await CompressSevenZipAsync(validSources, archivePath, skipped, failed, errors, progress, ct)
            .ConfigureAwait(false);
    }

    private static async Task<FileOperationBatchResult> CompressZipAsync(
        IReadOnlyList<string> validSources,
        string archivePath,
        int skipped,
        int failed,
        List<string> errors,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var commonParent = ComputeCommonParentDirectory(validSources);

        var (entriesToZip, emptyDirsToZip, totalBytes) = await Task.Run(() =>
        {
            var files = new List<(string FullPath, string EntryName, long Length)>();
            var emptyDirs = new List<string>();
            var bytes = 0L;

            foreach (var src in validSources)
            {
                ct.ThrowIfCancellationRequested();
                var baseDir = commonParent ?? Path.GetDirectoryName(src) ?? string.Empty;

                if (Directory.Exists(src))
                {
                    if (TryGetEntryAttributes(src, out var attrs) && (attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    CollectZipTree(src, baseDir, archivePath, files, emptyDirs, ref bytes, ct);
                }
                else
                {
                    var rel = string.IsNullOrEmpty(baseDir)
                        ? Path.GetFileName(src)
                        : Path.GetRelativePath(baseDir, src);
                    var len = SafeGetFileLength(src);
                    files.Add((src, NormalizeArchiveEntryName(rel), len));
                    bytes += len;
                }
            }

            return (files, emptyDirs, bytes);
        }, ct).ConfigureAwait(false);

        var tracker = new TransferProgressTracker("Compressing ZIP", Math.Max(1, entriesToZip.Count), totalBytes, progress);
        tracker.Report(archivePath, force: true);

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSizeBytes);
        try
        {
            await using var fs = new FileStream(
                archivePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                65536,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);

            foreach (var emptyDir in emptyDirsToZip)
            {
                ct.ThrowIfCancellationRequested();
                var dirEntryName = NormalizeArchiveEntryName(emptyDir).TrimEnd('/') + "/";
                archive.CreateEntry(dirEntryName);
            }

            var archivedCount = 0;
            foreach (var item in entriesToZip)
            {
                ct.ThrowIfCancellationRequested();
                var entry = archive.CreateEntry(item.EntryName, CompressionLevel.Optimal);
                var modified = SafeGetUtc(() => File.GetLastWriteTimeUtc(item.FullPath));
                if (modified.HasValue)
                {
                    try { entry.LastWriteTime = new DateTimeOffset(modified.Value, TimeSpan.Zero); } catch { }
                }

                await using var entryStream = entry.Open();
                await using var srcStream = new FileStream(
                    item.FullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    65536,
                    FileOptions.SequentialScan | FileOptions.Asynchronous);

                int read;
                while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, CopyBufferSizeBytes), ct).ConfigureAwait(false)) > 0)
                {
                    await entryStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    tracker.AddBytes(read, item.EntryName);
                }

                archivedCount++;
                tracker.AdvanceFile(0, item.EntryName);
            }

            tracker.Report(archivePath, force: true);
            LiveTerminalBus.Success($"Created ZIP archive '{archivePath}' ({archivedCount} file(s), {emptyDirsToZip.Count} empty folder(s)).");
            return new FileOperationBatchResult(validSources.Count, skipped, failed, [archivePath], errors);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(archivePath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(archivePath);
            failed += validSources.Count;
            errors.Add($"Failed to create ZIP archive '{archivePath}': {ex.Message}");
            LiveTerminalBus.Error($"ZIP compression failed: {ex.Message}");
            return new FileOperationBatchResult(0, skipped, failed, [], errors);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CollectZipTree(
        string directoryPath,
        string baseRoot,
        string excludedArchivePath,
        List<(string FullPath, string EntryName, long Length)> files,
        List<string> emptyDirs,
        ref long totalBytes,
        CancellationToken ct)
    {
        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        var hasAnyChild = false;

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(file, excludedArchivePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            hasAnyChild = true;
            var rel = string.IsNullOrEmpty(baseRoot)
                ? Path.GetFileName(file)
                : Path.GetRelativePath(baseRoot, file);
            var len = SafeGetFileLength(file);
            files.Add((file, NormalizeArchiveEntryName(rel), len));
            totalBytes += len;
        }

        foreach (var subDir in Directory.EnumerateDirectories(directoryPath, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetEntryAttributes(subDir, out var subAttrs) && (subAttrs & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            hasAnyChild = true;
            CollectZipTree(subDir, baseRoot, excludedArchivePath, files, emptyDirs, ref totalBytes, ct);
        }

        if (!hasAnyChild)
        {
            var relDir = string.IsNullOrEmpty(baseRoot)
                ? Path.GetFileName(directoryPath)
                : Path.GetRelativePath(baseRoot, directoryPath);
            if (!string.IsNullOrEmpty(relDir) && relDir != ".")
            {
                emptyDirs.Add(relDir);
            }
        }
    }

    private static async Task<FileOperationBatchResult> CompressSevenZipAsync(
        IReadOnlyList<string> validSources,
        string archivePath,
        int skipped,
        int failed,
        List<string> errors,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var commonParent = ComputeCommonParentDirectory(validSources);
        var sevenZipExe = ResolveSevenZipExecutable();
        var args = new List<string>();
        string executable;
        string? workingDir = null;

        TryDeleteFileQuietly(archivePath);

        if (sevenZipExe is not null)
        {
            executable = sevenZipExe;
            args.Add("a");
            args.Add("-t7z");
            args.Add("-y");
            args.Add("--");
            args.Add(archivePath);

            if (!string.IsNullOrEmpty(commonParent))
            {
                workingDir = commonParent;
                foreach (var src in validSources)
                {
                    args.Add(Path.GetRelativePath(commonParent, src));
                }
            }
            else
            {
                args.AddRange(validSources);
            }
        }
        else
        {
            executable = ResolveWindowsTarExecutable();
            args.Add("-c");
            args.Add("--format=7zip");
            args.Add("-f");
            args.Add(archivePath);

            if (!string.IsNullOrEmpty(commonParent))
            {
                args.Add("-C");
                args.Add(commonParent);
                foreach (var src in validSources)
                {
                    args.Add(Path.GetRelativePath(commonParent, src));
                }
            }
            else
            {
                foreach (var src in validSources)
                {
                    var itemParent = Path.GetDirectoryName(src);
                    if (!string.IsNullOrEmpty(itemParent))
                    {
                        args.Add("-C");
                        args.Add(itemParent);
                        args.Add(Path.GetFileName(src));
                    }
                    else
                    {
                        args.Add(src);
                    }
                }
            }
        }

        progress?.Report(new OperationProgress("Compressing 7z", Path.GetFileName(archivePath), 0, validSources.Count, 0, 0, 0, 0, 0));
        LiveTerminalBus.Command(FormatCommandForLog(executable, args));

        try
        {
            var (exitCode, stdout, stderr) = await RunExternalProcessAsync(executable, args, workingDir, ct).ConfigureAwait(false);
            LogProcessOutput(stdout, stderr, exitCode);

            if (exitCode != 0 || !File.Exists(archivePath))
            {
                TryDeleteFileQuietly(archivePath);
                var errMsg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim()
                    : !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim()
                    : $"Archiver exited with code {exitCode}.";
                errors.Add(errMsg);
                return new FileOperationBatchResult(0, skipped, failed + validSources.Count, [], errors);
            }

            progress?.Report(new OperationProgress("Compressing 7z", archivePath, validSources.Count, validSources.Count, 0, 0, 0, 0, 0));
            LiveTerminalBus.Success($"Created 7z archive '{archivePath}'.");
            return new FileOperationBatchResult(validSources.Count, skipped, failed, [archivePath], errors);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(archivePath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(archivePath);
            errors.Add($"7z compression failed: {ex.Message}");
            LiveTerminalBus.Error($"7z compression failed: {ex.Message}");
            return new FileOperationBatchResult(0, skipped, failed + validSources.Count, [], errors);
        }
    }

    public static async Task<FileOperationBatchResult> ExtractArchiveAsync(
        string archivePath,
        string destinationDirectory,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!TryNormalizeTargetPath(archivePath, allowDriveRoot: false, out var normalizedArchive, out var srcError))
        {
            return new FileOperationBatchResult(0, 0, 1, [], [srcError ?? "Invalid archive path."]);
        }

        if (!File.Exists(normalizedArchive))
        {
            return new FileOperationBatchResult(0, 0, 1, [], [$"Archive file does not exist: '{normalizedArchive}'."]);
        }

        if (!TryNormalizeTargetPath(destinationDirectory, allowDriveRoot: true, out var normalizedDest, out var destError))
        {
            return new FileOperationBatchResult(0, 0, 1, [], [destError ?? "Invalid destination directory."]);
        }

        Directory.CreateDirectory(normalizedDest);

        var ext = Path.GetExtension(normalizedArchive);
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return await ExtractZipAsync(normalizedArchive, normalizedDest, progress, ct).ConfigureAwait(false);
        }

        // Wave 5: Prefer bundled LGPL 7z.dll / ZstdSharp native engine (zero external 7z.exe install required)
        if (ArchiveNativeHost.EnsureInitialized(out _, out _) ||
            normalizedArchive.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase) ||
            normalizedArchive.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase) ||
            normalizedArchive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            normalizedArchive.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            var batch = await ArchiveEngineService.ExtractBatchAsync(
                [normalizedArchive],
                normalizedDest,
                ArchiveExtractionMode.MergeIntoSingleFolder,
                FileCollisionBehavior.Overwrite,
                password: null,
                specificEntryIndices: null,
                progress: progress,
                ct: ct).ConfigureAwait(false);
            return new FileOperationBatchResult(
                batch.EntriesProcessed,
                batch.SkippedCount,
                batch.FailedCount,
                batch.CreatedPaths,
                batch.Errors);
        }

        return await ExtractExternalArchiveAsync(normalizedArchive, normalizedDest, progress, ct).ConfigureAwait(false);
    }

    private static async Task<FileOperationBatchResult> ExtractZipAsync(
        string archivePath,
        string destinationDirectory,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var normalizedDestRoot = EnsureTrailingSeparator(Path.GetFullPath(destinationDirectory));
        var normalizedDestNoSep = Path.TrimEndingDirectorySeparator(normalizedDestRoot);
        var createdPaths = new List<string>();
        var errors = new List<string>();
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSizeBytes);

        try
        {
            await using var fs = new FileStream(
                archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                65536,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var totalEntries = archive.Entries.Count;
            var totalBytes = archive.Entries.Sum(e => Math.Max(0L, e.Length));
            var tracker = new TransferProgressTracker("Extracting ZIP", Math.Max(1, totalEntries), totalBytes, progress);
            tracker.Report(archivePath, force: true);

            var succeeded = 0;

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var sanitizedRelative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(sanitizedRelative))
                {
                    throw new InvalidDataException($"Blocked rooted Zip-Slip archive entry '{entry.FullName}'.");
                }

                var fullDestPath = Path.GetFullPath(Path.Combine(normalizedDestNoSep, sanitizedRelative));
                var isDirEntry = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || string.IsNullOrEmpty(entry.Name);

                // Strict Zip-Slip path traversal guard
                var insideRoot = fullDestPath.StartsWith(normalizedDestRoot, StringComparison.OrdinalIgnoreCase) ||
                                 (isDirEntry && string.Equals(Path.TrimEndingDirectorySeparator(fullDestPath), normalizedDestNoSep, StringComparison.OrdinalIgnoreCase));
                if (!insideRoot)
                {
                    throw new InvalidDataException($"Blocked Zip-Slip path traversal entry '{entry.FullName}' -> '{fullDestPath}'.");
                }

                if (isDirEntry)
                {
                    Directory.CreateDirectory(fullDestPath);
                    if (!string.Equals(Path.TrimEndingDirectorySeparator(fullDestPath), normalizedDestNoSep, StringComparison.OrdinalIgnoreCase))
                    {
                        createdPaths.Add(fullDestPath);
                        succeeded++;
                    }

                    tracker.AdvanceFile(0, entry.FullName);
                    continue;
                }

                var entryParent = Path.GetDirectoryName(fullDestPath);
                if (!string.IsNullOrEmpty(entryParent))
                {
                    Directory.CreateDirectory(entryParent);
                }

                await using (var entryStream = entry.Open())
                await using (var outStream = new FileStream(
                    fullDestPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    65536,
                    FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    int read;
                    while ((read = await entryStream.ReadAsync(buffer.AsMemory(0, CopyBufferSizeBytes), ct).ConfigureAwait(false)) > 0)
                    {
                        await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        tracker.AddBytes(read, entry.FullName);
                    }
                }

                try
                {
                    if (entry.LastWriteTime != DateTimeOffset.MinValue)
                    {
                        File.SetLastWriteTimeUtc(fullDestPath, entry.LastWriteTime.UtcDateTime);
                    }
                }
                catch
                {
                }

                createdPaths.Add(fullDestPath);
                succeeded++;
                tracker.AdvanceFile(0, entry.FullName);
            }

            LiveTerminalBus.Success($"Extracted ZIP '{Path.GetFileName(archivePath)}' ({succeeded} entry/entries) into '{destinationDirectory}'.");
            return new FileOperationBatchResult(succeeded, 0, 0, createdPaths, errors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"ZIP extraction failed for '{archivePath}': {ex.Message}");
            LiveTerminalBus.Error($"ZIP extraction failed: {ex.Message}");
            return new FileOperationBatchResult(0, 0, 1, createdPaths, errors);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static bool ValidateExternalArchiveEntryPaths(
        IEnumerable<string> entryPaths,
        string destinationDirectory,
        out string? violationReason)
    {
        var destFull = EnsureTrailingSeparator(Path.GetFullPath(destinationDirectory));

        foreach (var raw in entryPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var cleaned = raw.Trim().Replace('/', '\\');
            if (Path.IsPathRooted(cleaned) || cleaned.StartsWith("\\", StringComparison.Ordinal) ||
                (cleaned.Length >= 2 && cleaned[1] == ':'))
            {
                violationReason = $"Archive entry '{raw}' uses an absolute path (blocked for Zip-Slip protection).";
                return false;
            }

            var segments = cleaned.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s == ".."))
            {
                violationReason = $"Archive entry '{raw}' attempts parent directory traversal ('..') outside destination.";
                return false;
            }

            try
            {
                var candidate = Path.GetFullPath(Path.Combine(destFull, cleaned));
                if (!candidate.StartsWith(destFull, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(EnsureTrailingSeparator(candidate), destFull, StringComparison.OrdinalIgnoreCase))
                {
                    violationReason = $"Archive entry '{raw}' resolves outside destination directory '{destinationDirectory}'.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                violationReason = $"Archive entry '{raw}' has an invalid path: {ex.Message}";
                return false;
            }
        }

        violationReason = null;
        return true;
    }

    private static async Task<FileOperationBatchResult> ExtractExternalArchiveAsync(
        string archivePath,
        string destinationDirectory,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var cleanDest = IsDriveOrShareRoot(destinationDirectory)
            ? EnsureTrailingSeparator(destinationDirectory)
            : Path.TrimEndingDirectorySeparator(destinationDirectory);

        var sevenZipExe = ResolveSevenZipExecutable();
        string executable;
        List<string> args;

        if (sevenZipExe is not null)
        {
            // Pre-flight Zip-Slip & symlink inspection via `7z l -slt`
            var (listCode, listOut, _) = await RunExternalProcessAsync(
                sevenZipExe, ["l", "-slt", archivePath], workingDirectory: null, ct).ConfigureAwait(false);
            if (listCode == 0 && !string.IsNullOrWhiteSpace(listOut))
            {
                var listedPaths = new List<string>();
                foreach (var rawLine in listOut.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.StartsWith("Path = ", StringComparison.OrdinalIgnoreCase))
                    {
                        var entry = line["Path = ".Length..].Trim();
                        if (!string.Equals(entry, archivePath, StringComparison.OrdinalIgnoreCase))
                        {
                            listedPaths.Add(entry);
                        }
                    }
                    else if (line.StartsWith("Symbolic Link = ", StringComparison.OrdinalIgnoreCase) &&
                             line.Length > "Symbolic Link = ".Length)
                    {
                        var symMsg = $"Blocked archive extraction: '{Path.GetFileName(archivePath)}' contains a symbolic link entry ({line}).";
                        LiveTerminalBus.Error(symMsg);
                        return new FileOperationBatchResult(0, 0, 1, [], [symMsg]);
                    }
                }

                if (!ValidateExternalArchiveEntryPaths(listedPaths, cleanDest, out var violation))
                {
                    LiveTerminalBus.Error(violation!);
                    return new FileOperationBatchResult(0, 0, 1, [], [violation!]);
                }
            }

            executable = sevenZipExe;
            args =
            [
                "x",
                archivePath,
                "-o" + cleanDest,
                "-y",
                "-snld"
            ];
        }
        else
        {
            executable = ResolveWindowsTarExecutable();
            // Pre-flight Zip-Slip inspection via `tar -tf`
            var (listCode, listOut, _) = await RunExternalProcessAsync(
                executable, ["-tf", archivePath], workingDirectory: null, ct).ConfigureAwait(false);
            if (listCode == 0 && !string.IsNullOrWhiteSpace(listOut))
            {
                var listedPaths = listOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!ValidateExternalArchiveEntryPaths(listedPaths, cleanDest, out var violation))
                {
                    LiveTerminalBus.Error(violation!);
                    return new FileOperationBatchResult(0, 0, 1, [], [violation!]);
                }
            }

            args =
            [
                "-xf",
                archivePath,
                "-C",
                cleanDest
            ];
        }

        progress?.Report(new OperationProgress("Extracting Archive", Path.GetFileName(archivePath), 0, 1, 0, 0, 0, 0, 0));
        LiveTerminalBus.Command(FormatCommandForLog(executable, args));

        try
        {
            var (exitCode, stdout, stderr) = await RunExternalProcessAsync(executable, args, workingDirectory: null, ct).ConfigureAwait(false);
            LogProcessOutput(stdout, stderr, exitCode);

            if (exitCode != 0)
            {
                var errMsg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim()
                    : !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim()
                    : $"Extractor exited with code {exitCode}.";
                return new FileOperationBatchResult(0, 0, 1, [], [errMsg]);
            }

            progress?.Report(new OperationProgress("Extracting Archive", destinationDirectory, 1, 1, 0, 0, 0, 0, 0));
            LiveTerminalBus.Success($"Extracted '{Path.GetFileName(archivePath)}' into '{destinationDirectory}'.");
            return new FileOperationBatchResult(1, 0, 0, [destinationDirectory], []);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Error($"Archive extraction failed: {ex.Message}");
            return new FileOperationBatchResult(0, 0, 1, [], [$"Extraction failed for '{archivePath}': {ex.Message}"]);
        }
    }

    private static string? ResolveSevenZipExecutable()
    {
        var candidates = new List<string>
        {
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe"
        };

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf))
        {
            candidates.Add(Path.Combine(pf, "7-Zip", "7z.exe"));
        }

        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(pf86))
        {
            candidates.Add(Path.Combine(pf86, "7-Zip", "7z.exe"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "7z.exe"));
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ResolveWindowsTarExecutable()
    {
        var sysRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (string.IsNullOrWhiteSpace(sysRoot))
        {
            sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }

        if (!string.IsNullOrWhiteSpace(sysRoot))
        {
            var sysTar = Path.Combine(sysRoot, "System32", "tar.exe");
            if (File.Exists(sysTar))
            {
                return sysTar;
            }
        }

        return "tar.exe";
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunExternalProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start process '{executable}'.");

        // Drain stdout & stderr concurrently before waiting for exit to prevent pipe deadlocks
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, stdout, stderr);
    }

    private static void LogProcessOutput(string stdout, string stderr, int exitCode)
    {
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            LiveTerminalBus.Output(stdout);
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (exitCode == 0)
            {
                LiveTerminalBus.Warn(stderr);
            }
            else
            {
                LiveTerminalBus.Error(stderr);
            }
        }
    }

    private static string FormatCommandForLog(string executable, IReadOnlyList<string> args)
    {
        static string QuoteIfNeeded(string s) =>
            s.Contains(' ') || s.Contains('\t') ? $"\"{s}\"" : s;

        return $"{QuoteIfNeeded(executable)} {string.Join(' ', args.Select(QuoteIfNeeded))}";
    }

    // ─── Naming & Path Helpers ────────────────────────────────────────────────

    private static string GenerateCopySuffixPath(string parentDir, string itemName, bool isDirectory)
    {
        SplitNameAndExtension(itemName, isDirectory, out var stem, out var ext);

        var firstCandidate = Path.Combine(parentDir, $"{stem} - Copy{ext}");
        if (!EntryExistsOnDisk(firstCandidate))
        {
            return firstCandidate;
        }

        var counter = 2;
        while (true)
        {
            var candidate = Path.Combine(parentDir, $"{stem} - Copy ({counter++}){ext}");
            if (!EntryExistsOnDisk(candidate))
            {
                return candidate;
            }
        }
    }

    private static string GenerateUniquePath(string parentDir, string baseName, bool isDirectory, string suffixFormat)
    {
        var first = Path.Combine(parentDir, baseName);
        if (!EntryExistsOnDisk(first))
        {
            return first;
        }

        SplitNameAndExtension(baseName, isDirectory, out var stem, out var ext);
        var counter = 2;
        while (true)
        {
            var suffixedStem = string.Format(suffixFormat, stem, counter++);
            var candidate = Path.Combine(parentDir, suffixedStem + ext);
            if (!EntryExistsOnDisk(candidate))
            {
                return candidate;
            }
        }
    }

    private static void SplitNameAndExtension(string itemName, bool isDirectory, out string stem, out string ext)
    {
        if (isDirectory)
        {
            stem = itemName;
            ext = string.Empty;
            return;
        }

        var parsedStem = Path.GetFileNameWithoutExtension(itemName);
        var parsedExt = Path.GetExtension(itemName);
        if (string.IsNullOrEmpty(parsedStem))
        {
            // Dotfiles like ".gitignore" should keep their full name as the stem
            stem = itemName;
            ext = string.Empty;
        }
        else
        {
            stem = parsedStem;
            ext = parsedExt;
        }
    }

    private static string? ComputeCommonParentDirectory(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return null;
        }

        var parents = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent))
            {
                return null;
            }

            parents.Add(Path.TrimEndingDirectorySeparator(parent));
        }

        var candidate = parents[0];
        while (!string.IsNullOrEmpty(candidate))
        {
            var candidateWithSep = EnsureTrailingSeparator(candidate);
            var allMatch = parents.All(p =>
                string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase) ||
                EnsureTrailingSeparator(p).StartsWith(candidateWithSep, StringComparison.OrdinalIgnoreCase));

            if (allMatch)
            {
                return candidate;
            }

            var next = Path.GetDirectoryName(candidate);
            candidate = string.IsNullOrEmpty(next) ? string.Empty : Path.TrimEndingDirectorySeparator(next);
        }

        return null;
    }

    private static string NormalizeArchiveEntryName(string relativePath) =>
        relativePath.Replace('\\', '/').TrimStart('/');

    private static string? SafeResolveLinkTarget(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo? target = isDirectory
                ? Directory.ResolveLinkTarget(path, returnFinalTarget: false)
                : File.ResolveLinkTarget(path, returnFinalTarget: false);
            return target?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static long SafeGetFileLength(string filePath)
    {
        try { return new FileInfo(filePath).Length; } catch { return 0; }
    }

    private static DateTime? SafeGetUtc(Func<DateTime> getter)
    {
        try
        {
            var dt = getter();
            return dt == DateTime.MinValue ? null : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? SafeGetDateTimeOffset(Func<DateTime> utcGetter)
    {
        var utc = SafeGetUtc(utcGetter);
        return utc.HasValue ? new DateTimeOffset(utc.Value, TimeSpan.Zero) : null;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    // ─── Progress Helper ──────────────────────────────────────────────────────

    private sealed class TransferProgressTracker
    {
        private readonly string _phase;
        private readonly int _totalFiles;
        private readonly long _totalBytes;
        private readonly IProgress<OperationProgress>? _progress;
        private readonly long _startTimestamp;
        private long _lastReportTimestamp;
        private int _processedFiles;
        private long _processedBytes;

        public TransferProgressTracker(string phase, int totalFiles, long totalBytes, IProgress<OperationProgress>? progress)
        {
            _phase = phase;
            _totalFiles = totalFiles;
            _totalBytes = totalBytes;
            _progress = progress;
            _startTimestamp = Stopwatch.GetTimestamp();
            _lastReportTimestamp = _startTimestamp;
        }

        public void AddBytes(long bytes, string currentItem)
        {
            _processedBytes += bytes;
            Report(currentItem, force: false);
        }

        public void AdvanceFile(long extraBytes, string currentItem)
        {
            _processedFiles++;
            _processedBytes += extraBytes;
            Report(currentItem, force: true);
        }

        public void Report(string currentItem, bool force)
        {
            if (_progress is null)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (!force && Stopwatch.GetElapsedTime(_lastReportTimestamp, now).TotalMilliseconds < ProgressReportIntervalMs)
            {
                return;
            }

            _lastReportTimestamp = now;
            var elapsedSeconds = Stopwatch.GetElapsedTime(_startTimestamp, now).TotalSeconds;
            var mbPerSec = elapsedSeconds > 0.005
                ? _processedBytes / (1024.0 * 1024.0) / elapsedSeconds
                : 0.0;

            _progress.Report(new OperationProgress(
                Phase: _phase,
                CurrentItem: currentItem,
                ProcessedFiles: Math.Min(_processedFiles, _totalFiles),
                TotalFiles: _totalFiles,
                ProcessedBytes: _processedBytes,
                TotalBytes: _totalBytes,
                ThroughputMegabytesPerSec: mbPerSec,
                VssFilesRead: 0,
                SkippedLockedFiles: 0));
        }
    }

    // ─── Win32 & Shell COM Interop ────────────────────────────────────────────

    private const uint FO_DELETE = 0x0003;
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_ADDUNDORECORD = 0x20000000;
    private const uint INVALID_FILE_SIZE = 0xFFFFFFFF;

    [ComImport]
    [Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperationComClass
    {
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(nint pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(nint popd);
        [PreserveSig] int SetProperties(nint pproparray);
        [PreserveSig] int SetOwnerWindow(nint hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems(nint punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, nint pfopsItem);
        [PreserveSig] int RenameItems(nint punkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, nint pfopsItem);
        [PreserveSig] int MoveItems(nint punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, nint pfopsItem);
        [PreserveSig] int CopyItems(nint punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, nint pfopsItem);
        [PreserveSig] int DeleteItems(nint punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, nint pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW64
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct SHFILEOPSTRUCTW32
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

    private const uint VIRTUAL_STORAGE_TYPE_DEVICE_UNKNOWN = 0;
    private const uint VIRTUAL_STORAGE_TYPE_DEVICE_ISO = 1;
    private const uint VIRTUAL_STORAGE_TYPE_DEVICE_VHD = 2;
    private const uint VIRTUAL_STORAGE_TYPE_DEVICE_VHDX = 3;
    private const uint VIRTUAL_DISK_ACCESS_DETACH = 0x00040000;
    private const uint VIRTUAL_DISK_ACCESS_ALL = 0x003F0000;
    private static readonly Guid VirtualStorageTypeVendorMicrosoft = new("ec984aec-a0f9-47e9-901f-71415a66345b");

    [StructLayout(LayoutKind.Sequential)]
    private struct VIRTUAL_STORAGE_TYPE
    {
        public uint DeviceId;
        public Guid VendorId;
    }

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint OpenVirtualDisk(
        ref VIRTUAL_STORAGE_TYPE virtualStorageType,
        [MarshalAs(UnmanagedType.LPWStr)] string path,
        uint virtualDiskAccessMask,
        uint flags,
        nint parameters,
        out SafeFileHandle handle);

    [DllImport("virtdisk.dll", ExactSpelling = true)]
    private static extern uint DetachVirtualDisk(
        SafeFileHandle virtualDiskHandle,
        uint flags,
        uint providerSpecificFlags);

    private const int ERROR_MORE_DATA = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public uint dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;
        public uint ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmStartSession(
        out uint pSessionHandle,
        int dwSessionFlags,
        [Out] char[] strSessionKey);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? rgsFileNames,
        uint nApplications,
        nint rgApplications,
        uint nServices,
        nint rgServices);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHFileOperationW64(ref SHFILEOPSTRUCTW64 lpFileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHFileOperationW32(ref SHFILEOPSTRUCTW32 lpFileOp);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpFileName,
        out uint lpFileSizeHigh);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(
        [MarshalAs(UnmanagedType.LPWStr)] string? lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszFileName,
        [Out] char[] lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszLongPath,
        [Out] char[] lpszShortPath,
        uint cchBuffer);

    private static bool TryGetVolumePathName(string path, out string volumePath)
    {
        volumePath = string.Empty;
        var buffer = new char[Math.Max(260, path.Length + 16)];
        if (GetVolumePathNameW(path, buffer, (uint)buffer.Length))
        {
            var len = Array.IndexOf(buffer, '\0');
            volumePath = len >= 0 ? new string(buffer, 0, len) : new string(buffer);
            return !string.IsNullOrWhiteSpace(volumePath);
        }

        return false;
    }

    private static bool TryGetShortPath(string longPath, out string shortPath)
    {
        shortPath = string.Empty;
        var needed = GetShortPathNameW(longPath, [], 0);
        if (needed == 0)
        {
            return false;
        }

        var buffer = new char[needed + 2];
        var written = GetShortPathNameW(longPath, buffer, (uint)buffer.Length);
        if (written == 0 || written >= buffer.Length)
        {
            return false;
        }

        shortPath = new string(buffer, 0, (int)written);
        return true;
    }
}
