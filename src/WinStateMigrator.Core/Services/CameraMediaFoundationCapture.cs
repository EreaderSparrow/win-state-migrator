using System.Diagnostics;
using System.Runtime.InteropServices;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Zero-dependency .NET 9 Windows MediaFoundation live camera capture &amp; Software ISP frame engine:
/// - Uses <c>MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING</c> + two-step <c>NV12/MJPG/YUY2 -&gt; MFVideoFormat_ARGB32</c>
/// - Runs on a dedicated MTA worker thread with 32-byte aligned unmanaged buffers (zero per-frame GC allocations!)
/// - Applies <see cref="CameraIspPipeline"/> live on every frame and exposes thread-safe snapshot capture.
/// </summary>
public sealed unsafe class CameraMediaFoundationCapture : IDisposable
{
    public delegate void FrameReadyCallback(nint bgraBufferPtr, int width, int height, int strideBytes, double measuredFps);

    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE = new("C60AC5FE-252A-478F-A0EF-BC8FA5F7CAD3");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID = new("8AC3587A-4AE7-42D8-99E0-0A6013EEF90F");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME = new("60D0E559-52F8-4FA2-BBCE-ACDB34A8EC01");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK = new("58F0AAD8-22BF-4F8A-BB3D-D2C4978C6E2F");

    private static readonly Guid MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING = new("0F81DA2C-B537-4672-A8B2-A681B17307A3");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("A634A91C-822B-41B9-A494-4DE4643612B0");
    private static readonly Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_ARGB32 = new("00000015-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_MJPG = new("47504A4D-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_YUY2 = new("32595559-0000-0010-8000-00AA00389B71");

    private const uint MF_SDK_VERSION = 0x0002;
    private const uint MF_API_VERSION = 0x0070;
    private const uint MF_VERSION = (MF_SDK_VERSION << 16) | MF_API_VERSION;
    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;

    private static int _mfStartupRefCount;
    private static readonly object MfInitLock = new();

    private readonly object _lifecycleLock = new();
    private readonly object _frameBufferLock = new();
    private readonly CameraIspPipeline _isp = new();

    private volatile CameraIspSettings _liveIspSettings = CameraIspSettings.Default;
    private CancellationTokenSource? _captureCts;
    private Thread? _captureThread;
    private byte* _frontBuffer;
    private byte* _backBuffer;
    private int _activeWidth;
    private int _activeHeight;
    private bool _isStreaming;
    private bool _disposed;

    public bool IsStreaming => _isStreaming;
    public int ActiveWidth => _activeWidth;
    public int ActiveHeight => _activeHeight;
    public string AiAccelerationBadge => _isp.AiAccelerationBadge;
    public string LatestSampledCornerColorHex => _isp.LatestSampledCornerColorHex;

    public void UpdateLiveIspSettings(CameraIspSettings settings) =>
        _liveIspSettings = settings;

    public void SetCustomBackgroundBgraFrame(byte[]? bgraPixels, int width, int height) =>
        _isp.SetCustomBackgroundBgraFrame(bgraPixels, width, height);

    public static Dictionary<string, string> EnumerateMediaFoundationSymbolicLinks()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return map;

        EnsureMfInitialized();
        IMFAttributes? attr = null;
        nint ppDevices = nint.Zero;
        uint count = 0;

        try
        {
            if (MFCreateAttributes(out attr, 1) != 0 || attr is null) return map;
            var key = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            var val = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            if (attr.SetGUID(in key, in val) != 0) return map;

            if (MFEnumDeviceSources(attr, out ppDevices, out count) != 0 || ppDevices == nint.Zero)
            {
                return map;
            }

            for (uint i = 0; i < count; i++)
            {
                nint pAct = Marshal.ReadIntPtr(ppDevices, (int)(i * (uint)nint.Size));
                if (pAct == nint.Zero) continue;

                try
                {
                    if (Marshal.GetObjectForIUnknown(pAct) is IMFActivate act)
                    {
                        string? name = ReadMfAllocatedString(act, MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);
                        string? symLink = ReadMfAllocatedString(act, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(symLink))
                        {
                            map[name] = symLink;
                        }
                        CameraDirectShowInterop.ReleaseComSafe(act);
                    }
                }
                finally
                {
                    Marshal.Release(pAct);
                }
            }
        }
        catch { }
        finally
        {
            if (ppDevices != nint.Zero) Marshal.FreeCoTaskMem(ppDevices);
            CameraDirectShowInterop.ReleaseComSafe(attr);
        }

        return map;
    }

