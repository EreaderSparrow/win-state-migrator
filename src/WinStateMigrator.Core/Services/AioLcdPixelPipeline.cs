using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record GifRawFrameInput(
    byte[] BgraPixels,
    int FrameWidth,
    int FrameHeight,
    int Left,
    int Top,
    int DelayMs,
    int DisposalMethod);

public sealed record CompositedBgraFrame(
    byte[] BgraPixels,
    int Width,
    int Height,
    int DelayMs);

/// <summary>
/// Pure-C# Span-accelerated image and pixel pipeline for AIO watercooler LCD panels:
/// GIF89a full-canvas disposal compositing, separable Lanczos-3 resampling with fit/zoom/pan,
/// 256-entry color calibration LUT + Rec.709 saturation, premultiplied overlay blending,
/// orthogonal pixel rotation, and dithered RGB565/BGR565 BE/LE encoding &amp; round-trip decoding.
/// </summary>
public static class AioLcdPixelPipeline
{
    private static readonly int[] Bayer4x4 =
    [
        0, 8, 2, 10,
        12, 4, 14, 6,
        3, 11, 1, 9,
        15, 7, 13, 5
    ];

    private static readonly sbyte[] Bayer5BitDelta = BuildBayerDeltaTable(maxOffset: 4);
    private static readonly sbyte[] Bayer6BitDelta = BuildBayerDeltaTable(maxOffset: 2);

    private static sbyte[] BuildBayerDeltaTable(int maxOffset)
    {
        var table = new sbyte[16];
        for (var i = 0; i < 16; i++)
        {
            table[i] = (sbyte)Math.Round(((Bayer4x4[i] - 7.5) / 7.5) * maxOffset);
        }
        return table;
    }

    // ── 1. GIF89a Full-Canvas Disposal Compositor ───────────────────────────────────────────

    /// <summary>
    /// Stateful streaming GIF89a full-canvas disposal compositor.
    /// Maintains a single logical canvas buffer so multi-frame GIF decoders never retain raw sub-rect frame arrays.
    /// </summary>
    public sealed class GifCanvasCompositor
    {
        private readonly int _logicalWidth;
        private readonly int _logicalHeight;
        private readonly uint _backgroundBgra;
        private readonly int _canvasBytes;
        private readonly byte[] _canvas;
        private byte[]? _previousCanvas;

        public GifCanvasCompositor(int logicalWidth, int logicalHeight, uint backgroundBgra = 0x00000000)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(logicalWidth);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(logicalHeight);

            _logicalWidth = logicalWidth;
            _logicalHeight = logicalHeight;
            _backgroundBgra = backgroundBgra;
            _canvasBytes = checked(logicalWidth * logicalHeight * 4);
            _canvas = new byte[_canvasBytes];
            FillCanvas(_canvas, backgroundBgra);
        }

        public int LogicalWidth => _logicalWidth;
        public int LogicalHeight => _logicalHeight;
        public int CanvasBytes => _canvasBytes;

