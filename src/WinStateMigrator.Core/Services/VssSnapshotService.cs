using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinStateMigrator.Core.Services;

public interface IVssFileReader : IDisposable
{
    (Stream Stream, bool UsedVss) OpenForBackupRead(string absoluteFilePath);

    /// <summary>
    /// Opens a file directly from a Volume Shadow Copy after a direct FileStream open succeeded
    /// but reading failed due to an active byte-range lock (e.g. LevelDB/SQLite LockFileEx).
    /// </summary>
    Stream OpenFromVssFallback(string absoluteFilePath, IOException readException)
        => throw readException;
}

/// <summary>
/// Opens files with FileShare.ReadWrite | FileShare.Delete first, and lazily falls back
/// to a per-volume Windows Volume Shadow Copy (Win32_ShadowCopy + CreateFileW on GLOBALROOT)
/// when an exclusive lock is encountered and the process is running elevated.
/// </summary>
public sealed class VssSnapshotService : IVssFileReader
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagSequentialScan = 0x08000000;

    private readonly Dictionary<string, string?> _volumeDeviceObjects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _createdShadowIds = [];
    private bool _disposed;

    public (Stream Stream, bool UsedVss) OpenForBackupRead(string absoluteFilePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            var directStream = new FileStream(
                absoluteFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65536,
                options: FileOptions.SequentialScan);
            return (directStream, false);
        }
        catch (IOException primaryEx)
        {
            return (OpenFromVssFallback(absoluteFilePath, primaryEx), true);
        }
    }

    public Stream OpenFromVssFallback(string absoluteFilePath, IOException readException)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!OperatingSystem.IsWindows() || !ElevationHelper.IsProcessElevated())
        {
            throw new IOException(
                $"File is locked and VSS requires Administrator privileges: {readException.Message}",
                readException);
        }

        return TryOpenViaShadowCopy(absoluteFilePath, readException);
    }

    private Stream TryOpenViaShadowCopy(string absoluteFilePath, IOException originalException)
    {
        var fullPath = Path.GetFullPath(absoluteFilePath);
        var volumeRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(volumeRoot))
        {
            throw originalException;
        }

        var deviceObject = GetOrCreateVolumeShadowDevice(volumeRoot);
        if (string.IsNullOrWhiteSpace(deviceObject))
        {
            throw new IOException(
                $"Locked file could not be read because VSS shadow copy creation failed on volume {volumeRoot}.",
                originalException);
        }

        var relativeToVolume = fullPath[volumeRoot.Length..].TrimStart('\\', '/');
        var ntShadowPath = $"{deviceObject.TrimEnd('\\')}\\{relativeToVolume}";

        var handle = CreateFileW(
            ntShadowPath,
            GenericRead,
            FileShareReadWriteDelete,
            nint.Zero,
            OpenExisting,
            FileFlagSequentialScan,
            nint.Zero);

        if (handle.IsInvalid)
        {
            var win32Err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(
                $"Failed to open file from VSS snapshot '{ntShadowPath}' (Win32 error {win32Err}).",
                new Win32Exception(win32Err));
        }

        return new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: false);
    }

    private string? GetOrCreateVolumeShadowDevice(string volumeRoot)
    {
        if (_volumeDeviceObjects.TryGetValue(volumeRoot, out var cached))
        {
            return cached;
        }

        string? deviceObject = null;
        try
        {
            var normalizedVolume = volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\";
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();

            using var shadowClass = new ManagementClass(scope, new ManagementPath("Win32_ShadowCopy"), null);
            using var inParams = shadowClass.GetMethodParameters("Create");
            inParams["Volume"] = normalizedVolume;
            inParams["Context"] = "ClientAccessible";

            using var outParams = shadowClass.InvokeMethod("Create", inParams, null);
            if (outParams is not null && Convert.ToUInt32(outParams["ReturnValue"]) == 0)
            {
                var shadowId = outParams["ShadowID"]?.ToString();
                if (!string.IsNullOrWhiteSpace(shadowId))
                {
                    _createdShadowIds.Add(shadowId);
                    using var searcher = new ManagementObjectSearcher(
                        scope,
                        new ObjectQuery($"SELECT DeviceObject FROM Win32_ShadowCopy WHERE ID = '{shadowId}'"));

                    foreach (ManagementObject obj in searcher.Get())
                    {
                        using (obj)
                        {
                            deviceObject = obj["DeviceObject"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(deviceObject))
                            {
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            deviceObject = null;
        }

        _volumeDeviceObjects[volumeRoot] = deviceObject;
        return deviceObject;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!OperatingSystem.IsWindows() || _createdShadowIds.Count == 0)
        {
            return;
        }

        foreach (var shadowId in _createdShadowIds)
        {
            try
            {
                using var shadowObj = new ManagementObject($@"\\.\root\cimv2:Win32_ShadowCopy.ID='{shadowId}'");
                shadowObj.Delete();
            }
            catch
            {
                // Best-effort cleanup of temporary VSS snapshot
            }
        }

        _createdShadowIds.Clear();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);
}
