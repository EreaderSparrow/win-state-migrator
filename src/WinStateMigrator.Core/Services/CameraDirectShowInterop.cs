using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Zero-dependency .NET 9 DirectShow + Windows Kernel Streaming (IKsTopologyInfo / IKsControl) UVC hardware layer:
/// - Out-of-band IAMVideoProcAmp (0..9 + ID 13 PowerlineFrequency) &amp; IAMCameraControl (Pan/Tilt/Roll/Zoom/Exposure/Focus)
///   that operates live even while Discord, OBS, Zoom, Teams, or MediaFoundation preview owns the video pin!
/// - Verified Anker UVC Extension Unit ({41769EA2-04DE-E347-8B2B-F4341AFF003B}) 100-byte KSP_NODE driver for
///   PowerConf C200 (A3369), C202 (A3368), C300 (A3361), C302 (A3362), C310 (A3367), and B600 (A3383).
/// </summary>
public static partial class CameraDirectShowInterop
{
    public static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    public static readonly Guid ClsidVideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    public static readonly Guid IidIBaseFilter = new("56A86895-0AD4-11CE-B03A-0020AF0BA770");
    public static readonly Guid IidIKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    public static readonly Guid KsNodeTypeDevSpecific = new("941C7AC0-C559-11D0-8A2B-00A0C9255AC1");
    public static readonly Guid AnkerUvcXuGuid = new("41769EA2-04DE-E347-8B2B-F4341AFF003B");
    public static readonly Guid FormatVideoInfo = new("05589F80-C356-11CE-BF01-00AA0055595A");
    public static readonly Guid FormatVideoInfo2 = new("F72A76A0-EB0A-11D0-ACE4-0000C0CC16BA");

    // IAMVideoProcAmp property IDs (note: PowerlineFrequency is KSPROPERTY ID 13 on Windows 11 ksproxy.ax!)
    public const int ProcAmpBrightness = 0;
    public const int ProcAmpContrast = 1;
    public const int ProcAmpHue = 2;
    public const int ProcAmpSaturation = 3;
    public const int ProcAmpSharpness = 4;
    public const int ProcAmpGamma = 5;
    public const int ProcAmpWhiteBalance = 7;
    public const int ProcAmpBacklightComp = 8;
    public const int ProcAmpGain = 9;
    public const int ProcAmpPowerlineFrequency = 13;

    // IAMCameraControl property IDs
    public const int CamCtrlPan = 0;
    public const int CamCtrlTilt = 1;
    public const int CamCtrlRoll = 2;
    public const int CamCtrlZoom = 3;
    public const int CamCtrlExposure = 4;
    public const int CamCtrlFocus = 6;

    // UVC / DirectShow Auto vs Manual flags
    public const int FlagAuto = 0x0001;
    public const int FlagManual = 0x0002;

    // Anker Extension Unit Control Selectors (100-byte payload)
    public const uint AnkerCsVerticalScreen = 0x0A;
    public const uint AnkerCsFirmwareVersion = 0x0C;
    public const uint AnkerCsDeviceModeOrReset = 0x0D;
    public const uint AnkerCsSerialNumber = 0x0E;
    public const uint AnkerCsFovAndPickup = 0x10;
    public const uint AnkerCsHorizontalFlip = 0x11;
    public const uint AnkerCsAntiFlicker = 0x12;
    public const uint AnkerCsOptimizeBrightnessHdr = 0x13;
    public const uint AnkerCsUsbProtocolVer = 0x1A;
    public const uint AnkerCsC310DirectionalPickup = 0x1F;

    private const uint KsPropertyTypeGetTopology = 0x10000001;
    private const uint KsPropertyTypeSetTopology = 0x10000002;
    private const int AnkerXuBufferLength = 100;

