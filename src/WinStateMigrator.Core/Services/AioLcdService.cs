using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinStateMigrator.Core.Services;

public sealed record AioLcdDeviceInfo(
    string DevicePath,
    string FriendlyName,
    string VidPid,
    int PanelMode,
    int Width,
    int Height,
    string Protocol);

/// <summary>
/// Native Windows WinUSB driver for Thermalright / ChiZhu AIO watercooler LCD screens
/// (VID_87AD&amp;PID_70DB / VID_87CD&amp;PID_70DB USBDISPLAY) — 100% built into WinState Migrator,
/// zero external apps or drivers required.
/// </summary>
public sealed class AioLcdService : IDisposable
{
    private static readonly Guid ChiZhuWinUsbGuid = new("1D4B2365-4749-48EA-B38A-7C6FDDDD7E26");
    private static readonly Guid UsbDeviceInterfaceGuid = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private static readonly string[] SupportedVidPids =
    [
        "vid_87ad&pid_70db",
        "vid_87cd&pid_70db"
    ];

    private const int ChunkSize = 16384;

    private readonly object _syncLock = new();
    private SafeFileHandle? _fileHandle;
    private nint _winUsbHandle;
    private byte _bulkOutPipe;
    private byte _bulkInPipe;

    public AioLcdDeviceInfo? ConnectedDevice { get; private set; }
    public bool IsConnected => _winUsbHandle != nint.Zero && ConnectedDevice is not null;

    /// <summary>
    /// Enumerates connected Thermalright / ChiZhu USB LCD devices via SetupAPI.
    /// </summary>
    public static List<AioLcdDeviceInfo> DiscoverDevices()
    {
        var results = new List<AioLcdDeviceInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var guid in new[] { ChiZhuWinUsbGuid, UsbDeviceInterfaceGuid })
        {
            foreach (var path in EnumerateInterfacePaths(guid))
            {
                if (!seenPaths.Add(path)) continue;

                var lower = path.ToLowerInvariant();
                var matchedVidPid = SupportedVidPids.FirstOrDefault(v => lower.Contains(v, StringComparison.OrdinalIgnoreCase));
                if (matchedVidPid is null && guid != ChiZhuWinUsbGuid)
                {
                    continue;
                }

                results.Add(new AioLcdDeviceInfo(
                    DevicePath: path,
                    FriendlyName: "Thermalright AIO LCD (USBDISPLAY)",
                    VidPid: (matchedVidPid ?? "vid_87ad&pid_70db").ToUpperInvariant(),
                    PanelMode: 0,
                    Width: 480,
                    Height: 480,
                    Protocol: "ChiZhu WinUSB Bulk"));
            }
        }