        public void CompositeNextFrame(
            ReadOnlySpan<byte> frameBgra,
            int frameWidth,
            int frameHeight,
            int left,
            int top,
            int disposalMethod,
            Action<ReadOnlySpan<byte>> onFrameComposited)
        {
            ArgumentNullException.ThrowIfNull(onFrameComposited);

            if (disposalMethod == 3)
            {
                _previousCanvas ??= new byte[_canvasBytes];
                Buffer.BlockCopy(_canvas, 0, _previousCanvas, 0, _canvasBytes);
            }

            int startX = Math.Max(0, left);
            int endX = Math.Min(_logicalWidth, left + frameWidth);
            int startY = Math.Max(0, top);
            int endY = Math.Min(_logicalHeight, top + frameHeight);

            if (frameWidth > 0 &&
                frameHeight > 0 &&
                frameBgra.Length >= frameWidth * frameHeight * 4 &&
                startX < endX &&
                startY < endY)
            {
                BlendStraightSubRect(
                    _canvas,
                    _logicalWidth,
                    frameBgra,
                    frameWidth,
                    left,
                    top,
                    startX,
                    startY,
                    endX,
                    endY);
            }

            onFrameComposited(_canvas);

            if (disposalMethod == 2)
            {
                if (startX < endX && startY < endY)
                {
                    ClearCanvasSubRect(_canvas, _logicalWidth, startX, startY, endX, endY, _backgroundBgra);
                }
            }
            else if (disposalMethod == 3 && _previousCanvas is not null)
            {
                Buffer.BlockCopy(_previousCanvas, 0, _canvas, 0, _canvasBytes);
            }
        }
    }

    /// <summary>
    /// Composites raw GIF89a sub-rectangle frames into full logical canvas straight-alpha Bgra32 frames,
    /// honoring disposal methods 0/1 (keep), 2 (restore sub-rect to background), and 3 (restore previous).
    /// </summary>
    /// <param name="backgroundBgra">Packed 0xAARRGGBB color (stored as [B, G, R, A] in little-endian memory).</param>
    public static List<CompositedBgraFrame> CompositeGifFrames(
        int logicalWidth,
        int logicalHeight,
        IReadOnlyList<GifRawFrameInput> rawFrames,
        uint backgroundBgra = 0x00000000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(logicalWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(logicalHeight);

        if (rawFrames is null || rawFrames.Count == 0)
        {
            return [];
        }

        var compositor = new GifCanvasCompositor(logicalWidth, logicalHeight, backgroundBgra);
        var result = new List<CompositedBgraFrame>(rawFrames.Count);

        foreach (var frame in rawFrames)
        {
            int delayMs = frame.DelayMs <= 10 ? 100 : Math.Clamp(frame.DelayMs, 20, 5000);
            compositor.CompositeNextFrame(
                frame.BgraPixels,
                frame.FrameWidth,
                frame.FrameHeight,
                frame.Left,
                frame.Top,
                frame.DisposalMethod,
                canvasSpan =>
                {
                    var snapshot = new byte[compositor.CanvasBytes];
                    canvasSpan.CopyTo(snapshot);
                    result.Add(new CompositedBgraFrame(snapshot, logicalWidth, logicalHeight, delayMs));
                });
        }

        return result;
    }

    private static void BlendStraightSubRect(
        Span<byte> canvas,
        int canvasWidth,
        ReadOnlySpan<byte> src,
        int srcWidth,
        int frameLeft,
        int frameTop,
        int startX,
        int startY,
        int endX,
        int endY)
    {
        for (int y = startY; y < endY; y++)
        {
            int sy = y - frameTop;
            int dstRowOffset = y * canvasWidth * 4;
            int srcRowOffset = sy * srcWidth * 4;

            for (int x = startX; x < endX; x++)
            {
                int sx = x - frameLeft;
                int sIdx = srcRowOffset + sx * 4;
                byte srcA = src[sIdx + 3];
                if (srcA == 0)
                {
                    continue;
                }

                int dIdx = dstRowOffset + x * 4;
                byte srcB = src[sIdx];
                byte srcG = src[sIdx + 1];
                byte srcR = src[sIdx + 2];

                if (srcA == 255)
                {
                    canvas[dIdx] = srcB;
                    canvas[dIdx + 1] = srcG;
                    canvas[dIdx + 2] = srcR;
                    canvas[dIdx + 3] = 255;
                    continue;
                }

                byte dstA = canvas[dIdx + 3];
                if (dstA == 0)
                {
                    canvas[dIdx] = srcB;
                    canvas[dIdx + 1] = srcG;
                    canvas[dIdx + 2] = srcR;
                    canvas[dIdx + 3] = srcA;
                    continue;
                }

                if (dstA == 255)
                {
                    int invA = 255 - srcA;
                    canvas[dIdx] = (byte)((srcB * srcA + canvas[dIdx] * invA + 127) / 255);
                    canvas[dIdx + 1] = (byte)((srcG * srcA + canvas[dIdx + 1] * invA + 127) / 255);
                    canvas[dIdx + 2] = (byte)((srcR * srcA + canvas[dIdx + 2] * invA + 127) / 255);
                    canvas[dIdx + 3] = 255;
                    continue;
                }

                float sa = srcA / 255f;
                float da = dstA / 255f;
                float invSa = 1f - sa;
                float outA = sa + da * invSa;
                if (outA <= 0f)
                {
                    canvas[dIdx] = 0;
                    canvas[dIdx + 1] = 0;
                    canvas[dIdx + 2] = 0;
                    canvas[dIdx + 3] = 0;
                }
                else
                {
                    float invOutA = 1f / outA;
                    canvas[dIdx] = ClampToByte((srcB * sa + canvas[dIdx] * da * invSa) * invOutA);
                    canvas[dIdx + 1] = ClampToByte((srcG * sa + canvas[dIdx + 1] * da * invSa) * invOutA);
                    canvas[dIdx + 2] = ClampToByte((srcR * sa + canvas[dIdx + 2] * da * invSa) * invOutA);
                    canvas[dIdx + 3] = ClampToByte(outA * 255f);
                }
            }
        }
    }

    private static void FillCanvas(Span<byte> canvas, uint bgra)
    {
        if (bgra == 0)
        {
            canvas.Clear();
            return;
        }

        var pixels = MemoryMarshal.Cast<byte, uint>(canvas);
        if (BitConverter.IsLittleEndian)
        {
            pixels.Fill(bgra);
        }
        else
        {
            pixels.Fill(BinaryPrimitives.ReverseEndianness(bgra));
        }
    }

    private static void ClearCanvasSubRect(
        Span<byte> canvas,
        int canvasWidth,
        int startX,
        int startY,
        int endX,
        int endY,
        uint bgra)
    {
        uint stored = BitConverter.IsLittleEndian ? bgra : BinaryPrimitives.ReverseEndianness(bgra);
        int width = endX - startX;
        var pixels = MemoryMarshal.Cast<byte, uint>(canvas);
        for (int y = startY; y < endY; y++)
        {
            pixels.Slice(y * canvasWidth + startX, width).Fill(stored);
        }
    }

    // ── 2. High-Quality Separable Lanczos-3 Resampler with Fit / Zoom / Pan ────────────────

    private readonly struct ResampleAxisPlan
    {
        public readonly bool[] IsActive;
        public readonly int[] TapOffsets;
        public readonly int[] TapCounts;
        public readonly int[] TapIndices;
        public readonly float[] TapWeights;
        public readonly int MinSrcIndex;
        public readonly int MaxSrcIndex;

        public ResampleAxisPlan(
            bool[] isActive,
            int[] tapOffsets,
            int[] tapCounts,
            int[] tapIndices,
            float[] tapWeights,
            int minSrcIndex,
            int maxSrcIndex)
        {
            IsActive = isActive;
            TapOffsets = tapOffsets;
            TapCounts = tapCounts;
            TapIndices = tapIndices;
            TapWeights = tapWeights;
            MinSrcIndex = minSrcIndex;
            MaxSrcIndex = maxSrcIndex;
        }
    }

    private readonly struct ResampleDimensionPlan
    {
        public readonly bool IsIdentityCopy;
        public readonly ResampleAxisPlan XPlan;
        public readonly ResampleAxisPlan YPlan;
        public readonly int RequiredIntermediateFloats;

        public ResampleDimensionPlan(
            bool isIdentityCopy,
            ResampleAxisPlan xPlan,
            ResampleAxisPlan yPlan,
            int requiredIntermediateFloats)
        {
            IsIdentityCopy = isIdentityCopy;
            XPlan = xPlan;
            YPlan = yPlan;
            RequiredIntermediateFloats = requiredIntermediateFloats;
        }
    }

    /// <summary>
    /// Reusable Lanczos-3 resampling session that caches axis plans and rents a single intermediate
    /// <c>float[]</c> buffer from <see cref="ArrayPool{T}.Shared"/> across streaming frames.
    /// </summary>
    public sealed class Lanczos3ResampleSession : IDisposable
    {
        private readonly int _srcWidth;
        private readonly int _srcHeight;
        private readonly int _dstWidth;
        private readonly int _dstHeight;
        private readonly byte _fillA;
        private readonly byte _fillR;
        private readonly byte _fillG;
        private readonly byte _fillB;
        private readonly ResampleDimensionPlan _plan;
        private float[]? _intermediate;

        public Lanczos3ResampleSession(
            int srcWidth,
            int srcHeight,
            int dstWidth,
            int dstHeight,
            AioLcdMediaTransform? transform = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcWidth);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcHeight);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstWidth);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstHeight);

            _srcWidth = srcWidth;
            _srcHeight = srcHeight;
            _dstWidth = dstWidth;
            _dstHeight = dstHeight;

            transform ??= new AioLcdMediaTransform();
            TryParseHexColor(transform.BackgroundFillHex, out _fillA, out _fillR, out _fillG, out _fillB, defaultAlpha: 255, fallbackR: 11, fallbackG: 15, fallbackB: 25);
            _plan = BuildDimensionPlan(srcWidth, srcHeight, dstWidth, dstHeight, transform);
            if (_plan.RequiredIntermediateFloats > 0)
            {
                _intermediate = ArrayPool<float>.Shared.Rent(_plan.RequiredIntermediateFloats);
            }
        }

        public byte[] ResampleFrame(ReadOnlySpan<byte> srcBgra)
        {
            int requiredSrcBytes = checked(_srcWidth * _srcHeight * 4);
            if (srcBgra.Length < requiredSrcBytes)
            {
                throw new ArgumentException($"Source buffer length ({srcBgra.Length}) is smaller than {requiredSrcBytes} bytes.", nameof(srcBgra));
            }

            return ResampleSingleFrameWithPlan(
                srcBgra,
                _srcWidth,
                _dstWidth,
                _dstHeight,
                _plan,
                _fillA,
                _fillR,
                _fillG,
                _fillB,
                _intermediate);
        }

        public void Dispose()
        {
            var buf = Interlocked.Exchange(ref _intermediate, null);
            if (buf is not null)
            {
                ArrayPool<float>.Shared.Return(buf);
            }
        }
    }

    public static byte[] ResampleLanczos3(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight,
        AioLcdMediaTransform? transform = null)
    {
        ArgumentNullException.ThrowIfNull(srcBgra);
        return ResampleLanczos3(srcBgra.AsSpan(), srcWidth, srcHeight, dstWidth, dstHeight, transform);
    }

    public static byte[] ResampleLanczos3(
        ReadOnlySpan<byte> srcBgra,
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight,
        AioLcdMediaTransform? transform = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstHeight);

        int requiredSrcBytes = checked(srcWidth * srcHeight * 4);
        if (srcBgra.Length < requiredSrcBytes)
        {
            throw new ArgumentException($"Source buffer length ({srcBgra.Length}) is smaller than {requiredSrcBytes} bytes.", nameof(srcBgra));
        }

        transform ??= new AioLcdMediaTransform();
        var plan = BuildDimensionPlan(srcWidth, srcHeight, dstWidth, dstHeight, transform);
        TryParseHexColor(transform.BackgroundFillHex, out byte fillA, out byte fillR, out byte fillG, out byte fillB, defaultAlpha: 255, fallbackR: 11, fallbackG: 15, fallbackB: 25);

        float[]? rentedIntermediate = null;
        try
        {
            if (plan.RequiredIntermediateFloats > 0)
            {
                rentedIntermediate = ArrayPool<float>.Shared.Rent(plan.RequiredIntermediateFloats);
            }

            return ResampleSingleFrameWithPlan(
                srcBgra,
                srcWidth,
                dstWidth,
                dstHeight,
                plan,
                fillA,
                fillR,
                fillG,
                fillB,
                rentedIntermediate);
        }
        finally
        {
            if (rentedIntermediate is not null)
            {
                ArrayPool<float>.Shared.Return(rentedIntermediate);
            }
        }
    }

    /// <summary>
    /// Resamples a batch of frames using cached Lanczos-3 axis plans per source resolution
    /// and a single pooled intermediate <c>float[]</c> workspace to eliminate LOH churn across multi-frame GIFs.
    /// </summary>
    public static List<CompositedBgraFrame> ResampleBatchLanczos3(
        IReadOnlyList<CompositedBgraFrame> frames,
        int dstWidth,
        int dstHeight,
        AioLcdMediaTransform? transform = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dstHeight);

        if (frames is null || frames.Count == 0)
        {
            return [];
        }

        transform ??= new AioLcdMediaTransform();
        TryParseHexColor(transform.BackgroundFillHex, out byte fillA, out byte fillR, out byte fillG, out byte fillB, defaultAlpha: 255, fallbackR: 11, fallbackG: 15, fallbackB: 25);

        var planCache = new Dictionary<(int Width, int Height), ResampleDimensionPlan>();
        int maxFloats = 0;

        foreach (var frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.Width <= 0 || frame.Height <= 0) continue;

            var key = (frame.Width, frame.Height);
            if (!planCache.TryGetValue(key, out var plan))
            {
                plan = BuildDimensionPlan(frame.Width, frame.Height, dstWidth, dstHeight, transform);
                planCache[key] = plan;
                if (plan.RequiredIntermediateFloats > maxFloats)
                {
                    maxFloats = plan.RequiredIntermediateFloats;
                }
            }
        }

        float[]? rentedIntermediate = maxFloats > 0 ? ArrayPool<float>.Shared.Rent(maxFloats) : null;
        var results = new List<CompositedBgraFrame>(frames.Count);

        try
        {
            foreach (var frame in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frame.Width);
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frame.Height);

                int requiredSrcBytes = checked(frame.Width * frame.Height * 4);
                if (frame.BgraPixels is null || frame.BgraPixels.Length < requiredSrcBytes)
                {
                    throw new ArgumentException($"Source buffer length ({frame.BgraPixels?.Length ?? 0}) is smaller than {requiredSrcBytes} bytes.", nameof(frames));
                }

                var plan = planCache[(frame.Width, frame.Height)];
                var pixels = ResampleSingleFrameWithPlan(
                    frame.BgraPixels,
                    frame.Width,
                    dstWidth,
                    dstHeight,
                    plan,
                    fillA,
                    fillR,
                    fillG,
                    fillB,
                    rentedIntermediate);

                results.Add(new CompositedBgraFrame(pixels, dstWidth, dstHeight, frame.DelayMs));
            }

            return results;
        }
        finally
        {
            if (rentedIntermediate is not null)
            {
                ArrayPool<float>.Shared.Return(rentedIntermediate);
            }
        }
    }

    private static ResampleDimensionPlan BuildDimensionPlan(
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight,
        AioLcdMediaTransform transform)
    {
        double zoom = Math.Clamp(transform.Zoom, 0.25, 4.0);
        double panX = Math.Clamp(transform.PanX, -1.0, 1.0);
        double panY = Math.Clamp(transform.PanY, -1.0, 1.0);

        double baseScaleX;
        double baseScaleY;
        switch (transform.FitMode)
        {
            case AioLcdImageFitMode.Contain:
                double containScale = Math.Min((double)dstWidth / srcWidth, (double)dstHeight / srcHeight);
                baseScaleX = containScale;
                baseScaleY = containScale;
                break;

            case AioLcdImageFitMode.Stretch:
                baseScaleX = (double)dstWidth / srcWidth;
                baseScaleY = (double)dstHeight / srcHeight;
                break;

            case AioLcdImageFitMode.Cover:
            default:
                double coverScale = Math.Max((double)dstWidth / srcWidth, (double)dstHeight / srcHeight);
                baseScaleX = coverScale;
                baseScaleY = coverScale;
                break;
        }

        double scaleX = baseScaleX * zoom;
        double scaleY = baseScaleY * zoom;

        if (srcWidth == dstWidth &&
            srcHeight == dstHeight &&
            Math.Abs(scaleX - 1.0) < 1e-6 &&
            Math.Abs(scaleY - 1.0) < 1e-6 &&
            Math.Abs(panX) < 1e-6 &&
            Math.Abs(panY) < 1e-6)
        {
            return new ResampleDimensionPlan(true, default, default, 0);
        }

        double renderedW = srcWidth * scaleX;
        double renderedH = srcHeight * scaleY;
        double dstRectX = (dstWidth - renderedW) * 0.5 + panX * Math.Abs(dstWidth - renderedW) * 0.5;
        double dstRectY = (dstHeight - renderedH) * 0.5 + panY * Math.Abs(dstHeight - renderedH) * 0.5;

        var xPlan = BuildLanczos3AxisPlan(srcWidth, dstWidth, dstRectX, scaleX);
        var yPlan = BuildLanczos3AxisPlan(srcHeight, dstHeight, dstRectY, scaleY);

        int intermediateFloats = 0;
        if (xPlan.MaxSrcIndex >= xPlan.MinSrcIndex && yPlan.MaxSrcIndex >= yPlan.MinSrcIndex)
        {
            int activeSrcRows = yPlan.MaxSrcIndex - yPlan.MinSrcIndex + 1;
            intermediateFloats = checked(activeSrcRows * dstWidth * 4);
        }

        return new ResampleDimensionPlan(false, xPlan, yPlan, intermediateFloats);
    }

    private static byte[] ResampleSingleFrameWithPlan(
        ReadOnlySpan<byte> srcBgra,
        int srcWidth,
        int dstWidth,
        int dstHeight,
        in ResampleDimensionPlan plan,
        byte fillA,
        byte fillR,
        byte fillG,
        byte fillB,
        float[]? intermediateScratch)
    {
        int dstBytes = checked(dstWidth * dstHeight * 4);
        var output = new byte[dstBytes];

        if (plan.IsIdentityCopy)
        {
            srcBgra[..dstBytes].CopyTo(output);
            return output;
        }

        var xPlan = plan.XPlan;
        var yPlan = plan.YPlan;

        if (xPlan.MaxSrcIndex < xPlan.MinSrcIndex || yPlan.MaxSrcIndex < yPlan.MinSrcIndex)
        {
            uint fillPacked = (uint)((fillA << 24) | (fillR << 16) | (fillG << 8) | fillB);
            FillCanvas(output, fillPacked);
            return output;
        }

        var intermediate = intermediateScratch!;

        // Horizontal pass: src (srcWidth x srcHeight) -> intermediate (dstWidth x activeSrcRows)
        for (int sy = yPlan.MinSrcIndex; sy <= yPlan.MaxSrcIndex; sy++)
        {
            int srcRowBase = sy * srcWidth * 4;
            int tmpRowBase = (sy - yPlan.MinSrcIndex) * dstWidth * 4;

            for (int dx = 0; dx < dstWidth; dx++)
            {
                if (!xPlan.IsActive[dx])
                {
                    continue;
                }

                int tapStart = xPlan.TapOffsets[dx];
                int tapCount = xPlan.TapCounts[dx];

                float sumB = 0f;
                float sumG = 0f;
                float sumR = 0f;
                float sumA = 0f;

                for (int t = 0; t < tapCount; t++)
                {
                    int sx = xPlan.TapIndices[tapStart + t];
                    float w = xPlan.TapWeights[tapStart + t];
                    int sIdx = srcRowBase + sx * 4;

                    sumB += srcBgra[sIdx] * w;
                    sumG += srcBgra[sIdx + 1] * w;
                    sumR += srcBgra[sIdx + 2] * w;
                    sumA += srcBgra[sIdx + 3] * w;
                }

                int tIdx = tmpRowBase + dx * 4;
                intermediate[tIdx] = sumB;
                intermediate[tIdx + 1] = sumG;
                intermediate[tIdx + 2] = sumR;
                intermediate[tIdx + 3] = sumA;
            }
        }

        // Vertical pass: intermediate (dstWidth x activeSrcRows) -> output (dstWidth x dstHeight)
        for (int dy = 0; dy < dstHeight; dy++)
        {
            int dstRowBase = dy * dstWidth * 4;
            if (!yPlan.IsActive[dy])
            {
                for (int dx = 0; dx < dstWidth; dx++)
                {
                    int dIdx = dstRowBase + dx * 4;
                    output[dIdx] = fillB;
                    output[dIdx + 1] = fillG;
                    output[dIdx + 2] = fillR;
                    output[dIdx + 3] = fillA;
                }
                continue;
            }

            int tapStart = yPlan.TapOffsets[dy];
            int tapCount = yPlan.TapCounts[dy];

            for (int dx = 0; dx < dstWidth; dx++)
            {
                int dIdx = dstRowBase + dx * 4;
                if (!xPlan.IsActive[dx])
                {
                    output[dIdx] = fillB;
                    output[dIdx + 1] = fillG;
                    output[dIdx + 2] = fillR;
                    output[dIdx + 3] = fillA;
                    continue;
                }

                float sumB = 0f;
                float sumG = 0f;
                float sumR = 0f;
                float sumA = 0f;

                for (int t = 0; t < tapCount; t++)
                {
                    int sy = yPlan.TapIndices[tapStart + t];
                    float w = yPlan.TapWeights[tapStart + t];
                    int tIdx = ((sy - yPlan.MinSrcIndex) * dstWidth + dx) * 4;

                    sumB += intermediate[tIdx] * w;
                    sumG += intermediate[tIdx + 1] * w;
                    sumR += intermediate[tIdx + 2] * w;
                    sumA += intermediate[tIdx + 3] * w;
                }

                output[dIdx] = ClampToByte(sumB);
                output[dIdx + 1] = ClampToByte(sumG);
                output[dIdx + 2] = ClampToByte(sumR);
                output[dIdx + 3] = ClampToByte(sumA);
            }
        }

        return output;
    }

    private static ResampleAxisPlan BuildLanczos3AxisPlan(int srcLen, int dstLen, double dstRectStart, double scale)
    {
        var isActive = new bool[dstLen];
        var tapOffsets = new int[dstLen];
        var tapCounts = new int[dstLen];

        double filterScale = Math.Min(1.0, scale);
        double support = 3.0 / filterScale;
        double dstRectEnd = dstRectStart + srcLen * scale;

        int estimatedTapsPerPixel = Math.Max(8, (int)Math.Ceiling(support * 2.0) + 3);
        var tapIndices = new List<int>(dstLen * estimatedTapsPerPixel);
        var tapWeights = new List<float>(dstLen * estimatedTapsPerPixel);

        int minSrc = int.MaxValue;
        int maxSrc = int.MinValue;

        for (int d = 0; d < dstLen; d++)
        {
            double dstCenter = d + 0.5;
            if (dstCenter < dstRectStart - 1e-9 || dstCenter > dstRectEnd + 1e-9)
            {
                continue;
            }

            isActive[d] = true;
            tapOffsets[d] = tapIndices.Count;

            double srcCenter = (dstCenter - dstRectStart) / scale - 0.5;
            int start = (int)Math.Ceiling(srcCenter - support);
            int end = (int)Math.Floor(srcCenter + support);

            double weightSum = 0.0;
            int startOffset = tapIndices.Count;

            for (int s = start; s <= end; s++)
            {
                double w = Lanczos3((s - srcCenter) * filterScale);
                if (w == 0.0)
                {
                    continue;
                }

                int clampedS = Math.Clamp(s, 0, srcLen - 1);
                tapIndices.Add(clampedS);
                tapWeights.Add((float)w);
                weightSum += w;

                if (clampedS < minSrc) minSrc = clampedS;
                if (clampedS > maxSrc) maxSrc = clampedS;
            }

            int count = tapIndices.Count - startOffset;
            if (count == 0 || Math.Abs(weightSum) < 1e-8)
            {
                tapIndices.RemoveRange(startOffset, count);
                tapWeights.RemoveRange(startOffset, count);
                int nearest = Math.Clamp((int)Math.Round(srcCenter), 0, srcLen - 1);
                tapIndices.Add(nearest);
                tapWeights.Add(1f);
                tapCounts[d] = 1;
                if (nearest < minSrc) minSrc = nearest;
                if (nearest > maxSrc) maxSrc = nearest;
            }
            else
            {
                float invSum = (float)(1.0 / weightSum);
                for (int i = startOffset; i < tapIndices.Count; i++)
                {
                    tapWeights[i] *= invSum;
                }
                tapCounts[d] = count;
            }
        }

        return new ResampleAxisPlan(
            isActive,
            tapOffsets,
            tapCounts,
            tapIndices.ToArray(),
            tapWeights.ToArray(),
            minSrc,
            maxSrc);
    }

    private static double Lanczos3(double x)
    {
        double ax = Math.Abs(x);
        if (ax < 1e-8)
        {
            return 1.0;
        }
        if (ax >= 3.0)
        {
            return 0.0;
        }

        double pix = Math.PI * x;
        double pixOver3 = pix / 3.0;
        return (Math.Sin(pix) / pix) * (Math.Sin(pixOver3) / pixOver3);
    }

    // ── 3. Color Calibration LUT + Rec.709 Saturation + Background Dimming ───────────────

    public static void ApplyCalibrationInPlace(Span<byte> bgra, AioLcdCalibrationSettings? calibration)
    {
        if (calibration is null || bgra.Length < 4)
        {
            return;
        }

        double brightness = Math.Clamp(calibration.Brightness, -100.0, 100.0);
        double contrast = Math.Clamp(calibration.Contrast, -100.0, 100.0);
        double gamma = Math.Clamp(calibration.Gamma, 0.40, 2.60);
        double saturation = Math.Clamp(calibration.Saturation, 0.0, 2.0);
        double dimOpacity = Math.Clamp(calibration.BackgroundDimOpacity, 0.0, 0.90);

        bool identityTone =
            Math.Abs(brightness) < 1e-6 &&
            Math.Abs(contrast) < 1e-6 &&
            Math.Abs(gamma - 1.0) < 1e-6;
        bool identitySat = Math.Abs(saturation - 1.0) < 1e-6;
        bool identityDim = dimOpacity < 1e-6;

        if (identityTone && identitySat && identityDim)
        {
            return;
        }

        double contrastScaled = contrast * 2.55;
        double contrastFactor = (259.0 * (contrastScaled + 255.0)) / (255.0 * (259.0 - contrastScaled));
        double brightnessOffset = brightness / 100.0;
        double invGamma = 1.0 / gamma;
        double dimFactor = 1.0 - dimOpacity;

        Span<byte> lut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            double v = i / 255.0;
            v = contrastFactor * (v - 0.5) + 0.5 + brightnessOffset;
            v = Math.Clamp(v, 0.0, 1.0);
            if (Math.Abs(gamma - 1.0) >= 1e-6)
            {
                v = Math.Pow(v, invGamma);
            }

            if (identitySat && !identityDim)
            {
                v *= dimFactor;
            }

            lut[i] = ClampToByte(v * 255.0);
        }

        int len = bgra.Length & ~3;
        if (identitySat)
        {
            for (int i = 0; i < len; i += 4)
            {
                bgra[i] = lut[bgra[i]];
                bgra[i + 1] = lut[bgra[i + 1]];
                bgra[i + 2] = lut[bgra[i + 2]];
            }
            return;
        }

        for (int i = 0; i < len; i += 4)
        {
            double b = lut[bgra[i]];
            double g = lut[bgra[i + 1]];
            double r = lut[bgra[i + 2]];

            double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            double outB = (luma + (b - luma) * saturation) * dimFactor;
            double outG = (luma + (g - luma) * saturation) * dimFactor;
            double outR = (luma + (r - luma) * saturation) * dimFactor;

            bgra[i] = ClampToByte(outB);
            bgra[i + 1] = ClampToByte(outG);
            bgra[i + 2] = ClampToByte(outR);
        }
    }

    // ── 4. Premultiplied Overlay Blending & Orthogonal Pixel Rotation ──────────────────────

    /// <summary>
    /// Blends a premultiplied <c>Pbgra32</c> overlay layer onto a <c>Bgra32</c> destination buffer in-place.
    /// </summary>
    public static void AlphaBlendPbgraOverlayInPlace(Span<byte> dstBgra, ReadOnlySpan<byte> overlayPbgra)
    {
        int len = Math.Min(dstBgra.Length, overlayPbgra.Length) & ~3;
        for (int i = 0; i < len; i += 4)
        {
            byte ovA = overlayPbgra[i + 3];
            if (ovA == 0)
            {
                continue;
            }

            byte ovB = overlayPbgra[i];
            byte ovG = overlayPbgra[i + 1];
            byte ovR = overlayPbgra[i + 2];

            if (ovA == 255)
            {
                dstBgra[i] = ovB;
                dstBgra[i + 1] = ovG;
                dstBgra[i + 2] = ovR;
                dstBgra[i + 3] = 255;
                continue;
            }

            int invA = 255 - ovA;
            byte dstA = dstBgra[i + 3];

            if (dstA == 255)
            {
                dstBgra[i] = (byte)Math.Min(255, ovB + ((dstBgra[i] * invA + 127) / 255));
                dstBgra[i + 1] = (byte)Math.Min(255, ovG + ((dstBgra[i + 1] * invA + 127) / 255));
                dstBgra[i + 2] = (byte)Math.Min(255, ovR + ((dstBgra[i + 2] * invA + 127) / 255));
                dstBgra[i + 3] = 255;
                continue;
            }

            if (dstA == 0)
            {
                float invSa = 255f / ovA;
                dstBgra[i] = ClampToByte(ovB * invSa);
                dstBgra[i + 1] = ClampToByte(ovG * invSa);
                dstBgra[i + 2] = ClampToByte(ovR * invSa);
                dstBgra[i + 3] = ovA;
                continue;
            }

            float sa = ovA / 255f;
            float da = dstA / 255f;
            float outA = sa + da * (1f - sa);
            float factor = da * (1f - sa);
            float invOutA = 1f / outA;

            dstBgra[i] = ClampToByte((ovB + dstBgra[i] * factor) * invOutA);
            dstBgra[i + 1] = ClampToByte((ovG + dstBgra[i + 1] * factor) * invOutA);
            dstBgra[i + 2] = ClampToByte((ovR + dstBgra[i + 2] * factor) * invOutA);
            dstBgra[i + 3] = ClampToByte(outA * 255f);
        }
    }

    public static byte[] RotateOrthogonalBgra(
        byte[] srcBgra,
        int width,
        int height,
        int rotationDegrees,
        out int rotatedWidth,
        out int rotatedHeight)
    {
        ArgumentNullException.ThrowIfNull(srcBgra);
        int requiredBytes = checked(width * height * 4);
        var output = new byte[requiredBytes];
        RotateOrthogonalBgra(srcBgra.AsSpan(), output.AsSpan(), width, height, rotationDegrees, out rotatedWidth, out rotatedHeight);
        return output;
    }

    public static void RotateOrthogonalBgra(
        ReadOnlySpan<byte> srcBgra,
        Span<byte> dstBgra,
        int width,
        int height,
        int rotationDegrees,
        out int rotatedWidth,
        out int rotatedHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int requiredBytes = checked(width * height * 4);
        if (srcBgra.Length < requiredBytes)
        {
            throw new ArgumentException($"Source buffer length ({srcBgra.Length}) is smaller than {requiredBytes} bytes.", nameof(srcBgra));
        }
        if (dstBgra.Length < requiredBytes)
        {
            throw new ArgumentException($"Destination buffer length ({dstBgra.Length}) is smaller than {requiredBytes} bytes.", nameof(dstBgra));
        }

        int rot = ((rotationDegrees % 360) + 360) % 360;
        if (rot == 0)
        {
            rotatedWidth = width;
            rotatedHeight = height;
            srcBgra[..requiredBytes].CopyTo(dstBgra);
            return;
        }

        var srcPixels = MemoryMarshal.Cast<byte, uint>(srcBgra[..requiredBytes]);
        var dstPixels = MemoryMarshal.Cast<byte, uint>(dstBgra[..requiredBytes]);

        switch (rot)
        {
            case 90:
                rotatedWidth = height;
                rotatedHeight = width;
                for (int sy = 0; sy < height; sy++)
                {
                    int srcRow = sy * width;
                    int dx = height - 1 - sy;
                    for (int sx = 0; sx < width; sx++)
                    {
                        dstPixels[sx * rotatedWidth + dx] = srcPixels[srcRow + sx];
                    }
                }
                break;

            case 180:
                rotatedWidth = width;
                rotatedHeight = height;
                for (int sy = 0; sy < height; sy++)
                {
                    int srcRow = sy * width;
                    int dstRow = (height - 1 - sy) * width;
                    for (int sx = 0; sx < width; sx++)
                    {
                        dstPixels[dstRow + (width - 1 - sx)] = srcPixels[srcRow + sx];
                    }
                }
                break;

            case 270:
                rotatedWidth = height;
                rotatedHeight = width;
                for (int sy = 0; sy < height; sy++)
                {
                    int srcRow = sy * width;
                    int dx = sy;
                    for (int sx = 0; sx < width; sx++)
                    {
                        int dy = width - 1 - sx;
                        dstPixels[dy * rotatedWidth + dx] = srcPixels[srcRow + sx];
                    }
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(rotationDegrees), rotationDegrees, "Rotation must be a multiple of 90 degrees (0, 90, 180, 270).");
        }
    }

    // ── 5. RGB565 / BGR565 Wire Format Resolution, Dithered Encoding & Round-Trip Decode ──

    public static AioLcdWirePixelFormat ResolveEffectiveWireFormat(
        AioLcdDeviceInfo? profile,
        AioLcdWirePixelFormat overrideFormat)
    {
        return ResolveEffectiveWireFormat(profile?.BigEndianRgb565 ?? false, overrideFormat);
    }

    public static AioLcdWirePixelFormat ResolveEffectiveWireFormat(
        bool bigEndianRgb565,
        AioLcdWirePixelFormat overrideFormat)
    {
        if (overrideFormat != AioLcdWirePixelFormat.Auto)
        {
            return overrideFormat;
        }

        return bigEndianRgb565
            ? AioLcdWirePixelFormat.Rgb565BigEndian
            : AioLcdWirePixelFormat.Rgb565LittleEndian;
    }

    public static byte[] EncodeRgb565(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        AioLcdWirePixelFormat format,
        AioLcdDitherMode dither = AioLcdDitherMode.OrderedBayer4x4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int pixelCount = checked(width * height);
        int requiredBgra = checked(pixelCount * 4);
        if (bgra.Length < requiredBgra)
        {
            throw new ArgumentException($"Source BGRA span ({bgra.Length}) is smaller than {requiredBgra} bytes.", nameof(bgra));
        }

        var effective = format == AioLcdWirePixelFormat.Auto
            ? AioLcdWirePixelFormat.Rgb565LittleEndian
            : format;

        bool isBgr = effective is AioLcdWirePixelFormat.Bgr565BigEndian or AioLcdWirePixelFormat.Bgr565LittleEndian;
        bool isBigEndian = effective is AioLcdWirePixelFormat.Rgb565BigEndian or AioLcdWirePixelFormat.Bgr565BigEndian;

        var output = new byte[checked(pixelCount * 2)];

        if (dither == AioLcdDitherMode.FloydSteinberg)
        {
            EncodeRgb565FloydSteinberg(bgra, output, width, height, isBgr, isBigEndian);
            return output;
        }

        bool useBayer = dither == AioLcdDitherMode.OrderedBayer4x4;
        int dstIdx = 0;

        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width * 4;
            int bayerRow = (y & 3) << 2;

            for (int x = 0; x < width; x++)
            {
                int sIdx = rowBase + x * 4;
                int b = bgra[sIdx];
                int g = bgra[sIdx + 1];
                int r = bgra[sIdx + 2];

                if (useBayer)
                {
                    int bayerIdx = bayerRow | (x & 3);
                    int d5 = Bayer5BitDelta[bayerIdx];
                    int d6 = Bayer6BitDelta[bayerIdx];

                    b = Math.Clamp(b + d5, 0, 255);
                    g = Math.Clamp(g + d6, 0, 255);
                    r = Math.Clamp(r + d5, 0, 255);
                }

                int r5 = (r * 31 + 127) / 255;
                int g6 = (g * 63 + 127) / 255;
                int b5 = (b * 31 + 127) / 255;

                ushort packed = isBgr
                    ? (ushort)((b5 << 11) | (g6 << 5) | r5)
                    : (ushort)((r5 << 11) | (g6 << 5) | b5);

                if (isBigEndian)
                {
                    output[dstIdx++] = (byte)(packed >> 8);
                    output[dstIdx++] = (byte)(packed & 0xFF);
                }
                else
                {
                    output[dstIdx++] = (byte)(packed & 0xFF);
                    output[dstIdx++] = (byte)(packed >> 8);
                }
            }
        }

        return output;
    }

    private static void EncodeRgb565FloydSteinberg(
        ReadOnlySpan<byte> bgra,
        Span<byte> output,
        int width,
        int height,
        bool isBgr,
        bool isBigEndian)
    {
        int rowStrideFloats = (width + 2) * 3;
        var curErr = ArrayPool<float>.Shared.Rent(rowStrideFloats);
        var nextErr = ArrayPool<float>.Shared.Rent(rowStrideFloats);
        Array.Clear(curErr, 0, rowStrideFloats);
        Array.Clear(nextErr, 0, rowStrideFloats);

        try
        {
            int dstIdx = 0;

            for (int y = 0; y < height; y++)
            {
                int rowBase = y * width * 4;
                Array.Clear(nextErr, 0, rowStrideFloats);

                for (int x = 0; x < width; x++)
                {
                    int sIdx = rowBase + x * 4;
                    int eIdx = (x + 1) * 3;

                    int b = Math.Clamp((int)MathF.Round(bgra[sIdx] + curErr[eIdx]), 0, 255);
                    int g = Math.Clamp((int)MathF.Round(bgra[sIdx + 1] + curErr[eIdx + 1]), 0, 255);
                    int r = Math.Clamp((int)MathF.Round(bgra[sIdx + 2] + curErr[eIdx + 2]), 0, 255);

                    int r5 = (r * 31 + 127) / 255;
                    int g6 = (g * 63 + 127) / 255;
                    int b5 = (b * 31 + 127) / 255;

                    int qB = (b5 << 3) | (b5 >> 2);
                    int qG = (g6 << 2) | (g6 >> 4);
                    int qR = (r5 << 3) | (r5 >> 2);

                    float errB = b - qB;
                    float errG = g - qG;
                    float errR = r - qR;

                    // Right (x + 1, y): 7/16
                    int rightIdx = (x + 2) * 3;
                    curErr[rightIdx] += errB * (7f / 16f);
                    curErr[rightIdx + 1] += errG * (7f / 16f);
                    curErr[rightIdx + 2] += errR * (7f / 16f);

                    // Bottom-left (x - 1, y + 1): 3/16
                    int blIdx = x * 3;
                    nextErr[blIdx] += errB * (3f / 16f);
                    nextErr[blIdx + 1] += errG * (3f / 16f);
                    nextErr[blIdx + 2] += errR * (3f / 16f);

                    // Bottom (x, y + 1): 5/16
                    nextErr[eIdx] += errB * (5f / 16f);
                    nextErr[eIdx + 1] += errG * (5f / 16f);
                    nextErr[eIdx + 2] += errR * (5f / 16f);

                    // Bottom-right (x + 1, y + 1): 1/16
                    nextErr[rightIdx] += errB * (1f / 16f);
                    nextErr[rightIdx + 1] += errG * (1f / 16f);
                    nextErr[rightIdx + 2] += errR * (1f / 16f);

                    ushort packed = isBgr
                        ? (ushort)((b5 << 11) | (g6 << 5) | r5)
                        : (ushort)((r5 << 11) | (g6 << 5) | b5);

                    if (isBigEndian)
                    {
                        output[dstIdx++] = (byte)(packed >> 8);
                        output[dstIdx++] = (byte)(packed & 0xFF);
                    }
                    else
                    {
                        output[dstIdx++] = (byte)(packed & 0xFF);
                        output[dstIdx++] = (byte)(packed >> 8);
                    }
                }

                (curErr, nextErr) = (nextErr, curErr);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(curErr);
            ArrayPool<float>.Shared.Return(nextErr);
        }
    }

    public static byte[] DecodeRgb565ToBgra(
        ReadOnlySpan<byte> rgb565Bytes,
        int width,
        int height,
        AioLcdWirePixelFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int pixelCount = checked(width * height);
        int requiredBytes = checked(pixelCount * 2);
        if (rgb565Bytes.Length < requiredBytes)
        {
            throw new ArgumentException($"RGB565 buffer ({rgb565Bytes.Length}) is smaller than {requiredBytes} bytes.", nameof(rgb565Bytes));
        }

        var effective = format == AioLcdWirePixelFormat.Auto
            ? AioLcdWirePixelFormat.Rgb565LittleEndian
            : format;

        bool isBgr = effective is AioLcdWirePixelFormat.Bgr565BigEndian or AioLcdWirePixelFormat.Bgr565LittleEndian;
        bool isBigEndian = effective is AioLcdWirePixelFormat.Rgb565BigEndian or AioLcdWirePixelFormat.Bgr565BigEndian;

        var bgra = new byte[checked(pixelCount * 4)];
        int srcIdx = 0;
        int dstIdx = 0;

        for (int i = 0; i < pixelCount; i++)
        {
            ushort packed = isBigEndian
                ? (ushort)((rgb565Bytes[srcIdx] << 8) | rgb565Bytes[srcIdx + 1])
                : (ushort)(rgb565Bytes[srcIdx] | (rgb565Bytes[srcIdx + 1] << 8));
            srcIdx += 2;

            int r5;
            int g6;
            int b5;
            if (isBgr)
            {
                b5 = (packed >> 11) & 0x1F;
                g6 = (packed >> 5) & 0x3F;
                r5 = packed & 0x1F;
            }
            else
            {
                r5 = (packed >> 11) & 0x1F;
                g6 = (packed >> 5) & 0x3F;
                b5 = packed & 0x1F;
            }

            bgra[dstIdx++] = (byte)((b5 << 3) | (b5 >> 2));
            bgra[dstIdx++] = (byte)((g6 << 2) | (g6 >> 4));
            bgra[dstIdx++] = (byte)((r5 << 3) | (r5 >> 2));
            bgra[dstIdx++] = 255;
        }

        return bgra;
    }

    // ── Shared Helpers ─────────────────────────────────────────────────────────────────────

    public static bool TryParseHexColor(
        string? hex,
        out byte a,
        out byte r,
        out byte g,
        out byte b,
        byte defaultAlpha = 255,
        byte fallbackR = 0,
        byte fallbackG = 0,
        byte fallbackB = 0)
    {
        a = defaultAlpha;
        r = fallbackR;
        g = fallbackG;
        b = fallbackB;

        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
        {
            span = span[1..];
        }

        if (span.Length == 6 &&
            byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rr) &&
            byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var gg) &&
            byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bb))
        {
            a = defaultAlpha;
            r = rr;
            g = gg;
            b = bb;
            return true;
        }

        if (span.Length == 8 &&
            byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var aa) &&
            byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rr) &&
            byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out gg) &&
            byte.TryParse(span.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bb))
        {
            a = aa;
            r = rr;
            g = gg;
            b = bb;
            return true;
        }

        return false;
    }

    private static byte ClampToByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
    private static byte ClampToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value), 0, 255);
}