    public (bool Ok, string Message) StartPreview(
        CameraDeviceInfo device,
        int targetWidth,
        int targetHeight,
        CameraIspSettings initialIsp,
        FrameReadyCallback onFrameReady,
        Action<string>? onStreamError = null)
    {
        lock (_lifecycleLock)
        {
            StopPreviewInternal();
            if (_disposed) return (false, "Capture engine disposed.");

            EnsureMfInitialized();
            _liveIspSettings = initialIsp;

            var readyTcs = new TaskCompletionSource<(bool Ok, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cts = new CancellationTokenSource();
            _captureCts = cts;

            var worker = new Thread(() => RunCaptureWorkerLoop(device, targetWidth, targetHeight, onFrameReady, onStreamError, readyTcs, cts.Token))
            {
                IsBackground = true,
                Name = "WAOM_CameraMfCaptureThread",
                Priority = ThreadPriority.AboveNormal
            };
            worker.SetApartmentState(ApartmentState.MTA);
            _captureThread = worker;
            worker.Start();

            if (readyTcs.Task.Wait(TimeSpan.FromSeconds(6)))
            {
                return readyTcs.Task.Result;
            }

            return (true, $"Opening '{device.FriendlyName}' live video stream...");
        }
    }

    public void StopPreview()
    {
        lock (_lifecycleLock)
        {
            StopPreviewInternal();
        }
    }

    /// <summary>
    /// Zero-allocation direct copy of the latest processed BGRA32 frame straight into a WPF WriteableBitmap BackBuffer.
    /// </summary>
    public bool TryCopyLatestFrameToBuffer(nint destinationBackBuffer, int destinationByteCapacity, out int width, out int height)
    {
        lock (_frameBufferLock)
        {
            if (_frontBuffer == null || _activeWidth <= 0 || _activeHeight <= 0)
            {
                width = 0;
                height = 0;
                return false;
            }

            int byteLen = _activeWidth * _activeHeight * 4;
            if (destinationBackBuffer == nint.Zero || destinationByteCapacity < byteLen)
            {
                width = _activeWidth;
                height = _activeHeight;
                return false;
            }

            Buffer.MemoryCopy(_frontBuffer, (byte*)destinationBackBuffer, destinationByteCapacity, byteLen);
            width = _activeWidth;
            height = _activeHeight;
            return true;
        }
    }

    /// <summary>
    /// Thread-safe snapshot copy of the most recent Software-ISP-processed BGRA32 frame.
    /// </summary>
    public (byte[]? PixelsBgra, int Width, int Height) CaptureSnapshotCopy()
    {
        lock (_frameBufferLock)
        {
            if (_frontBuffer == null || _activeWidth <= 0 || _activeHeight <= 0)
            {
                return (null, 0, 0);
            }

            int byteLen = _activeWidth * _activeHeight * 4;
            var copy = new byte[byteLen];
            fixed (byte* pDst = copy)
            {
                Buffer.MemoryCopy(_frontBuffer, pDst, byteLen, byteLen);
            }
            return (copy, _activeWidth, _activeHeight);
        }
    }

    private void StopPreviewInternal()
    {
        var cts = _captureCts;
        var thread = _captureThread;
        _captureCts = null;
        _captureThread = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            try { thread.Join(2500); } catch { }
        }

        try { cts?.Dispose(); } catch { }
        _isStreaming = false;
        FreeNativeFrameBuffers();
    }