        return results;
    }

    public bool TryConnect(out string statusMessage, string? preferredDevicePath = null)
    {
        lock (_syncLock)
        {
            DisconnectInternal();

            var devices = DiscoverDevices();
            if (devices.Count == 0)
            {
                statusMessage = "No Thermalright / ChiZhu USB LCD (VID_87AD:70DB) detected. Make sure the AIO USB header is plugged in.";
                return false;
            }

            var target = !string.IsNullOrWhiteSpace(preferredDevicePath)
                ? devices.FirstOrDefault(d => d.DevicePath.Equals(preferredDevicePath, StringComparison.OrdinalIgnoreCase)) ?? devices[0]
                : devices[0];

            _fileHandle = CreateFile(
                target.DevicePath,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                nint.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED,
                nint.Zero);

            if (_fileHandle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                _fileHandle.Dispose();
                _fileHandle = null;
                statusMessage = err == 5
                    ? "Access denied opening AIO LCD — close TRCC.exe (click 'Stop Conflicting Apps') or run as Admin."
                    : $"Could not open AIO LCD USB device (Win32 error {err}). Close TRCC.exe if it is currently running.";
                return false;
            }

            if (!WinUsb_Initialize(_fileHandle, out _winUsbHandle) || _winUsbHandle == nint.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                DisconnectInternal();
                statusMessage = $"WinUsb_Initialize failed (error {err}). Close TRCC.exe if running.";
                return false;
            }

            if (!DiscoverBulkPipes(out _bulkOutPipe, out _bulkInPipe))
            {
                DisconnectInternal();
                statusMessage = "Connected to USB device, but no Bulk OUT pipe was found.";
                return false;
            }

            // Set 2-second transfer timeout on bulk pipes so writes never hang
            uint timeoutMs = 2000;
            WinUsb_SetPipePolicy(_winUsbHandle, _bulkOutPipe, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref timeoutMs);
            if (_bulkInPipe != 0)
            {
                WinUsb_SetPipePolicy(_winUsbHandle, _bulkInPipe, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref timeoutMs);
            }

            // Perform handshake to identify Panel Mode (PM) & native resolution
            int pm = 0;
            int width = 480;
            int height = 480;

            var handshake = BuildHandshakePacket();
            if (WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, handshake, (uint)handshake.Length, out _, nint.Zero) && _bulkInPipe != 0)
            {
                var response = new byte[1024];
                if (WinUsb_ReadPipe(_winUsbHandle, _bulkInPipe, response, (uint)response.Length, out var bytesRead, nint.Zero) && bytesRead >= 25)
                {
                    (pm, width, height) = ParseHandshakeResponse(response);
                }
            }

            ConnectedDevice = target with
            {
                PanelMode = pm,
                Width = width,
                Height = height
            };

            statusMessage = pm > 0
                ? $"Connected to {ConnectedDevice.FriendlyName} ({width}×{height}, PM={pm})."
                : $"Connected to {ConnectedDevice.FriendlyName} (default {width}×{height}).";
            return true;
        }
    }

    public bool SendJpegFrame(byte[] jpegBytes, int width, int height, out string error)
    {
        error = string.Empty;
        if (jpegBytes.Length == 0)
        {
            error = "Empty JPEG frame.";
            return false;
        }

        lock (_syncLock)
        {
            if (_winUsbHandle == nint.Zero || _bulkOutPipe == 0)
            {
                error = "AIO LCD is not connected.";
                return false;
            }

            var header = BuildJpegFrameHeader(width, height, jpegBytes.Length);
            if (!WriteAllBytes(header, out error))
            {
                return false;
            }

            return WriteAllBytes(jpegBytes, out error);
        }
    }

    private bool WriteAllBytes(byte[] data, out string error)
    {
        error = string.Empty;
        var offset = 0;
        var buffer = new byte[Math.Min(ChunkSize, data.Length)];

        while (offset < data.Length)
        {
            var toWrite = Math.Min(ChunkSize, data.Length - offset);
            if (buffer.Length != toWrite)
            {
                buffer = new byte[toWrite];
            }

            Buffer.BlockCopy(data, offset, buffer, 0, toWrite);
            if (!WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, buffer, (uint)toWrite, out var written, nint.Zero) || written == 0)
            {
                var err = Marshal.GetLastWin32Error();
                error = $"USB write failed (Win32 error {err}).";
                return false;
            }

            offset += (int)written;
        }

        return true;
    }

    /// <summary>
    /// Builds the 64-byte ChiZhu USBDISPLAY handshake packet (magic 0x12345678, cmd 0x01 at offset 56).
    /// </summary>
    public static byte[] BuildHandshakePacket()
    {
        var packet = new byte[64];
        packet[0] = 0x12;
        packet[1] = 0x34;
        packet[2] = 0x56;
        packet[3] = 0x78;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(56, 4), 1u);
        return packet;
    }

    /// <summary>
    /// Builds the 64-byte ChiZhu USBDISPLAY JPEG frame header (magic 0x12345678, fmt=2, width, height, subcmd=2, len).
    /// </summary>
    public static byte[] BuildJpegFrameHeader(int width, int height, int payloadLength)
    {
        var header = new byte[64];
        header[0] = 0x12;
        header[1] = 0x34;
        header[2] = 0x56;
        header[3] = 0x78;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 2u); // JPEG format
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56, 4), 2u); // Frame transfer subcommand
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60, 4), (uint)payloadLength);
        return header;
    }

    /// <summary>
    /// Maps ChiZhu Panel Mode (PM) byte from handshake response[24] to panel resolution.
    /// </summary>
    public static (int PanelMode, int Width, int Height) ParseHandshakeResponse(byte[] response)
    {
        if (response.Length < 25)
        {
            return (0, 480, 480);
        }

        int pm = response[24];
        var (w, h) = pm switch
        {
            1 or 2 or 3 => (240, 240),
            5 or 6 or 7 => (320, 240),
            32 or 36 or 50 or 54 => (320, 320),
            58 or 64 or 65 or 66 or 68 or 100 or 101 or 102 => (480, 480),
            128 or 129 => (640, 480),
            160 or 161 => (1280, 480),
            192 or 193 => (1600, 720),
            _ => (480, 480)
        };

        return (pm, w, h);
    }

    /// <summary>
    /// Stops known vendor RGB/LCD bloatware processes that exclusively lock USB/SMBus hardware.
    /// </summary>
    public static List<string> StopConflictingVendorProcesses()
    {
        string[] vendorProcesses =
        [
            "TRCC",
            "GCC",
            "GigabyteControlCenter",
            "TriXX",
            "SapphireTriXX",
            "RGBFusion",
            "LEDKeeper2",
            "LightingService",
            "iCUE"
        ];

        var stopped = new List<string>();
        foreach (var procName in vendorProcesses)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(1500);
                        stopped.Add(procName);
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch { }
        }

        return stopped.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private bool DiscoverBulkPipes(out byte bulkOut, out byte bulkIn)
    {
        bulkOut = 0;
        bulkIn = 0;

        if (!WinUsb_QueryInterfaceSettings(_winUsbHandle, 0, out var ifaceDesc))
        {
            return false;
        }

        for (byte i = 0; i < ifaceDesc.bNumEndpoints; i++)
        {
            if (!WinUsb_QueryPipe(_winUsbHandle, 0, i, out var pipeInfo))
            {
                continue;
            }

            // USBD_PIPE_TYPE.UsbdPipeTypeBulk == 2
            if (pipeInfo.PipeType == 2)
            {
                if ((pipeInfo.PipeId & 0x80) != 0)
                {
                    bulkIn = pipeInfo.PipeId;
                }
                else
                {
                    bulkOut = pipeInfo.PipeId;
                }
            }
        }

        return bulkOut != 0;
    }

    private static List<string> EnumerateInterfacePaths(Guid interfaceGuid)
    {
        var paths = new List<string>();
        var guid = interfaceGuid;
        var hDevInfo = SetupDiGetClassDevs(ref guid, nint.Zero, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (hDevInfo == nint.Zero || hDevInfo == new nint(-1))
        {
            return paths;
        }

        try
        {
            uint index = 0;
            while (true)
            {
                var ifaceData = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                if (!SetupDiEnumDeviceInterfaces(hDevInfo, nint.Zero, ref guid, index, ref ifaceData))
                {
                    break;
                }

                index++;
                SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifaceData, nint.Zero, 0, out var requiredSize, nint.Zero);
                if (requiredSize == 0) continue;

                var detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8 on x64, 6 on x86
                    Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifaceData, detailBuffer, requiredSize, out _, nint.Zero))
                    {
                        var devicePath = Marshal.PtrToStringUni(detailBuffer + 4);
                        if (!string.IsNullOrWhiteSpace(devicePath))
                        {
                            paths.Add(devicePath);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }

        return paths;
    }

    public void Disconnect()
    {
        lock (_syncLock)
        {
            DisconnectInternal();
        }
    }

    private void DisconnectInternal()
    {
        if (_winUsbHandle != nint.Zero)
        {
            try { WinUsb_Free(_winUsbHandle); } catch { }
            _winUsbHandle = nint.Zero;
        }

        if (_fileHandle is not null)
        {
            try { _fileHandle.Dispose(); } catch { }
            _fileHandle = null;
        }

        _bulkOutPipe = 0;
        _bulkInPipe = 0;
        ConnectedDevice = null;
    }

    public void Dispose()
    {
        Disconnect();
    }

    // ── Win32 SetupAPI / Kernel32 / WinUSB P/Invoke ───────────────────────────────────────

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINUSB_PIPE_INFORMATION
    {
        public uint PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevs(ref Guid ClassGuid, nint Enumerator, nint hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(nint DeviceInfoSet, nint DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(nint DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, nint DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, nint DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint DeviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(SafeFileHandle DeviceHandle, out nint InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(nint InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(nint InterfaceHandle, byte AlternateInterfaceNumber, out USB_INTERFACE_DESCRIPTOR UsbAltInterfaceDescriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(nint InterfaceHandle, byte AlternateInterfaceNumber, byte PipeIndex, out WINUSB_PIPE_INFORMATION PipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(nint InterfaceHandle, byte PipeID, uint PolicyType, uint ValueLength, ref uint Value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(nint InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, nint Overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(nint InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, nint Overlapped);
}
