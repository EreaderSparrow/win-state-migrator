using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record AioLcdDeviceInfo(
    string DevicePath,
    string FriendlyName,
    string VidPid,
    int PanelMode,
    int SubMode,
    int Width,
    int Height,
    bool UseRgb565,
    bool BigEndianRgb565,
    int BaseRotationDegrees,
    string Protocol);

/// <summary>
/// Native Windows WinUSB driver for Thermalright / ChiZhu AIO watercooler LCD screens
/// (VID_87AD&amp;PID_70DB / VID_87CD&amp;PID_70DB USBDISPLAY) — implements exact USBLCDNew bulk framing:
/// contiguous 64-byte header + payload in 16 KiB chunks, 512-byte ZLP delimiter, and full PM/SUB lookup.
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

    private const int ChunkSize = 16 * 1024; // 16 KiB (multiple of 512-byte USB 2.0 High-Speed bulk MPS)
    private static readonly byte[] EmptyZlpBuffer = [];

    private readonly object _syncLock = new();
    private readonly byte[] _usbWriteScratch = new byte[ChunkSize];
    private SafeFileHandle? _fileHandle;
    private nint _winUsbHandle;
    private byte _bulkOutPipe;
    private byte _bulkInPipe;

    public AioLcdDeviceInfo? ConnectedDevice { get; private set; }
    public bool IsConnected => _winUsbHandle != nint.Zero && ConnectedDevice is not null;

    public static List<AioLcdDeviceInfo> DiscoverDevices()
    {
        var results = new List<AioLcdDeviceInfo>();
        var seenInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var guid in new[] { ChiZhuWinUsbGuid, UsbDeviceInterfaceGuid })
        {
            foreach (var path in EnumerateInterfacePaths(guid))
            {
                var lower = path.ToLowerInvariant();
                var matchedVidPid = SupportedVidPids.FirstOrDefault(v => lower.Contains(v, StringComparison.OrdinalIgnoreCase));
                if (matchedVidPid is null && guid != ChiZhuWinUsbGuid)
                {
                    continue;
                }

                // Deduplicate same physical USB device across its multiple interface GUID symlinks
                var instanceKey = ExtractInstanceKey(lower);
                if (!seenInstances.Add(instanceKey))
                {
                    continue;
                }

                results.Add(new AioLcdDeviceInfo(
                    DevicePath: path,
                    FriendlyName: "Thermalright AIO LCD (USBDISPLAY)",
                    VidPid: (matchedVidPid ?? "vid_87ad&pid_70db").ToUpperInvariant(),
                    PanelMode: 0,
                    SubMode: 0,
                    Width: 480,
                    Height: 480,
                    UseRgb565: false,
                    BigEndianRgb565: false,
                    BaseRotationDegrees: 0,
                    Protocol: "USBLCDNew Bulk"));
            }
        }

        return results;
    }

    private static string ExtractInstanceKey(string lowerDevicePath)
    {
        var braceIdx = lowerDevicePath.LastIndexOf("#{", StringComparison.Ordinal);
        return braceIdx > 0 ? lowerDevicePath[..braceIdx] : lowerDevicePath;
    }

    public bool TryConnect(out string statusMessage, string? preferredDevicePath = null)
    {
        lock (_syncLock)
        {
            // If already connected and healthy, keep using current handle
            if (IsConnected && ConnectedDevice is not null)
            {
                var enc = ConnectedDevice.UseRgb565 ? "RGB565" : "JPEG";
                statusMessage = $"Connected to {ConnectedDevice.FriendlyName} ({ConnectedDevice.Width}×{ConnectedDevice.Height} {enc}, PM={ConnectedDevice.PanelMode}, SUB={ConnectedDevice.SubMode}).";
                return true;
            }

            DisconnectInternal();

            var devices = DiscoverDevices();
            if (devices.Count == 0)
            {
                statusMessage = "No Thermalright / ChiZhu USB LCD (VID_87AD:70DB) detected. Ensure the AIO USB 2.0 header is connected.";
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
                    ? "Access denied opening AIO LCD — click 'Stop TRCC / Vendor Apps' (TRCC or USBLCDNew is holding the USB lock) or relaunch as Admin."
                    : $"Could not open AIO LCD USB device (Win32 error {err}).";
                return false;
            }

            if (!WinUsb_Initialize(_fileHandle, out _winUsbHandle) || _winUsbHandle == nint.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                DisconnectInternal();
                statusMessage = $"WinUsb_Initialize failed (error {err}). Close TRCC / USBLCDNew if running.";
                return false;
            }

            if (!DiscoverBulkPipes(out _bulkOutPipe, out _bulkInPipe))
            {
                DisconnectInternal();
                statusMessage = "Connected to USB device, but no Bulk OUT endpoint was found.";
                return false;
            }

            // Reset pipes cleanly & configure timeouts (1000ms read handshake, 5000ms bulk frame write)
            try { WinUsb_ResetPipe(_winUsbHandle, _bulkOutPipe); } catch { }
            if (_bulkInPipe != 0)
            {
                try { WinUsb_ResetPipe(_winUsbHandle, _bulkInPipe); } catch { }
            }

            uint writeTimeoutMs = 5000;
            uint readTimeoutMs = 1500;
            WinUsb_SetPipePolicy(_winUsbHandle, _bulkOutPipe, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref writeTimeoutMs);
            if (_bulkInPipe != 0)
            {
                WinUsb_SetPipePolicy(_winUsbHandle, _bulkInPipe, PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref readTimeoutMs);
            }

            // Handshake: write 64-byte request -> read 1024-byte reply -> parse PM (resp[24]) and SUB (resp[36])
            var handshake = BuildHandshakePacket();
            if (!WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, handshake, (uint)handshake.Length, out var hsWritten, nint.Zero) || hsWritten < 64)
            {
                var err = Marshal.GetLastWin32Error();
                DisconnectInternal();
                statusMessage = $"AIO LCD handshake write failed (Win32 error {err}).";
                return false;
            }

            int pm = 0;
            int sub = 0;
            int width = 480;
            int height = 480;
            bool useRgb565 = false;
            bool bigEndian565 = false;
            int baseRot = 0;

            if (_bulkInPipe != 0)
            {
                var response = new byte[1024];
                if (WinUsb_ReadPipe(_winUsbHandle, _bulkInPipe, response, (uint)response.Length, out var bytesRead, nint.Zero) && bytesRead >= 25)
                {
                    var slice = response[..Math.Min((int)bytesRead, response.Length)];
                    (pm, sub, width, height, useRgb565, bigEndian565, baseRot) = ParseHandshakeProfile(slice);
                }
            }

            ConnectedDevice = target with
            {
                PanelMode = pm,
                SubMode = sub,
                Width = width,
                Height = height,
                UseRgb565 = useRgb565,
                BigEndianRgb565 = bigEndian565,
                BaseRotationDegrees = baseRot
            };

            var fmtLabel = useRgb565 ? (bigEndian565 ? "RGB565-BE" : "RGB565-LE") : "JPEG";
            statusMessage = $"Connected to {ConnectedDevice.FriendlyName} — {width}×{height} ({fmtLabel}, PM={pm}, SUB={sub}).";
            return true;
        }
    }

    /// <summary>
    /// Sends a single frame using exact USBLCDNew framing:
    /// ONE contiguous buffer (64-byte header + payload) chunked in 16 KiB writes,
    /// plus a Zero-Length Packet (ZLP) when total frame length is a multiple of 512 bytes.
    /// (Never send the 64-byte header alone, or USB 2.0 treats the 64-byte short packet as end-of-transfer!)
    /// </summary>
    public bool SendFrame(byte[] payloadBytes, int width, int height, bool isRgb565, out string error)
    {
        error = string.Empty;
        if (payloadBytes.Length == 0)
        {
            error = "Empty frame payload.";
            return false;
        }

        lock (_syncLock)
        {
            if (_winUsbHandle == nint.Zero || _bulkOutPipe == 0)
            {
                error = "AIO LCD is not connected.";
                return false;
            }

            uint cmd = isRgb565 ? 3u : 2u;
            int totalBytes = checked(64 + payloadBytes.Length);
            int offset = 0;

            while (offset < totalBytes)
            {
                int toWrite;
                if (offset == 0)
                {
                    WriteFrameHeader(_usbWriteScratch.AsSpan(0, 64), width, height, payloadBytes.Length, cmd);
                    int firstPayloadBytes = Math.Min(ChunkSize - 64, payloadBytes.Length);
                    Buffer.BlockCopy(payloadBytes, 0, _usbWriteScratch, 64, firstPayloadBytes);
                    toWrite = 64 + firstPayloadBytes;
                }
                else
                {
                    int payloadOffset = offset - 64;
                    toWrite = Math.Min(ChunkSize, totalBytes - offset);
                    Buffer.BlockCopy(payloadBytes, payloadOffset, _usbWriteScratch, 0, toWrite);
                }

                if (!WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, _usbWriteScratch, (uint)toWrite, out var written, nint.Zero) || written < toWrite)
                {
                    var err = Marshal.GetLastWin32Error();
                    error = $"USB bulk frame write failed at byte {offset}/{totalBytes} (Win32 error {err}).";
                    return false;
                }

                offset += (int)written;
            }

            // USB 2.0 High-Speed Bulk ZLP delimiter when frame aligns on 512-byte max packet boundary
            if (totalBytes % 512 == 0)
            {
                WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, EmptyZlpBuffer, 0, out _, nint.Zero);
            }

            return true;
        }
    }

    public bool SendJpegFrame(byte[] jpegBytes, int width, int height, out string error) =>
        SendFrame(jpegBytes, width, height, isRgb565: false, out error);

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

    public static void WriteFrameHeader(Span<byte> header, int width, int height, int payloadLength, uint cmd = 2u)
    {
        if (header.Length < 64)
        {
            throw new ArgumentException("Header span must be at least 64 bytes.", nameof(header));
        }

        header[..64].Clear();
        header[0] = 0x12;
        header[1] = 0x34;
        header[2] = 0x56;
        header[3] = 0x78;
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), cmd); // 2 = JPEG, 3 = RGB565
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(56, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(60, 4), (uint)payloadLength);
    }

    public static byte[] BuildFrameHeader(int width, int height, int payloadLength, uint cmd = 2u)
    {
        var header = new byte[64];
        WriteFrameHeader(header, width, height, payloadLength, cmd);
        return header;
    }

    public static byte[] BuildJpegFrameHeader(int width, int height, int payloadLength) =>
        BuildFrameHeader(width, height, payloadLength, cmd: 2u);

    public static byte[] BuildContiguousFrame(byte[] payload, int width, int height, uint cmd = 2u)
    {
        var frame = new byte[64 + payload.Length];
        WriteFrameHeader(frame.AsSpan(0, 64), width, height, payload.Length, cmd);
        Buffer.BlockCopy(payload, 0, frame, 64, payload.Length);
        return frame;
    }

    /// <summary>
    /// Exact port of USBLCDNew FormCZTVInit(72, 2, pm, sub) from thermalright-trcc-linux (bulk_lcd.py / protocol.py).
    /// </summary>
    public static (int Pm, int Sub, int Width, int Height, bool UseRgb565, bool BigEndian565, int BaseRotationDegrees) ParseHandshakeProfile(byte[] response)
    {
        if (response.Length < 25 || response[24] == 0)
        {
            return (0, 0, 480, 480, false, false, 0);
        }

        int pm = response[24];
        int sub = response.Length > 36 ? response[36] : 0;

        // Encoder selection: PM 32 & PM 50 use Big-Endian RGB565 (cmd=3); PM 54 at SUB 4 also uses RGB565
        bool useRgb565 = pm is 32 or 50 || (pm == 54 && sub == 4);
        bool bigEndian565 = pm is 32 or 50;

        var (w, h) = (pm, sub) switch
        {
            (1, 48) => (1600, 720),
            (1, 49) => (1920, 462),
            (5, _) => (320, 240),
            (7 or 14, _) => (640, 480),
            (9 or 11 or 20, _) => (854, 480),
            (10 or 16, _) => (960, 540),
            (12, _) => (800, 480),
            (13 or 17 or 18, _) => (960, 320),
            (15, _) => (640, 172),
            (32, _) => (320, 320),
            (50, _) => (320, 240),
            (54, _) => (360, 360),
            (63 or 64, _) => (1600, 720),
            (65 or 66, _) => (1920, 462),
            (68, _) => (1280, 480),
            (69, _) => (1920, 440),
            _ => (480, 480) // Bulk base FBL 72 = 480x480
        };

        int baseRot = (w, h, useRgb565, pm, sub) switch
        {
            (_, _, _, 6, _) => 180,                  // FW360 Ultra PM=6 baseline 180°
            (320, 240, true, _, _) => 90,            // RGB565 320x240 default arm = 90°
            (1600, 720, false, _, 3) => 0,
            (1600, 720, false, _, _) => 180,
            (1280, 480, false, _, 2) => 90,
            (960, 320, false, _, >= 5) => 180,
            (960, 540, false, _, 5 or 7) => 180,
            (1920, 462 or 440, false, _, 2 or 3 or 4) => 0,
            (1920, 462 or 440, false, _, _) => 180,
            _ => 0
        };

        return (pm, sub, w, h, useRgb565, bigEndian565, baseRot);
    }

    public static (int PanelMode, int Width, int Height) ParseHandshakeResponse(byte[] response)
    {
        var (pm, _, w, h, _, _, _) = ParseHandshakeProfile(response);
        return (pm, w, h);
    }

    public static string GetPresetsFilePath() => AioLcdPresetStore.GetPresetsFilePath();

    public static (List<AioLcdLayoutPreset> Presets, string? ActivePresetId) LoadPresets(string? customPath = null) =>
        AioLcdPresetStore.LoadPresets(customPath);

    public static void SavePresets(IReadOnlyList<AioLcdLayoutPreset> presets, string? activePresetId, string? customPath = null) =>
        AioLcdPresetStore.SavePresets(presets, activePresetId, customPath);

    public static void ExportPresetToFile(AioLcdLayoutPreset preset, string filePath) =>
        AioLcdPresetStore.ExportPresetToFile(preset, filePath);

    public static AioLcdLayoutPreset? ImportPresetFromFile(string filePath) =>
        AioLcdPresetStore.ImportPresetFromFile(filePath);

    public static List<string> StopConflictingVendorProcesses()
    {
        var vendorSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TRCC",
            "USBLCDNew",
            "USBLCD",
            "GCC",
            "GigabyteControlCenter",
            "GigabyteUpdateService",
            "TriXX",
            "SapphireTriXX",
            "RGBFusion",
            "LEDKeeper2",
            "LightingService",
            "iCUE"
        };

        var stopped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] allProcesses;
        try
        {
            allProcesses = Process.GetProcesses();
        }
        catch
        {
            return [];
        }

        foreach (var p in allProcesses)
        {
            try
            {
                if (!vendorSet.Contains(p.ProcessName))
                {
                    continue;
                }

                var name = p.ProcessName;
                p.Kill(entireProcessTree: true);
                p.WaitForExit(1500);
                stopped.Add(name);
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }

        return stopped.ToList();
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

            if (pipeInfo.PipeType == 2) // UsbdPipeTypeBulk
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
    private static extern bool WinUsb_ResetPipe(nint InterfaceHandle, byte PipeID);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(nint InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, nint Overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(nint InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, nint Overlapped);
}

public static class AioLcdPresetStore
{
    private static readonly object SyncLock = new();

    private sealed class PresetStoreDocument
    {
        public string? ActivePresetId { get; set; }
        public List<AioLcdLayoutPreset> Presets { get; set; } = [];
    }

    public static string GetPresetsFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "aio_lcd_presets.json");
    }

    public static (List<AioLcdLayoutPreset> Presets, string? ActivePresetId) LoadPresets(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetPresetsFilePath() : customPath;
        lock (SyncLock)
        {
            if (!File.Exists(path))
            {
                var defaults = AioLcdLayoutPreset.CreateBuiltInPresets();
                return (defaults, defaults.Count > 0 ? defaults[0].Id : null);
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var doc = JsonSerializer.Deserialize<PresetStoreDocument>(json, AioLcdLayoutPreset.JsonOptions);
                if (doc?.Presets is not null)
                {
                    foreach (var preset in doc.Presets)
                    {
                        NormalizePreset(preset);
                    }

                    string? activeId = null;
                    if (doc.Presets.Count > 0)
                    {
                        activeId = !string.IsNullOrWhiteSpace(doc.ActivePresetId) &&
                                   doc.Presets.Any(p => p.Id.Equals(doc.ActivePresetId, StringComparison.Ordinal))
                            ? doc.ActivePresetId
                            : doc.Presets[0].Id;
                    }

                    return (doc.Presets, activeId);
                }
            }
            catch
            {
                // Corrupt or unreadable JSON falls back cleanly to built-in defaults
            }

            var fallback = AioLcdLayoutPreset.CreateBuiltInPresets();
            return (fallback, fallback.Count > 0 ? fallback[0].Id : null);
        }
    }

    public static void SavePresets(
        IReadOnlyList<AioLcdLayoutPreset> presets,
        string? activePresetId,
        string? customPath = null)
    {
        ArgumentNullException.ThrowIfNull(presets);
        var path = string.IsNullOrWhiteSpace(customPath) ? GetPresetsFilePath() : customPath;

        var doc = new PresetStoreDocument
        {
            ActivePresetId = activePresetId,
            Presets = presets.Select(p =>
            {
                var clone = p.Clone();
                NormalizePreset(clone);
                return clone;
            }).ToList()
        };

        lock (SyncLock)
        {
            WriteJsonAtomic(path, doc);
        }
    }

    public static void ExportPresetToFile(AioLcdLayoutPreset preset, string filePath)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var clone = preset.Clone();
        NormalizePreset(clone);
        WriteJsonAtomic(filePath, clone);
    }

    public static AioLcdLayoutPreset? ImportPresetFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var preset = JsonSerializer.Deserialize<AioLcdLayoutPreset>(json, AioLcdLayoutPreset.JsonOptions);
            if (preset is null)
            {
                return null;
            }

            NormalizePreset(preset);
            return preset;
        }
        catch
        {
            return null;
        }
    }

    private static void NormalizePreset(AioLcdLayoutPreset preset)
    {
        if (string.IsNullOrWhiteSpace(preset.Id))
        {
            preset.Id = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(preset.Name))
        {
            preset.Name = "Imported Layout";
        }

        preset.CanvasWidth = Math.Clamp(preset.CanvasWidth, 128, 3840);
        preset.CanvasHeight = Math.Clamp(preset.CanvasHeight, 128, 3840);
        preset.MediaTransform ??= new AioLcdMediaTransform();
        preset.Calibration ??= new AioLcdCalibrationSettings();
        preset.Widgets ??= [];

        foreach (var widget in preset.Widgets)
        {
            if (string.IsNullOrWhiteSpace(widget.Id))
            {
                widget.Id = Guid.NewGuid().ToString("N");
            }
        }
    }

    private static void WriteJsonAtomic<T>(string path, T payload)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = $"{path}.{Guid.NewGuid().ToString("N")[..8]}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload, AioLcdLayoutPreset.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