    private void RunCaptureWorkerLoop(
        CameraDeviceInfo device,
        int targetWidth,
        int targetHeight,
        FrameReadyCallback onFrameReady,
        Action<string>? onStreamError,
        TaskCompletionSource<(bool Ok, string Message)> readyTcs,
        CancellationToken ct)
    {
        IMFMediaSource? mediaSource = null;
        IMFSourceReader? reader = null;

        try
        {
            mediaSource = ActivateMatchingMediaSource(device);
            if (mediaSource is null)
            {
                readyTcs.TrySetResult((false, $"Camera '{device.FriendlyName}' is unavailable via MediaFoundation ( hardware controls remain active out-of-band! )."));
                return;
            }

            if (MFCreateAttributes(out var readerAttr, 3) != 0 || readerAttr is null)
            {
                readyTcs.TrySetResult((false, "Failed to allocate MediaFoundation reader attributes."));
                return;
            }

            try
            {
                var kAdv = MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING;
                var kHw = MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                var kLow = MF_LOW_LATENCY;
                readerAttr.SetUINT32(in kAdv, 1);
                readerAttr.SetUINT32(in kHw, 1);
                readerAttr.SetUINT32(in kLow, 1);

                int hrCreate = MFCreateSourceReaderFromMediaSource(mediaSource, readerAttr, out reader);
                if (hrCreate != 0 || reader is null)
                {
                    readyTcs.TrySetResult((false, $"Camera stream could not open (0x{hrCreate:X8} — another app may hold exclusive capture; hardware UVC controls still work live!)."));
                    return;
                }
            }
            finally
            {
                CameraDirectShowInterop.ReleaseComSafe(readerAttr);
            }

            if (!NegotiateBestArgb32Stream(reader, targetWidth, targetHeight, out int actualW, out int actualH, out int actualFps))
            {
                readyTcs.TrySetResult((false, $"Could not negotiate ARGB32 preview stream on '{device.FriendlyName}'."));
                return;
            }

            AllocateNativeFrameBuffers(actualW, actualH);
            _isStreaming = true;
            readyTcs.TrySetResult((true, $"Live Preview active: {actualW}×{actualH} @ {actualFps} FPS ({device.FriendlyName})"));

            var fpsSw = Stopwatch.StartNew();
            int framesInWindow = 0;
            double currentMeasuredFps = actualFps;

            while (!ct.IsCancellationRequested)
            {
                int hrRead = reader.ReadSample(
                    MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint streamFlags,
                    out _,
                    out nint pSample);

                if (hrRead != 0)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        onStreamError?.Invoke($"Camera preview stream ended (0x{hrRead:X8}). Hardware UVC controls remain active.");
                    }
                    break;
                }

                if ((streamFlags & 0x00000001) != 0) // MF_SOURCE_READERF_ERROR
                {
                    if (pSample != nint.Zero) Marshal.Release(pSample);
                    onStreamError?.Invoke("Camera unplugged or claimed exclusively by another app.");
                    break;
                }

                if (pSample == nint.Zero)
                {
                    continue;
                }

                try
                {
                    if (Marshal.GetObjectForIUnknown(pSample) is IMFSample sample)
                    {
                        if (sample.ConvertToContiguousBuffer(out var mediaBuffer) == 0 && mediaBuffer is not null)
                        {
                            try
                            {
                                if (mediaBuffer.Lock(out nint pRawData, out _, out uint curLen) == 0 && pRawData != nint.Zero)
                                {
                                    try
                                    {
                                        uint expectedLen = (uint)(actualW * actualH * 4);
                                        if (curLen >= expectedLen)
                                        {
                                            var ispSnap = _liveIspSettings;
                                            nint readyPtr;

                                            lock (_frameBufferLock)
                                            {
                                                if (_backBuffer == null || _frontBuffer == null) break;
                                                _isp.ProcessFrameBgra32Unsafe((byte*)pRawData, _backBuffer, actualW, actualH, ispSnap);

                                                byte* tmp = _frontBuffer;
                                                _frontBuffer = _backBuffer;
                                                _backBuffer = tmp;
                                                readyPtr = (nint)_frontBuffer;
                                            }

                                            framesInWindow++;
                                            double elapsedSec = fpsSw.Elapsed.TotalSeconds;
                                            if (elapsedSec >= 0.75)
                                            {
                                                currentMeasuredFps = Math.Round(framesInWindow / elapsedSec, 1);
                                                framesInWindow = 0;
                                                fpsSw.Restart();
                                            }

                                            onFrameReady(readyPtr, actualW, actualH, actualW * 4, currentMeasuredFps);
                                        }
                                    }
                                    finally
                                    {
                                        mediaBuffer.Unlock();
                                    }
                                }
                            }
                            finally
                            {
                                CameraDirectShowInterop.ReleaseComSafe(mediaBuffer);
                            }
                        }

                        CameraDirectShowInterop.ReleaseComSafe(sample);
                    }
                }
                finally
                {
                    Marshal.Release(pSample);
                }
            }
        }
        catch (Exception ex)
        {
            readyTcs.TrySetResult((false, $"Camera preview note: {ex.Message}"));
        }
        finally
        {
            _isStreaming = false;
            CameraDirectShowInterop.ReleaseComSafe(reader);
            if (mediaSource is not null)
            {
                try { mediaSource.Shutdown(); } catch { }
                CameraDirectShowInterop.ReleaseComSafe(mediaSource);
            }
        }
    }

    private static IMFMediaSource? ActivateMatchingMediaSource(CameraDeviceInfo target)
    {
        IMFAttributes? attr = null;
        nint ppDevices = nint.Zero;
        uint count = 0;

        try
        {
            if (MFCreateAttributes(out attr, 1) != 0 || attr is null) return null;
            var key = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            var val = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            if (attr.SetGUID(in key, in val) != 0) return null;
            if (MFEnumDeviceSources(attr, out ppDevices, out count) != 0 || ppDevices == nint.Zero) return null;

            string? vpNeedle = !string.IsNullOrWhiteSpace(target.UsbVid) && !string.IsNullOrWhiteSpace(target.UsbPid)
                ? $"vid_{target.UsbVid}&pid_{target.UsbPid}"
                : null;

            IMFActivate? bestMatch = null;
            for (uint i = 0; i < count; i++)
            {
                nint pAct = Marshal.ReadIntPtr(ppDevices, (int)(i * (uint)nint.Size));
                if (pAct == nint.Zero) continue;

                var act = Marshal.GetObjectForIUnknown(pAct) as IMFActivate;
                Marshal.Release(pAct);
                if (act is null) continue;

                string? sym = ReadMfAllocatedString(act, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
                string? name = ReadMfAllocatedString(act, MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);

                bool exactSym = !string.IsNullOrWhiteSpace(target.MediaFoundationSymbolicLink) &&
                                string.Equals(sym, target.MediaFoundationSymbolicLink, StringComparison.OrdinalIgnoreCase);
                bool vidPidMatch = !string.IsNullOrWhiteSpace(vpNeedle) &&
                                   sym?.Contains(vpNeedle, StringComparison.OrdinalIgnoreCase) == true;
                bool nameMatch = string.Equals(name, target.FriendlyName, StringComparison.OrdinalIgnoreCase);

                if (exactSym || vidPidMatch || (bestMatch is null && nameMatch))
                {
                    CameraDirectShowInterop.ReleaseComSafe(bestMatch);
                    bestMatch = act;
                    if (exactSym || vidPidMatch) break;
                }
                else
                {
                    CameraDirectShowInterop.ReleaseComSafe(act);
                }
            }

            if (bestMatch is null) return null;

            try
            {
                var iidSource = typeof(IMFMediaSource).GUID;
                if (bestMatch.ActivateObject(in iidSource, out nint pSource) == 0 && pSource != nint.Zero)
                {
                    var src = Marshal.GetObjectForIUnknown(pSource) as IMFMediaSource;
                    Marshal.Release(pSource);
                    return src;
                }
            }
            finally
            {
                CameraDirectShowInterop.ReleaseComSafe(bestMatch);
            }
        }
        catch { }
        finally
        {
            if (ppDevices != nint.Zero) Marshal.FreeCoTaskMem(ppDevices);
            CameraDirectShowInterop.ReleaseComSafe(attr);
        }

        return null;
    }

    private static bool NegotiateBestArgb32Stream(
        IMFSourceReader reader,
        int desiredWidth,
        int desiredHeight,
        out int negotiatedW,
        out int negotiatedH,
        out int negotiatedFps)
    {
        negotiatedW = desiredWidth;
        negotiatedH = desiredHeight;
        negotiatedFps = 30;

        IMFMediaType? bestNative = null;
        int bestScore = int.MinValue;
        ulong bestFrameSizePacked = 0;
        ulong bestFrameRatePacked = ((ulong)30 << 32) | 1;

        for (uint idx = 0; idx < 128; idx++)
        {
            if (reader.GetNativeMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, idx, out var mt) != 0 || mt is null)
            {
                break;
            }

            var kSub = MF_MT_SUBTYPE;
            var kSize = MF_MT_FRAME_SIZE;
            var kRate = MF_MT_FRAME_RATE;

            if (mt.GetGUID(in kSub, out Guid sub) == 0 && mt.GetUINT64(in kSize, out ulong packedSize) == 0)
            {
                int w = (int)(packedSize >> 32);
                int h = (int)(packedSize & 0xFFFFFFFF);
                ulong packedRate = mt.GetUINT64(in kRate, out ulong pr) == 0 ? pr : (((ulong)30 << 32) | 1);
                int fpsNum = (int)(packedRate >> 32);
                int fpsDen = Math.Max(1, (int)(packedRate & 0xFFFFFFFF));
                int fps = fpsNum / fpsDen;

                // Prefer NV12 (fastest FrameServer/DMFT path), then MJPG, then YUY2
                int codecBonus = sub == MFVideoFormat_NV12 ? 3000
                    : sub == MFVideoFormat_MJPG ? 2000
                    : sub == MFVideoFormat_YUY2 ? 1000
                    : 0;

                if (codecBonus > 0 && fps >= 15)
                {
                    int sizePenalty = Math.Abs(w - desiredWidth) + Math.Abs(h - desiredHeight);
                    int fpsBonus = Math.Min(fps, 60) * 10;
                    int score = 100_000 - (sizePenalty * 20) + codecBonus + fpsBonus;

                    if (score > bestScore)
                    {
                        CameraDirectShowInterop.ReleaseComSafe(bestNative);
                        bestNative = mt;
                        bestScore = score;
                        bestFrameSizePacked = packedSize;
                        bestFrameRatePacked = packedRate;
                        negotiatedW = w;
                        negotiatedH = h;
                        negotiatedFps = Math.Max(1, fps);
                        continue;
                    }
                }
            }

            CameraDirectShowInterop.ReleaseComSafe(mt);
        }

        try
        {
            if (bestNative is not null)
            {
                reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, nint.Zero, bestNative);
            }
        }
        finally
        {
            CameraDirectShowInterop.ReleaseComSafe(bestNative);
        }

        // Step 2: Request ARGB32 output via CVideoProcessorMFT (opaque Alpha=255 + smooth PTS pacing)
        if (MFCreateMediaType(out var outType) != 0 || outType is null)
        {
            return false;
        }

        try
        {
            var kMaj = MF_MT_MAJOR_TYPE;
            var kSub = MF_MT_SUBTYPE;
            var kSize = MF_MT_FRAME_SIZE;
            var kRate = MF_MT_FRAME_RATE;
            var kInter = MF_MT_INTERLACE_MODE;
            var kPar = MF_MT_PIXEL_ASPECT_RATIO;

            var vMaj = MFMediaType_Video;
            var vArgb = MFVideoFormat_ARGB32;
            outType.SetGUID(in kMaj, in vMaj);
            outType.SetGUID(in kSub, in vArgb);
            if (bestFrameSizePacked != 0)
            {
                outType.SetUINT64(in kSize, bestFrameSizePacked);
                outType.SetUINT64(in kRate, bestFrameRatePacked);
            }
            outType.SetUINT32(in kInter, 2); // Progressive
            outType.SetUINT64(in kPar, ((ulong)1 << 32) | 1);

            if (reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, nint.Zero, outType) != 0)
            {
                // Fallback without explicit frame size constraint
                CameraDirectShowInterop.ReleaseComSafe(outType);
                if (MFCreateMediaType(out outType) != 0 || outType is null) return false;
                outType.SetGUID(in kMaj, in vMaj);
                outType.SetGUID(in kSub, in vArgb);
                if (reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, nint.Zero, outType) != 0)
                {
                    return false;
                }
            }
        }
        finally
        {
            CameraDirectShowInterop.ReleaseComSafe(outType);
        }

        if (reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var curMt) == 0 && curMt is not null)
        {
            try
            {
                var kSize = MF_MT_FRAME_SIZE;
                if (curMt.GetUINT64(in kSize, out ulong actualPacked) == 0)
                {
                    negotiatedW = (int)(actualPacked >> 32);
                    negotiatedH = (int)(actualPacked & 0xFFFFFFFF);
                }
            }
            finally
            {
                CameraDirectShowInterop.ReleaseComSafe(curMt);
            }
        }

        return negotiatedW > 0 && negotiatedH > 0;
    }

    private void AllocateNativeFrameBuffers(int width, int height)
    {
        lock (_frameBufferLock)
        {
            FreeNativeFrameBuffersLocked();
            nuint byteCount = (nuint)(width * height * 4);
            _frontBuffer = (byte*)NativeMemory.AlignedAlloc(byteCount, 32);
            _backBuffer = (byte*)NativeMemory.AlignedAlloc(byteCount, 32);
            NativeMemory.Clear(_frontBuffer, byteCount);
            NativeMemory.Clear(_backBuffer, byteCount);
            _activeWidth = width;
            _activeHeight = height;
        }
    }

    private void FreeNativeFrameBuffers()
    {
        lock (_frameBufferLock)
        {
            FreeNativeFrameBuffersLocked();
        }
    }

    private void FreeNativeFrameBuffersLocked()
    {
        if (_frontBuffer != null)
        {
            NativeMemory.AlignedFree(_frontBuffer);
            _frontBuffer = null;
        }
        if (_backBuffer != null)
        {
            NativeMemory.AlignedFree(_backBuffer);
            _backBuffer = null;
        }
        _activeWidth = 0;
        _activeHeight = 0;
    }

    private static string? ReadMfAllocatedString(IMFActivate activate, Guid key)
    {
        if (activate.GetAllocatedString(in key, out nint pStr, out uint cch) == 0 && pStr != nint.Zero)
        {
            try
            {
                return Marshal.PtrToStringUni(pStr, (int)cch);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pStr);
            }
        }
        return null;
    }

    private static void EnsureMfInitialized()
    {
        lock (MfInitLock)
        {
            if (_mfStartupRefCount == 0)
            {
                MFStartup(MF_VERSION, 1);
            }
            _mfStartupRefCount++;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPreview();
        _isp.Dispose();
    }

    // =========================================================================
    // MediaFoundation Native Exports & Verified 30-Slot IMFAttributes Vtables
    // =========================================================================

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint Version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType? ppMFType);

    [DllImport("mf.dll", ExactSpelling = true)]
    private static extern int MFEnumDeviceSources(IMFAttributes pAttributes, out nint pppSourceActivate, out uint pcSourceActivate);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromMediaSource(IMFMediaSource pMediaSource, IMFAttributes? pAttributes, out IMFSourceReader? ppSourceReader);

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFActivate
    {
        // IMFAttributes (30 methods)
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        // IMFActivate (3 methods)
        [PreserveSig] int ActivateObject(in Guid riid, out nint ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        // IMFAttributes (30 methods)
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        // IMFMediaType (5 methods)
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out nint ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, nint pvRepresentation);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        // IMFAttributes (30 methods)
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        // IMFSample (14 methods)
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("279A808D-AEC7-40C8-9C6B-A6B492C78A66"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaSource
    {
        [PreserveSig] int GetEvent(uint dwFlags, out nint ppEvent);
        [PreserveSig] int BeginGetEvent(nint pCallback, nint punkState);
        [PreserveSig] int EndGetEvent(nint pResult, out nint ppEvent);
        [PreserveSig] int QueueEvent(uint met, in Guid guidExtendedType, int hrStatus, nint pvValue);
        [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
        [PreserveSig] int CreatePresentationDescriptor(out nint ppPresentationDescriptor);
        [PreserveSig] int Start(nint pPresentationDescriptor, nint pguidTimeFormat, nint pvarStartPosition);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Shutdown();
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, nint pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(in Guid guidTimeFormat, nint varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out nint ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out nint ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, in Guid guidAttribute, nint pvarAttribute);
    }
}