    public static List<CameraDeviceInfo> EnumerateVideoCaptureDevices(IReadOnlyDictionary<string, string>? mfSymLinksByKey = null)
    {
        var results = new List<CameraDeviceInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        object? enumObj = null;
        IEnumMoniker? enumMoniker = null;

        try
        {
            var devEnumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
            if (devEnumType is null) return results;

            enumObj = Activator.CreateInstance(devEnumType);
            if (enumObj is not ICreateDevEnum createDevEnum) return results;

            var cat = ClsidVideoInputDeviceCategory;
            if (createDevEnum.CreateClassEnumerator(in cat, out enumMoniker, 0) != 0 || enumMoniker is null)
            {
                return results;
            }

            var monikers = new IMoniker[1];
            int idx = 0;
            while (enumMoniker.Next(1, monikers, nint.Zero) == 0 && monikers[0] is not null)
            {
                var moniker = monikers[0];
                monikers[0] = null!;
                idx++;

                try
                {
                    var bagGuid = typeof(IPropertyBag).GUID;
                    moniker.BindToStorage(null!, null!, ref bagGuid, out object? bagObj);
                    if (bagObj is not IPropertyBag bag)
                    {
                        continue;
                    }

                    string friendlyName = ReadBagString(bag, "FriendlyName") ?? $"USB Camera {idx}";
                    string devicePath = ReadBagString(bag, "DevicePath") ?? string.Empty;
                    string clsidStr = ReadBagString(bag, "CLSID") ?? string.Empty;
                    ReleaseComIfDistinct(bagObj, moniker);

                    ParseVidPid(devicePath, out string? vid, out string? pid);
                    bool isAnker = string.Equals(vid, "291A", StringComparison.OrdinalIgnoreCase);
                    string? ankerCode = isAnker ? ResolveAnkerProductCode(pid) : null;

                    bool isVirtual = string.IsNullOrWhiteSpace(devicePath) ||
                                     !devicePath.Contains("usb#", StringComparison.OrdinalIgnoreCase) ||
                                     friendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                                     friendlyName.Contains("OBS", StringComparison.OrdinalIgnoreCase) ||
                                     friendlyName.Contains("Dxtory", StringComparison.OrdinalIgnoreCase) ||
                                     friendlyName.Contains("Meta Quest", StringComparison.OrdinalIgnoreCase);

                    string? serial = null;
                    string? fwVer = null;

                    // If this is a real USB camera (especially Anker), probe XU firmware & serial lightly
                    if (!isVirtual)
                    {
                        if (TryBindFilter(moniker, out var filter) && filter is not null)
                        {
                            try
                            {
                                if (TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint xuNodeId) && ksCtrl is not null)
                                {
                                    try
                                    {
                                        if (isAnker || TryReadAnkerXuAscii(ksCtrl, xuNodeId, AnkerCsFirmwareVersion, stripLeadingV: true, out fwVer))
                                        {
                                            if (fwVer is null)
                                            {
                                                TryReadAnkerXuAscii(ksCtrl, xuNodeId, AnkerCsFirmwareVersion, stripLeadingV: true, out fwVer);
                                            }
                                            TryReadAnkerXuAscii(ksCtrl, xuNodeId, AnkerCsSerialNumber, stripLeadingV: false, out serial);
                                        }
                                    }
                                    finally
                                    {
                                        ReleaseComIfDistinct(ksCtrl, filter);
                                    }
                                }
                            }
                            finally
                            {
                                ReleaseComSafe(filter);
                            }
                        }
                    }

                    string deviceId = !string.IsNullOrWhiteSpace(devicePath)
                        ? devicePath
                        : $"{friendlyName}_{clsidStr}_{idx}";

                    string? mfSymLink = ResolveMatchingMfSymLink(friendlyName, vid, pid, devicePath, mfSymLinksByKey);

                    results.Add(new CameraDeviceInfo(
                        DeviceId: deviceId,
                        FriendlyName: friendlyName,
                        DirectShowDevicePath: devicePath,
                        MediaFoundationSymbolicLink: mfSymLink,
                        UsbVid: vid,
                        UsbPid: pid,
                        SerialNumber: serial,
                        FirmwareVersion: fwVer,
                        IsAnkerWebcam: isAnker,
                        AnkerProductCode: ankerCode,
                        IsVirtualCamera: isVirtual));
                }
                catch { }
                finally
                {
                    ReleaseComSafe(moniker);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(enumMoniker);
            ReleaseComSafe(enumObj);
        }

        // Sort physical USB cameras (and Anker cameras) ahead of virtual cameras
        return results
            .OrderBy(d => d.IsVirtualCamera ? 1 : 0)
            .ThenByDescending(d => d.IsAnkerWebcam)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static CameraHardwareCapabilities QueryDeviceCapabilities(CameraDeviceInfo device)
    {
        if (!OperatingSystem.IsWindows() || device.IsCdcRecoveryBootloader)
        {
            return CameraHardwareCapabilities.Empty;
        }

        return ExecuteWithBoundFilter(device, filter =>
        {
            var procAmp = filter as IAMVideoProcAmp;
            var camCtrl = filter as IAMCameraControl;

            var brightness = QueryProcAmpRange(procAmp, ProcAmpBrightness);
            var contrast = QueryProcAmpRange(procAmp, ProcAmpContrast);
            var hue = QueryProcAmpRange(procAmp, ProcAmpHue);
            var saturation = QueryProcAmpRange(procAmp, ProcAmpSaturation);
            var sharpness = QueryProcAmpRange(procAmp, ProcAmpSharpness);
            var gamma = QueryProcAmpRange(procAmp, ProcAmpGamma);
            var whiteBalance = QueryProcAmpRange(procAmp, ProcAmpWhiteBalance);
            var backlight = QueryProcAmpRange(procAmp, ProcAmpBacklightComp);
            var gain = QueryProcAmpRange(procAmp, ProcAmpGain);
            var powerline = QueryProcAmpRange(procAmp, ProcAmpPowerlineFrequency);

            var pan = QueryCamCtrlRange(camCtrl, CamCtrlPan);
            var tilt = QueryCamCtrlRange(camCtrl, CamCtrlTilt);
            var roll = QueryCamCtrlRange(camCtrl, CamCtrlRoll);
            var zoom = QueryCamCtrlRange(camCtrl, CamCtrlZoom);
            var exposure = QueryCamCtrlRange(camCtrl, CamCtrlExposure);
            var focus = QueryCamCtrlRange(camCtrl, CamCtrlFocus);

            var resolutions = QuerySupportedResolutionTiers(filter);

            bool hasAnkerXu = false;
            uint? xuNodeId = null;
            List<int> fovList = [];
            bool supportsHdr = false;
            bool supportsMirror = false;
            bool supportsPickup = false;
            int curFov = 95;
            bool curHdr = false;
            bool curMirror = false;
            var curFlicker = powerline.IsSupported
                ? powerline.CurrentValue switch
                {
                    1 => CameraAntiFlickerMode.Hz50,
                    2 => CameraAntiFlickerMode.Hz60,
                    _ => CameraAntiFlickerMode.Off
                }
                : CameraAntiFlickerMode.Hz60;
            var curPickup = AnkerMicPickupMode.Omni360;

            if (device.IsAnkerWebcam && TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint foundNode) && ksCtrl is not null)
            {
                try
                {
                    hasAnkerXu = true;
                    xuNodeId = foundNode;
                    fovList = [65, 78, 95];
                    supportsHdr = true;
                    supportsMirror = true;
                    supportsPickup = string.Equals(device.UsbPid, "3369", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(device.UsbPid, "3368", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(device.UsbPid, "3367", StringComparison.OrdinalIgnoreCase);

                    var buf = new byte[AnkerXuBufferLength];
                    if (TryAnkerXuGet(ksCtrl, foundNode, AnkerCsFovAndPickup, buf))
                    {
                        int rawFov = BitConverter.ToInt16(buf, 2);
                        if (rawFov is 65 or 78 or 95) curFov = rawFov;

                        ushort rawPickup = BitConverter.ToUInt16(buf, 5);
                        curPickup = rawPickup == 90 ? AnkerMicPickupMode.Directional90 : AnkerMicPickupMode.Omni360;
                    }

                    if (string.Equals(device.UsbPid, "3367", StringComparison.OrdinalIgnoreCase) &&
                        TryAnkerXuGet(ksCtrl, foundNode, AnkerCsC310DirectionalPickup, buf))
                    {
                        ushort c310Pick = BitConverter.ToUInt16(buf, 0);
                        curPickup = c310Pick == 90 ? AnkerMicPickupMode.Directional90 : AnkerMicPickupMode.Omni360;
                    }

                    if (TryAnkerXuGet(ksCtrl, foundNode, AnkerCsHorizontalFlip, buf))
                    {
                        curMirror = buf[0] != 0;
                    }

                    if (TryAnkerXuGet(ksCtrl, foundNode, AnkerCsOptimizeBrightnessHdr, buf))
                    {
                        curHdr = buf[0] != 0;
                    }

                    if (TryAnkerXuGet(ksCtrl, foundNode, AnkerCsAntiFlicker, buf))
                    {
                        curFlicker = buf[0] switch
                        {
                            50 => CameraAntiFlickerMode.Hz50,
                            60 => CameraAntiFlickerMode.Hz60,
                            _ => CameraAntiFlickerMode.Off
                        };
                    }
                }
                finally
                {
                    ReleaseComIfDistinct(ksCtrl, filter);
                }
            }

            return new CameraHardwareCapabilities(
                Brightness: brightness,
                Contrast: contrast,
                Hue: hue,
                Saturation: saturation,
                Sharpness: sharpness,
                Gamma: gamma,
                WhiteBalance: whiteBalance,
                BacklightCompensation: backlight,
                Gain: gain,
                PowerlineFrequency: powerline,
                Pan: pan,
                Tilt: tilt,
                Roll: roll,
                Zoom: zoom,
                Exposure: exposure,
                Focus: focus,
                SupportedResolutions: resolutions,
                SupportsAnkerExtensionUnit: hasAnkerXu,
                AnkerXuNodeId: xuNodeId,
                SupportedFovDegrees: fovList,
                SupportsAnkerOptimizeBrightnessHdr: supportsHdr,
                SupportsAnkerHardwareMirror: supportsMirror,
                SupportsAnkerDirectionalMicPickup: supportsPickup,
                CurrentAnkerFovDegrees: curFov,
                CurrentAnkerOptimizeBrightness: curHdr,
                CurrentAnkerHorizontalFlip: curMirror,
                CurrentAntiFlicker: curFlicker,
                CurrentMicPickup: curPickup);
        }) ?? CameraHardwareCapabilities.Empty;
    }

    public static bool SetVideoProcAmpProperty(CameraDeviceInfo device, int propertyId, int value, bool autoMode = false) =>
        ExecuteWithBoundFilter(device, filter =>
        {
            if (filter is not IAMVideoProcAmp procAmp) return false;
            if (procAmp.GetRange(propertyId, out int min, out int max, out int step, out int def, out int caps) != 0)
            {
                return false;
            }

            int flags = propertyId == ProcAmpPowerlineFrequency
                ? 0
                : (autoMode && (caps & FlagAuto) != 0 ? FlagAuto : FlagManual);

            int target = autoMode ? def : ClampStep(value, min, max, step);
            return procAmp.Set(propertyId, target, flags) == 0;
        });

    public static bool SetCameraControlProperty(CameraDeviceInfo device, int propertyId, int value, bool autoMode = false) =>
        ExecuteWithBoundFilter(device, filter =>
        {
            if (filter is not IAMCameraControl camCtrl) return false;
            if (camCtrl.GetRange(propertyId, out int min, out int max, out int step, out int def, out int caps) != 0)
            {
                return false;
            }

            int flags = autoMode && (caps & FlagAuto) != 0 ? FlagAuto : FlagManual;
            int target = autoMode ? def : ClampStep(value, min, max, step);
            return camCtrl.Set(propertyId, target, flags) == 0;
        });

    public static (bool Ok, int Value, bool IsAuto) TryReadCameraControlProperty(CameraDeviceInfo device, int propertyId) =>
        ExecuteWithBoundFilter(device, filter =>
        {
            if (filter is not IAMCameraControl camCtrl) return (false, 0, false);
            int hr = camCtrl.Get(propertyId, out int val, out int flags);
            return hr == 0 ? (true, val, (flags & FlagAuto) != 0) : (false, 0, false);
        });

    public static bool SetAntiFlicker(CameraDeviceInfo device, CameraAntiFlickerMode mode)
    {
        return ExecuteWithBoundFilter(device, filter =>
        {
            bool anyOk = false;

            if (device.IsAnkerWebcam && TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) && ksCtrl is not null)
            {
                try
                {
                    var buf = new byte[AnkerXuBufferLength];
                    buf[0] = (byte)mode; // 0, 50, or 60
                    if (TryAnkerXuSet(ksCtrl, nodeId, AnkerCsAntiFlicker, buf))
                    {
                        anyOk = true;
                    }
                }
                finally
                {
                    ReleaseComIfDistinct(ksCtrl, filter);
                }
            }

            if (filter is IAMVideoProcAmp procAmp &&
                procAmp.GetRange(ProcAmpPowerlineFrequency, out int min, out int max, out _, out _, out _) == 0)
            {
                int uvcVal = mode switch
                {
                    CameraAntiFlickerMode.Hz50 => 1,
                    CameraAntiFlickerMode.Hz60 => 2,
                    _ => 0
                };
                uvcVal = Math.Clamp(uvcVal, min, max);
                if (procAmp.Set(ProcAmpPowerlineFrequency, uvcVal, 0) == 0)
                {
                    anyOk = true;
                }
            }

            return anyOk;
        });
    }

    public static bool SetAnkerFovDegrees(CameraDeviceInfo device, int fovDegrees)
    {
        if (!device.IsAnkerWebcam) return false;
        int validFov = fovDegrees switch
        {
            <= 68 => 65,
            <= 85 => 78,
            _ => 95
        };

        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                var buf = new byte[AnkerXuBufferLength];
                TryAnkerXuGet(ksCtrl, nodeId, AnkerCsFovAndPickup, buf);

                buf[0] = 0; // Fixed FOV mode
                buf[1] = 1; // Framing active
                short fovShort = (short)validFov;
                buf[2] = (byte)(fovShort & 0xFF);
                buf[3] = (byte)((fovShort >> 8) & 0xFF);
                buf[4] = 0;
                // Preserve buf[5..6] (Directional Pick-Up Mode 0 or 90)
                return TryAnkerXuSet(ksCtrl, nodeId, AnkerCsFovAndPickup, buf);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    public static bool SetAnkerDirectionalMicPickup(CameraDeviceInfo device, AnkerMicPickupMode mode)
    {
        if (!device.IsAnkerWebcam) return false;
        ushort val = mode == AnkerMicPickupMode.Directional90 ? (ushort)90 : (ushort)0;

        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                var buf = new byte[AnkerXuBufferLength];
                if (string.Equals(device.UsbPid, "3367", StringComparison.OrdinalIgnoreCase))
                {
                    buf[0] = (byte)(val & 0xFF);
                    buf[1] = (byte)((val >> 8) & 0xFF);
                    return TryAnkerXuSet(ksCtrl, nodeId, AnkerCsC310DirectionalPickup, buf);
                }

                // Exact C200 (A3369) RMW behavior from AWDeviceInterface.dll @ 0x1000F530
                var current = new byte[AnkerXuBufferLength];
                TryAnkerXuGet(ksCtrl, nodeId, AnkerCsFovAndPickup, current);

                buf[0] = current[0];
                buf[1] = current[1] == 0 ? (byte)1 : current[1];
                buf[2] = current[2] == 0 ? (byte)95 : current[2];
                buf[3] = 0;
                buf[4] = current[4];
                buf[5] = (byte)(val & 0xFF);
                buf[6] = (byte)((val >> 8) & 0xFF);
                return TryAnkerXuSet(ksCtrl, nodeId, AnkerCsFovAndPickup, buf);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    public static bool SetAnkerHorizontalFlip(CameraDeviceInfo device, bool flip) =>
        SetAnkerSingleByteXu(device, AnkerCsHorizontalFlip, flip ? (byte)1 : (byte)0);

    public static bool SetAnkerOptimizeBrightnessHdr(CameraDeviceInfo device, bool enable) =>
        SetAnkerSingleByteXu(device, AnkerCsOptimizeBrightnessHdr, enable ? (byte)1 : (byte)0);

    public static bool SendAnkerFactoryReset(CameraDeviceInfo device)
    {
        if (!device.IsAnkerWebcam) return false;
        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                var buf = new byte[AnkerXuBufferLength];
                buf[0] = 0x01;
                buf[1] = 0x01;
                return TryAnkerXuSet(ksCtrl, nodeId, AnkerCsDeviceModeOrReset, buf);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    /// <summary>
    /// Sends CS=0x0D uint16 LE 0x0106 (enterUpdateMode) to switch an Anker UVC camera into USB CDC Serial Bootloader mode.
    /// </summary>
    public static bool EnterAnkerCdcBootloaderMode(CameraDeviceInfo device)
    {
        if (!device.IsAnkerWebcam) return false;
        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                var buf = new byte[AnkerXuBufferLength];
                buf[0] = 0x06;
                buf[1] = 0x01; // 0x0106 LE
                return TryAnkerXuSet(ksCtrl, nodeId, AnkerCsDeviceModeOrReset, buf);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    public static bool WriteRawExtensionUnitPayload(CameraDeviceInfo device, uint controlSelector, ReadOnlySpan<byte> payload)
    {
        var copy = new byte[AnkerXuBufferLength];
        payload[..Math.Min(payload.Length, AnkerXuBufferLength)].CopyTo(copy);

        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                return TryAnkerXuSet(ksCtrl, nodeId, controlSelector, copy);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    private static bool SetAnkerSingleByteXu(CameraDeviceInfo device, uint cs, byte value)
    {
        if (!device.IsAnkerWebcam) return false;
        return ExecuteWithBoundFilter(device, filter =>
        {
            if (!TryFindDevSpecificXuNode(filter, out var ksCtrl, out uint nodeId) || ksCtrl is null)
            {
                return false;
            }

            try
            {
                var buf = new byte[AnkerXuBufferLength];
                buf[0] = value;
                return TryAnkerXuSet(ksCtrl, nodeId, cs, buf);
            }
            finally
            {
                ReleaseComIfDistinct(ksCtrl, filter);
            }
        });
    }

    // =========================================================================
    // Internal Filter Binding, Pin Format Inspection & XU Helpers
    // =========================================================================

    private static T? ExecuteWithBoundFilter<T>(CameraDeviceInfo target, Func<IBaseFilter, T> action)
    {
        object? enumObj = null;
        IEnumMoniker? enumMoniker = null;
        try
        {
            var devEnumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
            if (devEnumType is null) return default;

            enumObj = Activator.CreateInstance(devEnumType);
            if (enumObj is not ICreateDevEnum createDevEnum) return default;

            var cat = ClsidVideoInputDeviceCategory;
            if (createDevEnum.CreateClassEnumerator(in cat, out enumMoniker, 0) != 0 || enumMoniker is null)
            {
                return default;
            }

            var monikers = new IMoniker[1];
            while (enumMoniker.Next(1, monikers, nint.Zero) == 0 && monikers[0] is not null)
            {
                var moniker = monikers[0];
                monikers[0] = null!;
                try
                {
                    var bagGuid = typeof(IPropertyBag).GUID;
                    moniker.BindToStorage(null!, null!, ref bagGuid, out object? bagObj);
                    if (bagObj is not IPropertyBag bag) continue;

                    string name = ReadBagString(bag, "FriendlyName") ?? string.Empty;
                    string path = ReadBagString(bag, "DevicePath") ?? string.Empty;
                    ReleaseComIfDistinct(bagObj, moniker);

                    bool pathMatches = !string.IsNullOrWhiteSpace(target.DirectShowDevicePath) &&
                                       path.Equals(target.DirectShowDevicePath, StringComparison.OrdinalIgnoreCase);
                    bool nameMatches = string.IsNullOrWhiteSpace(target.DirectShowDevicePath) &&
                                       name.Equals(target.FriendlyName, StringComparison.OrdinalIgnoreCase);

                    if (!pathMatches && !nameMatches) continue;

                    if (TryBindFilter(moniker, out var filter) && filter is not null)
                    {
                        try
                        {
                            return action(filter);
                        }
                        finally
                        {
                            ReleaseComSafe(filter);
                        }
                    }
                }
                finally
                {
                    ReleaseComSafe(moniker);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(enumMoniker);
            ReleaseComSafe(enumObj);
        }

        return default;
    }

    private static bool TryBindFilter(IMoniker moniker, out IBaseFilter? filter)
    {
        filter = null;
        try
        {
            var iid = IidIBaseFilter;
            moniker.BindToObject(null!, null!, ref iid, out object? filterObj);
            filter = filterObj as IBaseFilter;
            return filter is not null;
        }
        catch
        {
            return false;
        }
    }

    private static UvcPropertyRange QueryProcAmpRange(IAMVideoProcAmp? procAmp, int propId)
    {
        if (procAmp is null) return UvcPropertyRange.Unsupported;
        if (procAmp.GetRange(propId, out int min, out int max, out int step, out int def, out int caps) != 0)
        {
            return UvcPropertyRange.Unsupported;
        }

        int cur = def;
        int curFlags = FlagManual;
        if (procAmp.Get(propId, out int gotVal, out int gotFlags) == 0)
        {
            cur = gotVal;
            curFlags = gotFlags;
        }

        return new UvcPropertyRange(
            IsSupported: true,
            Min: min,
            Max: max,
            Step: Math.Max(1, step),
            DefaultValue: def,
            SupportsAuto: (caps & FlagAuto) != 0,
            SupportsManual: propId == ProcAmpPowerlineFrequency || (caps & FlagManual) != 0 || caps == 0,
            CurrentValue: cur,
            IsAuto: (curFlags & FlagAuto) != 0);
    }

    private static UvcPropertyRange QueryCamCtrlRange(IAMCameraControl? camCtrl, int propId)
    {
        if (camCtrl is null) return UvcPropertyRange.Unsupported;
        if (camCtrl.GetRange(propId, out int min, out int max, out int step, out int def, out int caps) != 0)
        {
            return UvcPropertyRange.Unsupported;
        }

        int cur = def;
        int curFlags = FlagManual;
        if (camCtrl.Get(propId, out int gotVal, out int gotFlags) == 0)
        {
            cur = gotVal;
            curFlags = gotFlags;
        }

        return new UvcPropertyRange(
            IsSupported: true,
            Min: min,
            Max: max,
            Step: Math.Max(1, step),
            DefaultValue: def,
            SupportsAuto: (caps & FlagAuto) != 0,
            SupportsManual: (caps & FlagManual) != 0 || caps == 0,
            CurrentValue: cur,
            IsAuto: (curFlags & FlagAuto) != 0);
    }

    private static unsafe List<CameraResolutionOption> QuerySupportedResolutionTiers(IBaseFilter filter)
    {
        var discoveredSizes = new HashSet<(int W, int H)>();

        if (filter.EnumPins(out var enumPins) == 0 && enumPins is not null)
        {
            try
            {
                var pins = new IPin[1];
                while (enumPins.Next(1, pins, nint.Zero) == 0 && pins[0] is not null)
                {
                    var pin = pins[0];
                    pins[0] = null!;
                    try
                    {
                        if (pin.QueryDirection(out int dir) == 0 && dir == 1 && pin is IAMStreamConfig streamCfg)
                        {
                            if (streamCfg.GetNumberOfCapabilities(out int count, out int capSize) == 0 && count > 0 && capSize > 0 && capSize <= 512)
                            {
                                nint sccBuf = Marshal.AllocHGlobal(capSize);
                                try
                                {
                                    for (int i = 0; i < count; i++)
                                    {
                                        if (streamCfg.GetStreamCaps(i, out nint pmt, sccBuf) == 0 && pmt != nint.Zero)
                                        {
                                            try
                                            {
                                                var mt = Marshal.PtrToStructure<AM_MEDIA_TYPE>(pmt);
                                                if (mt.pbFormat != nint.Zero && mt.cbFormat >= 88)
                                                {
                                                    if (mt.formattype == FormatVideoInfo)
                                                    {
                                                        int w = Marshal.ReadInt32(mt.pbFormat, 48 + 4);
                                                        int h = Math.Abs(Marshal.ReadInt32(mt.pbFormat, 48 + 8));
                                                        if (w >= 320 && h >= 240) discoveredSizes.Add((w, h));
                                                    }
                                                    else if (mt.formattype == FormatVideoInfo2 && mt.cbFormat >= 112)
                                                    {
                                                        int w = Marshal.ReadInt32(mt.pbFormat, 72 + 4);
                                                        int h = Math.Abs(Marshal.ReadInt32(mt.pbFormat, 72 + 8));
                                                        if (w >= 320 && h >= 240) discoveredSizes.Add((w, h));
                                                    }
                                                }
                                                FreeAmMediaType(pmt);
                                            }
                                            catch
                                            {
                                                FreeAmMediaType(pmt);
                                            }
                                        }
                                    }
                                }
                                finally
                                {
                                    Marshal.FreeHGlobal(sccBuf);
                                }
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComSafe(pin);
                    }
                }
            }
            finally
            {
                ReleaseComSafe(enumPins);
            }
        }

        var options = new List<CameraResolutionOption>();
        if (discoveredSizes.Contains((640, 360)) || discoveredSizes.Contains((640, 480)) || discoveredSizes.Count == 0)
        {
            int h = discoveredSizes.Contains((640, 360)) ? 360 : (discoveredSizes.Contains((640, 480)) ? 480 : 360);
            options.Add(new(CameraResolutionTier.P360, "360P", 640, h));
        }
        if (discoveredSizes.Contains((1280, 720)) || discoveredSizes.Count == 0)
        {
            options.Add(new(CameraResolutionTier.P720, "720P", 1280, 720));
        }
        if (discoveredSizes.Contains((1920, 1080)) || discoveredSizes.Count == 0)
        {
            options.Add(new(CameraResolutionTier.P1080, "1080P", 1920, 1080));
        }
        if (discoveredSizes.Contains((2560, 1440)))
        {
            options.Add(new(CameraResolutionTier.P1440_2K, "2K", 2560, 1440));
        }
        if (discoveredSizes.Contains((3840, 2160)))
        {
            options.Add(new(CameraResolutionTier.P2160_4K, "4K", 3840, 2160));
        }

        if (options.Count == 0)
        {
            options.Add(new(CameraResolutionTier.P1080, "1080P", 1920, 1080));
        }

        return options;
    }

    private static void FreeAmMediaType(nint pmt)
    {
        if (pmt == nint.Zero) return;
        try
        {
            var mt = Marshal.PtrToStructure<AM_MEDIA_TYPE>(pmt);
            if (mt.cbFormat != 0 && mt.pbFormat != nint.Zero)
            {
                Marshal.FreeCoTaskMem(mt.pbFormat);
            }
            if (mt.pUnk != nint.Zero)
            {
                Marshal.Release(mt.pUnk);
            }
        }
        catch { }
        Marshal.FreeCoTaskMem(pmt);
    }

    private static bool TryFindDevSpecificXuNode(IBaseFilter filter, out IKsControl? ksControl, out uint xuNodeId)
    {
        ksControl = null;
        xuNodeId = 0;

        if (filter is not IKsTopologyInfo topo)
        {
            return false;
        }

        if (topo.get_NumNodes(out uint numNodes) != 0 || numNodes == 0 || numNodes > 64)
        {
            return false;
        }

        for (uint i = 0; i < numNodes; i++)
        {
            if (topo.get_NodeType(i, out Guid nodeType) == 0 && nodeType == KsNodeTypeDevSpecific)
            {
                xuNodeId = i;
                ksControl = filter as IKsControl;
                if (ksControl is not null)
                {
                    return true;
                }

                var iidKs = IidIKsControl;
                if (topo.CreateNodeInstance(i, in iidKs, out nint pUnk) == 0 && pUnk != nint.Zero)
                {
                    ksControl = Marshal.GetObjectForIUnknown(pUnk) as IKsControl;
                    Marshal.Release(pUnk);
                    return ksControl is not null;
                }
            }
        }

        return false;
    }

    private static unsafe bool TryAnkerXuGet(IKsControl ksCtrl, uint nodeId, uint cs, byte[] buffer100)
    {
        Array.Clear(buffer100, 0, buffer100.Length);
        var ksp = new KSP_NODE
        {
            Set = AnkerUvcXuGuid,
            Id = cs,
            Flags = KsPropertyTypeGetTopology,
            NodeId = nodeId,
            Reserved = 0
        };

        fixed (byte* pBuf = buffer100)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int hr = ksCtrl.KsProperty(ref ksp, (uint)sizeof(KSP_NODE), (nint)pBuf, (uint)buffer100.Length, out uint bytesReturned);
                if (hr == 0 && bytesReturned > 0)
                {
                    return true;
                }
                Thread.Sleep(15);
            }
        }

        return false;
    }

    private static unsafe bool TryAnkerXuSet(IKsControl ksCtrl, uint nodeId, uint cs, byte[] buffer100)
    {
        var ksp = new KSP_NODE
        {
            Set = AnkerUvcXuGuid,
            Id = cs,
            Flags = KsPropertyTypeSetTopology,
            NodeId = nodeId,
            Reserved = 0
        };

        fixed (byte* pBuf = buffer100)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int hr = ksCtrl.KsProperty(ref ksp, (uint)sizeof(KSP_NODE), (nint)pBuf, (uint)buffer100.Length, out _);
                if (hr == 0)
                {
                    return true;
                }
                Thread.Sleep(15);
            }
        }

        return false;
    }

    private static bool TryReadAnkerXuAscii(IKsControl ksCtrl, uint nodeId, uint cs, bool stripLeadingV, out string? result)
    {
        result = null;
        var buf = new byte[AnkerXuBufferLength];
        if (!TryAnkerXuGet(ksCtrl, nodeId, cs, buf))
        {
            return false;
        }

        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = Math.Min(96, buf.Length);
        if (len == 0) return false;

        var raw = Encoding.ASCII.GetString(buf, 0, len).Trim();
        if (stripLeadingV && raw.StartsWith('V'))
        {
            raw = raw[1..].Trim();
        }

        if (string.IsNullOrWhiteSpace(raw) || raw.Any(ch => ch < 0x20 || ch > 0x7E))
        {
            return false;
        }

        result = raw;
        return true;
    }

    public static void ParseVidPid(string? devicePath, out string? vid, out string? pid)
    {
        vid = null;
        pid = null;
        if (string.IsNullOrWhiteSpace(devicePath)) return;

        var m = VidPidRegex().Match(devicePath);
        if (m.Success)
        {
            vid = m.Groups[1].Value.ToUpperInvariant();
            pid = m.Groups[2].Value.ToUpperInvariant();
        }
    }

    public static string? ResolveAnkerProductCode(string? usbPid) => usbPid?.ToUpperInvariant() switch
    {
        "3369" => "A3369 (PowerConf C200)",
        "3368" => "A3368 (AnkerWork C202)",
        "3361" => "A3361 (AnkerWork C300)",
        "3362" => "A3362 (AnkerWork C302)",
        "3367" => "A3367 (AnkerWork C310)",
        "3383" => "A3383 (PowerConf B600)",
        "3387" => "A3387 (AnkerWork BR300)",
        _ => null
    };

    private static string? ResolveMatchingMfSymLink(
        string friendlyName,
        string? vid,
        string? pid,
        string directShowPath,
        IReadOnlyDictionary<string, string>? mfMap)
    {
        if (mfMap is null || mfMap.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(vid) && !string.IsNullOrWhiteSpace(pid))
        {
            var vpKey = $"VID_{vid}&PID_{pid}";
            var byVidPid = mfMap.FirstOrDefault(kv => kv.Value.Contains(vpKey, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(byVidPid.Value))
            {
                return byVidPid.Value;
            }
        }

        if (mfMap.TryGetValue(friendlyName, out var byName))
        {
            return byName;
        }

        return null;
    }

    private static int ClampStep(int value, int min, int max, int step)
    {
        if (max <= min) return min;
        int clamped = Math.Clamp(value, min, max);
        if (step > 1)
        {
            clamped = min + (((clamped - min) / step) * step);
        }
        return Math.Clamp(clamped, min, max);
    }

    private static string? ReadBagString(IPropertyBag bag, string propName)
    {
        object? val = null;
        return bag.Read(propName, ref val, nint.Zero) == 0 ? val?.ToString() : null;
    }

    internal static void ReleaseComIfDistinct(object? secondary, object? primaryOwner)
    {
        if (secondary is not null && !ReferenceEquals(secondary, primaryOwner))
        {
            ReleaseComSafe(secondary);
        }
    }

    internal static void ReleaseComSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }

    [GeneratedRegex(@"vid_([0-9a-fA-F]{4})&pid_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();

    // =========================================================================
    // DirectShow & Kernel Streaming COM Interfaces (Verified Win11 x64 Vtables)
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    public struct KSP_NODE
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
        public uint NodeId;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KSTOPOLOGY_CONNECTION
    {
        public uint FromNode;
        public uint FromNodePin;
        public uint ToNode;
        public uint ToNodePin;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AM_MEDIA_TYPE
    {
        public Guid majortype;
        public Guid subtype;
        [MarshalAs(UnmanagedType.Bool)] public bool bFixedSizeSamples;
        [MarshalAs(UnmanagedType.Bool)] public bool bTemporalCompression;
        public uint lSampleSize;
        public Guid formattype;
        public nint pUnk;
        public uint cbFormat;
        public nint pbFormat;
    }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(in Guid pType, out IEnumMoniker? ppEnumMoniker, int dwFlags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [MarshalAs(UnmanagedType.Struct)] ref object? pVar, nint pErrorLog);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [MarshalAs(UnmanagedType.Struct)] ref object pVar);
    }

    [ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBaseFilter
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Run(long tStart);
        [PreserveSig] int GetState(uint dwMilliSecsTimeout, out int State);
        [PreserveSig] int SetSyncSource(nint pClock);
        [PreserveSig] int GetSyncSource(out nint pClock);
        [PreserveSig] int EnumPins(out IEnumPins? ppEnum);
        [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string Id, out IPin? ppPin);
        [PreserveSig] int QueryFilterInfo(nint pInfo);
        [PreserveSig] int JoinFilterGraph(nint pGraph, [MarshalAs(UnmanagedType.LPWStr)] string? pName);
        [PreserveSig] int QueryVendorInfo([MarshalAs(UnmanagedType.LPWStr)] out string? pVendorInfo);
    }

    [ComImport, Guid("56A86892-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumPins
    {
        [PreserveSig] int Next(uint cPins, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IPin[] ppPins, nint pcFetched);
        [PreserveSig] int Skip(uint cPins);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumPins ppEnum);
    }

    [ComImport, Guid("56A86891-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPin
    {
        [PreserveSig] int Connect(nint pReceivePin, nint pmt);
        [PreserveSig] int ReceiveConnection(nint pConnector, nint pmt);
        [PreserveSig] int Disconnect();
        [PreserveSig] int ConnectedTo(out nint pPin);
        [PreserveSig] int ConnectionMediaType(nint pmt);
        [PreserveSig] int QueryPinInfo(nint pInfo);
        [PreserveSig] int QueryDirection(out int pPinDir);
        [PreserveSig] int QueryId([MarshalAs(UnmanagedType.LPWStr)] out string Id);
        [PreserveSig] int QueryAccept(nint pmt);
        [PreserveSig] int EnumMediaTypes(out nint ppEnum);
        [PreserveSig] int QueryInternalConnections(nint apPin, ref uint nPin);
        [PreserveSig] int EndOfStream();
        [PreserveSig] int BeginFlush();
        [PreserveSig] int EndFlush();
        [PreserveSig] int NewSegment(long tStart, long tStop, double dRate);
    }

    [ComImport, Guid("C6E13340-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMStreamConfig
    {
        [PreserveSig] int SetFormat(nint pmt);
        [PreserveSig] int GetFormat(out nint ppmt);
        [PreserveSig] int GetNumberOfCapabilities(out int piCount, out int piSize);
        [PreserveSig] int GetStreamCaps(int iIndex, out nint ppmt, nint pSCC);
    }

    [ComImport, Guid("C6E13360-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMVideoProcAmp
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    [ComImport, Guid("C6E13370-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    [ComImport, Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsTopologyInfo
    {
        [PreserveSig] int get_NumCategories(out uint pdwNumCategories);
        [PreserveSig] int get_Category(uint dwIndex, out Guid pCategory);
        [PreserveSig] int get_NumConnections(out uint pdwNumConnections);
        [PreserveSig] int get_ConnectionInfo(uint dwIndex, out KSTOPOLOGY_CONNECTION pConnectionInfo);
        [PreserveSig] int get_NodeName(uint dwNodeId, nint pwchNodeName, uint dwBufSize, out uint pdwNameLen);
        [PreserveSig] int get_NumNodes(out uint pdwNumNodes);
        [PreserveSig] int get_NodeType(uint dwNodeId, out Guid pNodeType);
        [PreserveSig] int CreateNodeInstance(uint dwNodeId, in Guid iid, out nint ppvObject);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSP_NODE Property, uint PropertyLength, nint PropertyData, uint DataLength, out uint BytesReturned);
        [PreserveSig] int KsMethod(nint Method, uint MethodLength, nint MethodData, uint DataLength, out uint BytesReturned);
        [PreserveSig] int KsEvent(nint Event, uint EventLength, nint EventData, uint DataLength, out uint BytesReturned);
    }
}
