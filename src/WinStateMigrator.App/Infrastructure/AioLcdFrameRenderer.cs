using System.Buffers;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Infrastructure;

public sealed record AioLcdRenderOptions(
    int Width,
    int Height,
    int RotationDegrees,
    bool UseRgb565,
    bool BigEndianRgb565,
    bool ShowCpuOverlay,
    bool ShowGpuOverlay,
    bool ShowRamOverlay,
    bool ShowClockOverlay,
    string AccentHex,
    string CustomTitle,
    bool UseFahrenheit = false);

/// <summary>
/// High-fidelity AIO watercooler LCD frame decoder, widget overlay rasterizer,
/// and off-thread pixel composer (GIF89a full-canvas compositing, sRGB normalization,
/// grayscale-antialiased vector text with outline &amp; shadow, RGB565/JPEG wire encoding).
/// </summary>
public static class AioLcdFrameRenderer
{
    private const int MaxWireJpegBytes = 440_000;
    private const int MaxGifLogicalDimension = 640;
    public const long MaxGifFileSizeBytes = 50L * 1024 * 1024; // 50 MB safety cap
    public const int MaxGifDecodedFrames = 300;                // Cap decoded RAM frames to avoid OOM

    /// <summary>
    /// Decodes a static image (PNG/JPG/BMP/WebP/etc.) or animated GIF89a into full-canvas
    /// straight-alpha <c>Bgra32</c> composited frames with per-frame delay metadata.
    /// </summary>
    public static List<CompositedBgraFrame> LoadRawMediaFrames(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return [];
        }

        var fi = new FileInfo(filePath);
        if (fi.Length > MaxGifFileSizeBytes &&
            filePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            LiveTerminalBus.Warn($"Skipped oversized GIF '{fi.Name}' ({fi.Length / (1024 * 1024)} MB exceeds {MaxGifFileSizeBytes / (1024 * 1024)} MB safety limit).");
            return [];
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0)
        {
            return [];
        }

        if (decoder is GifBitmapDecoder)
        {
            return DecodeGifFrames(decoder);
        }

        return DecodeStaticImageFrame(decoder.Frames[0]);
    }

    private static List<CompositedBgraFrame> DecodeGifFrames(BitmapDecoder decoder)
    {
        var globalMeta = decoder.Metadata as BitmapMetadata;
        int logicalW = TryGetMetadataInt(globalMeta, "/logscrdesc/Width", out var lw) ? lw : 0;
        int logicalH = TryGetMetadataInt(globalMeta, "/logscrdesc/Height", out var lh) ? lh : 0;

        if (logicalW <= 0 || logicalH <= 0)
        {
            int maxRight = 0;
            int maxBottom = 0;
            foreach (var frame in decoder.Frames)
            {
                var meta = frame.Metadata as BitmapMetadata;
                int left = TryGetMetadataInt(meta, "/imgdesc/Left", out var l) ? Math.Max(0, l) : 0;
                int top = TryGetMetadataInt(meta, "/imgdesc/Top", out var t) ? Math.Max(0, t) : 0;
                int frameW = TryGetMetadataInt(meta, "/imgdesc/Width", out var mw) && mw > 0 ? mw : frame.PixelWidth;
                int frameH = TryGetMetadataInt(meta, "/imgdesc/Height", out var mh) && mh > 0 ? mh : frame.PixelHeight;
                maxRight = Math.Max(maxRight, left + Math.Max(frameW, Math.Max(1, frame.PixelWidth)));
                maxBottom = Math.Max(maxBottom, top + Math.Max(frameH, Math.Max(1, frame.PixelHeight)));
            }

            if (logicalW <= 0) logicalW = Math.Max(1, maxRight);
            if (logicalH <= 0) logicalH = Math.Max(1, maxBottom);
        }

        int outW = logicalW;
        int outH = logicalH;
        AioLcdPixelPipeline.Lanczos3ResampleSession? downscaler = null;

        if (logicalW > MaxGifLogicalDimension || logicalH > MaxGifLogicalDimension)
        {
            double scale = Math.Min((double)MaxGifLogicalDimension / logicalW, (double)MaxGifLogicalDimension / logicalH);
            outW = Math.Max(1, (int)Math.Round(logicalW * scale));
            outH = Math.Max(1, (int)Math.Round(logicalH * scale));
            downscaler = new AioLcdPixelPipeline.Lanczos3ResampleSession(
                logicalW,
                logicalH,
                outW,
                outH,
                new AioLcdMediaTransform
                {
                    FitMode = AioLcdImageFitMode.Stretch,
                    BackgroundFillHex = "#00000000"
                });
        }

        var compositor = new AioLcdPixelPipeline.GifCanvasCompositor(logicalW, logicalH);
        var frameLimit = Math.Min(decoder.Frames.Count, MaxGifDecodedFrames);
        if (decoder.Frames.Count > MaxGifDecodedFrames)
        {
            LiveTerminalBus.Warn($"Animated GIF has {decoder.Frames.Count} frames — capping to first {MaxGifDecodedFrames} frames to keep RAM usage safe.");
        }

        var result = new List<CompositedBgraFrame>(frameLimit);
        byte[]? copyScratch = null;

        try
        {
            for (var frameIdx = 0; frameIdx < frameLimit; frameIdx++)
            {
                var frame = decoder.Frames[frameIdx];
                var meta = frame.Metadata as BitmapMetadata;
                int left = TryGetMetadataInt(meta, "/imgdesc/Left", out var l) ? Math.Max(0, l) : 0;
                int top = TryGetMetadataInt(meta, "/imgdesc/Top", out var t) ? Math.Max(0, t) : 0;
                int disposal = TryGetMetadataInt(meta, "/grctlext/Disposal", out var disp) ? disp : 0;
                int rawDelay = TryGetMetadataInt(meta, "/grctlext/Delay", out var del) ? del : 10;
                int rawDelayMs = rawDelay > 0 ? rawDelay * 10 : 100;
                int delayMs = rawDelayMs <= 10 ? 100 : Math.Clamp(rawDelayMs, 20, 5000);

                int actualW = Math.Max(1, frame.PixelWidth);
                int actualH = Math.Max(1, frame.PixelHeight);

                var bgraSource = frame.Format == PixelFormats.Bgra32
                    ? (BitmapSource)frame
                    : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

                int stride = actualW * 4;
                int neededBytes = checked(actualH * stride);
                if (copyScratch is null || copyScratch.Length < neededBytes)
                {
                    if (copyScratch is not null)
                    {
                        ArrayPool<byte>.Shared.Return(copyScratch);
                    }
                    copyScratch = ArrayPool<byte>.Shared.Rent(neededBytes);
                }

                bgraSource.CopyPixels(copyScratch, stride, 0);

                compositor.CompositeNextFrame(
                    copyScratch.AsSpan(0, neededBytes),
                    actualW,
                    actualH,
                    left,
                    top,
                    disposal,
                    canvasSpan =>
                    {
                        byte[] outPixels;
                        if (downscaler is not null)
                        {
                            outPixels = downscaler.ResampleFrame(canvasSpan);
                        }
                        else
                        {
                            outPixels = new byte[compositor.CanvasBytes];
                            canvasSpan.CopyTo(outPixels);
                        }

                        result.Add(new CompositedBgraFrame(outPixels, outW, outH, delayMs));
                    });
            }

            return result;
        }
        finally
        {
            downscaler?.Dispose();
            if (copyScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(copyScratch);
            }
        }
    }

    private static List<CompositedBgraFrame> DecodeStaticImageFrame(BitmapFrame frame)
    {
        BitmapSource colorNormalized = frame;
        try
        {
            if (frame.ColorContexts is { Count: > 0 })
            {
                var srgbContext = new ColorContext(PixelFormats.Bgra32);
                colorNormalized = new ColorConvertedBitmap(frame, frame.ColorContexts[0], srgbContext, PixelFormats.Bgra32);
            }
        }
        catch
        {
            colorNormalized = frame;
        }

        BitmapSource bgra;
        try
        {
            bgra = colorNormalized.Format == PixelFormats.Bgra32
                ? colorNormalized
                : new FormatConvertedBitmap(colorNormalized, PixelFormats.Bgra32, null, 0);
        }
        catch
        {
            bgra = frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        }

        int width = Math.Max(1, bgra.PixelWidth);
        int height = Math.Max(1, bgra.PixelHeight);
        int stride = width * 4;
        var pixels = new byte[checked(height * stride)];
        bgra.CopyPixels(pixels, stride, 0);

        return [new CompositedBgraFrame(pixels, width, height, 100)];
    }

    private static bool TryGetMetadataInt(BitmapMetadata? meta, string query, out int value)
    {
        value = 0;
        if (meta is null) return false;

        try
        {
            if (!meta.ContainsQuery(query))
            {
                return false;
            }

            var obj = meta.GetQuery(query);
            switch (obj)
            {
                case ushort us:
                    value = us;
                    return true;
                case short s:
                    value = s;
                    return true;
                case byte b:
                    value = b;
                    return true;
                case int i:
                    value = i;
                    return true;
                case uint ui:
                    value = (int)Math.Min(ui, int.MaxValue);
                    return true;
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Legacy helper preserved for compatibility — decodes media via the upgraded GIF89a compositor
    /// and returns frozen <see cref="BitmapSource"/> frames.
    /// </summary>
    public static List<(BitmapSource Frame, int DelayMs)> LoadMediaFrames(string filePath)
    {
        var raw = LoadRawMediaFrames(filePath);
        var result = new List<(BitmapSource, int)>(raw.Count);
        foreach (var f in raw)
        {
            result.Add((CreateFrozenBitmapFromBgra(f.BgraPixels, f.Width, f.Height), f.DelayMs));
        }

        return result;
    }

    /// <summary>
    /// Renders all visible widgets of <paramref name="preset"/> onto a transparent <c>Pbgra32</c>
    /// byte buffer using grayscale text anti-aliasing (eliminates ClearType subpixel color fringing on RGB565 panels).
    /// Must be called on an STA / WPF UI Dispatcher thread.
    /// </summary>
    public static byte[] RenderWidgetsOverlayPbgra(
        AioLcdLayoutPreset preset,
        HardwareTelemetrySnapshot telemetry,
        int composeW,
        int composeH,
        DateTime? nowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(telemetry);

        composeW = Math.Clamp(composeW, 1, 3840);
        composeH = Math.Clamp(composeH, 1, 3840);
        var now = nowOverride ?? DateTime.Now;

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);

        using (var dc = visual.RenderOpen())
        {
            foreach (var widget in preset.Widgets.Where(w => w.IsVisible).OrderBy(w => w.ZIndex))
            {
                var (label, _, fullText) = AioLcdLayoutPreset.FormatWidgetTelemetry(
                    widget,
                    telemetry,
                    preset.UseFahrenheit,
                    now);

                var box = new Rect(
                    widget.X,
                    widget.Y,
                    Math.Max(16.0, widget.Width),
                    Math.Max(14.0, widget.Height));

                if (widget.DisplayMode == AioLcdWidgetDisplayMode.BoxedCard)
                {
                    double opacity = Math.Clamp(widget.BackgroundOpacity, 0.0, 1.0);
                    byte alpha = (byte)Math.Round(opacity * 255.0);
                    var cardColor = ParseColor(widget.BackgroundColorHex, Color.FromRgb(15, 23, 42));
                    var cardBrush = new SolidColorBrush(Color.FromArgb(alpha, cardColor.R, cardColor.G, cardColor.B));
                    cardBrush.Freeze();

                    Pen? borderPen = null;
                    if (widget.BorderWidth > 0.05)
                    {
                        var borderBrush = ParseFrozenBrush(widget.BorderColorHex, Color.FromRgb(56, 189, 248));
                        borderPen = new Pen(borderBrush, widget.BorderWidth);
                        borderPen.Freeze();
                    }

                    double radius = Math.Clamp(widget.CornerRadius, 0.0, Math.Min(box.Width, box.Height) * 0.5);
                    dc.DrawRoundedRectangle(cardBrush, borderPen, box, radius, radius);
                    dc.PushClip(new RectangleGeometry(box, radius, radius));
                }

                if (!string.IsNullOrEmpty(fullText))
                {
                    double pad = Math.Clamp(widget.Padding, 0.0, 32.0);
                    var inner = new Rect(
                        box.X + pad,
                        box.Y + pad,
                        Math.Max(4.0, box.Width - pad * 2.0),
                        Math.Max(4.0, box.Height - pad * 2.0));

                    var textBrush = ParseFrozenBrush(widget.TextColorHex, Colors.White);
                    var labelBrush = ParseFrozenBrush(widget.LabelColorHex, Color.FromRgb(147, 197, 253));
                    var fontFamily = ResolveFontFamily(widget.FontFamily);
                    var fontWeight = ParseFontWeight(widget.FontWeight);
                    double fontSize = Math.Clamp(widget.FontSize, 6.0, 140.0);

                    var ft = new FormattedText(
                        fullText,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(fontFamily, FontStyles.Normal, fontWeight, FontStretches.Normal),
                        fontSize,
                        textBrush,
                        1.0);

                    if (!string.IsNullOrEmpty(label) && widget.ShowLabel)
                    {
                        int labelLen = Math.Min(label.Length, fullText.Length);
                        ft.SetForegroundBrush(labelBrush, 0, labelLen);
                    }

                    double tx = widget.TextAlignment?.Trim().ToUpperInvariant() switch
                    {
                        "LEFT" => inner.Left,
                        "RIGHT" => inner.Right - ft.Width,
                        _ => inner.Left + (inner.Width - ft.Width) / 2.0
                    };
                    double ty = inner.Top + (inner.Height - ft.Height) / 2.0;
                    var textOrigin = new Point(tx, ty);

                    Geometry? textGeometry = null;
                    if (widget.EnableTextShadow || (widget.EnableTextOutline && widget.OutlineThickness > 0.0))
                    {
                        textGeometry = ft.BuildGeometry(textOrigin);
                    }

                    if (widget.EnableTextShadow && textGeometry is not null)
                    {
                        var shadowBrush = ParseFrozenBrush(widget.ShadowColorHex, Color.FromArgb(204, 0, 0, 0));
                        dc.PushTransform(new TranslateTransform(1.5, 1.5));
                        dc.DrawGeometry(shadowBrush, null, textGeometry);
                        dc.Pop();
                    }

                    if (widget.EnableTextOutline && widget.OutlineThickness > 0.0 && textGeometry is not null)
                    {
                        var outlineBrush = ParseFrozenBrush(widget.OutlineColorHex, Colors.Black);
                        var outlinePen = new Pen(outlineBrush, widget.OutlineThickness * 2.0)
                        {
                            LineJoin = PenLineJoin.Round,
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round
                        };
                        outlinePen.Freeze();
                        dc.DrawGeometry(null, outlinePen, textGeometry);
                    }

                    dc.DrawText(ft, textOrigin);
                }

                if (widget.DisplayMode == AioLcdWidgetDisplayMode.BoxedCard)
                {
                    dc.Pop();
                }
            }
        }

        var rtb = new RenderTargetBitmap(composeW, composeH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        int stride = composeW * 4;
        var pbgra = new byte[checked(composeH * stride)];
        rtb.CopyPixels(pbgra, stride, 0);
        return pbgra;
    }

    /// <summary>
    /// Thread-safe, pure-CPU frame compositor. Takes a pre-resampled <c>Bgra32</c> background buffer
    /// and a <c>Pbgra32</c> widget overlay buffer, applies calibration LUT, blends overlay,
    /// rotates for the physical panel orientation, and encodes RGB565/BGR565 or JPEG wire payloads.
    /// Safe to execute at 20–30 FPS on background threads.
    /// </summary>
    public static (byte[] PreviewBgra, byte[] WirePayload, int WireWidth, int WireHeight) ComposeFinalFrameOffThread(
        byte[]? resampledBackgroundBgra,
        byte[]? overlayPbgra,
        int composeW,
        int composeH,
        AioLcdLayoutPreset preset,
        bool useRgb565,
        bool bigEndianDefault,
        bool simulateWirePreview = true) =>
        ComposeFinalFrameOffThread(
            resampledBackgroundBgra,
            overlayPbgra,
            composeW,
            composeH,
            preset,
            useRgb565,
            bigEndianDefault,
            preset.RotationDegrees,
            simulateWirePreview);

    public static (byte[] PreviewBgra, byte[] WirePayload, int WireWidth, int WireHeight) ComposeFinalFrameOffThread(
        byte[]? resampledBackgroundBgra,
        byte[]? overlayPbgra,
        int composeW,
        int composeH,
        AioLcdLayoutPreset preset,
        bool useRgb565,
        bool bigEndianDefault,
        int totalRotationDegrees,
        bool simulateWirePreview = true)
    {
        ArgumentNullException.ThrowIfNull(preset);

        int requiredBytes = checked(composeW * composeH * 4);
        var buf = new byte[requiredBytes];
        PrepareComposedCanvas(resampledBackgroundBgra, overlayPbgra, requiredBytes, preset, buf);

        int normRot = ((totalRotationDegrees % 360) + 360) % 360;
        byte[] wirePayload;
        byte[] previewBgra;
        int wireW;
        int wireH;

        byte[]? rotatedScratch = null;
        try
        {
            byte[] encodedSrc;
            if (normRot == 0)
            {
                wireW = composeW;
                wireH = composeH;
                encodedSrc = buf;
            }
            else
            {
                rotatedScratch = ArrayPool<byte>.Shared.Rent(requiredBytes);
                AioLcdPixelPipeline.RotateOrthogonalBgra(
                    buf.AsSpan(0, requiredBytes),
                    rotatedScratch.AsSpan(0, requiredBytes),
                    composeW,
                    composeH,
                    normRot,
                    out wireW,
                    out wireH);
                encodedSrc = rotatedScratch;
            }

            if (useRgb565)
            {
                var effectiveFmt = AioLcdPixelPipeline.ResolveEffectiveWireFormat(
                    bigEndianDefault,
                    preset.Calibration.WireFormatOverride);

                wirePayload = AioLcdPixelPipeline.EncodeRgb565(
                    encodedSrc.AsSpan(0, requiredBytes),
                    wireW,
                    wireH,
                    effectiveFmt,
                    preset.Calibration.DitherMode);

                if (simulateWirePreview)
                {
                    if (normRot == 0)
                    {
                        previewBgra = AioLcdPixelPipeline.DecodeRgb565ToBgra(wirePayload, wireW, wireH, effectiveFmt);
                    }
                    else
                    {
                        var sim565 = AioLcdPixelPipeline.EncodeRgb565(
                            buf,
                            composeW,
                            composeH,
                            effectiveFmt,
                            preset.Calibration.DitherMode);
                        previewBgra = AioLcdPixelPipeline.DecodeRgb565ToBgra(sim565, composeW, composeH, effectiveFmt);
                    }
                }
                else
                {
                    previewBgra = buf;
                }
            }
            else
            {
                wirePayload = EncodeJpegFromBgra(encodedSrc, wireW, wireH, preset.Calibration.JpegQuality);
                previewBgra = buf;
            }

            return (previewBgra, wirePayload, wireW, wireH);
        }
        finally
        {
            if (rotatedScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(rotatedScratch);
            }
        }
    }

    /// <summary>
    /// Zero-intermediate-allocation streaming compositor for hardware USB frame transmission.
    /// Rents temporary canvas/rotation scratch buffers from <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public static (byte[] WirePayload, int WireWidth, int WireHeight) ComposeWirePayloadOffThread(
        byte[]? resampledBackgroundBgra,
        byte[]? overlayPbgra,
        int composeW,
        int composeH,
        AioLcdLayoutPreset preset,
        bool useRgb565,
        bool bigEndianDefault,
        int totalRotationDegrees)
    {
        ArgumentNullException.ThrowIfNull(preset);

        int requiredBytes = checked(composeW * composeH * 4);
        var buf = ArrayPool<byte>.Shared.Rent(requiredBytes);
        byte[]? rotatedScratch = null;

        try
        {
            PrepareComposedCanvas(resampledBackgroundBgra, overlayPbgra, requiredBytes, preset, buf);

            int normRot = ((totalRotationDegrees % 360) + 360) % 360;
            byte[] encodedSrc;
            int wireW;
            int wireH;

            if (normRot == 0)
            {
                wireW = composeW;
                wireH = composeH;
                encodedSrc = buf;
            }
            else
            {
                rotatedScratch = ArrayPool<byte>.Shared.Rent(requiredBytes);
                AioLcdPixelPipeline.RotateOrthogonalBgra(
                    buf.AsSpan(0, requiredBytes),
                    rotatedScratch.AsSpan(0, requiredBytes),
                    composeW,
                    composeH,
                    normRot,
                    out wireW,
                    out wireH);
                encodedSrc = rotatedScratch;
            }

            byte[] wirePayload;
            if (useRgb565)
            {
                var effectiveFmt = AioLcdPixelPipeline.ResolveEffectiveWireFormat(
                    bigEndianDefault,
                    preset.Calibration.WireFormatOverride);

                wirePayload = AioLcdPixelPipeline.EncodeRgb565(
                    encodedSrc.AsSpan(0, requiredBytes),
                    wireW,
                    wireH,
                    effectiveFmt,
                    preset.Calibration.DitherMode);
            }
            else
            {
                wirePayload = EncodeJpegFromBgra(encodedSrc, wireW, wireH, preset.Calibration.JpegQuality);
            }

            return (wirePayload, wireW, wireH);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            if (rotatedScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(rotatedScratch);
            }
        }
    }

    /// <summary>
    /// Renders a calibrated (and optionally RGB565 wire-simulated) preview directly into a caller-owned
    /// reusable BGRA buffer for <see cref="WriteableBitmap.WritePixels"/> with zero per-tick allocations.
    /// </summary>
    public static void ComposePreviewIntoBuffer(
        byte[]? resampledBackgroundBgra,
        int composeW,
        int composeH,
        AioLcdLayoutPreset preset,
        bool simulateRgb565,
        byte[] dstBgraBuffer)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(dstBgraBuffer);

        int requiredBytes = checked(composeW * composeH * 4);
        if (dstBgraBuffer.Length < requiredBytes)
        {
            throw new ArgumentException($"Destination preview buffer ({dstBgraBuffer.Length}) is smaller than {requiredBytes} bytes.", nameof(dstBgraBuffer));
        }

        PrepareComposedCanvas(resampledBackgroundBgra, overlayPbgra: null, requiredBytes, preset, dstBgraBuffer);

        if (!simulateRgb565)
        {
            return;
        }

        // Quantize and decode preview pixels directly in-place (zero wire array allocation)
        SimulateRgb565InPlace(dstBgraBuffer.AsSpan(0, requiredBytes), composeW, composeH, preset.Calibration.DitherMode);
    }

    private static void PrepareComposedCanvas(
        byte[]? resampledBackgroundBgra,
        byte[]? overlayPbgra,
        int requiredBytes,
        AioLcdLayoutPreset preset,
        byte[] dstBuf)
    {
        AioLcdPixelPipeline.TryParseHexColor(
            preset.MediaTransform.BackgroundFillHex,
            out _,
            out byte fillR,
            out byte fillG,
            out byte fillB,
            defaultAlpha: 255,
            fallbackR: 11,
            fallbackG: 15,
            fallbackB: 25);

        if (resampledBackgroundBgra is not null && resampledBackgroundBgra.Length >= requiredBytes)
        {
            Buffer.BlockCopy(resampledBackgroundBgra, 0, dstBuf, 0, requiredBytes);
            FlattenBackgroundAlphaInPlace(dstBuf, requiredBytes, fillR, fillG, fillB);
        }
        else
        {
            FillOpaqueBgra(dstBuf, requiredBytes, fillR, fillG, fillB);
        }

        AioLcdPixelPipeline.ApplyCalibrationInPlace(dstBuf.AsSpan(0, requiredBytes), preset.Calibration);

        if (overlayPbgra is not null && overlayPbgra.Length >= requiredBytes)
        {
            AioLcdPixelPipeline.AlphaBlendPbgraOverlayInPlace(dstBuf.AsSpan(0, requiredBytes), overlayPbgra.AsSpan(0, requiredBytes));
        }
    }

    private static readonly sbyte[] PreviewBayer5Delta = BuildPreviewBayerDelta(4);
    private static readonly sbyte[] PreviewBayer6Delta = BuildPreviewBayerDelta(2);

    private static sbyte[] BuildPreviewBayerDelta(int maxOffset)
    {
        int[] bayer4x4 =
        [
            0, 8, 2, 10,
            12, 4, 14, 6,
            3, 11, 1, 9,
            15, 7, 13, 5
        ];
        var table = new sbyte[16];
        for (int i = 0; i < 16; i++)
        {
            table[i] = (sbyte)Math.Round(((bayer4x4[i] - 7.5) / 7.5) * maxOffset);
        }
        return table;
    }

    private static void SimulateRgb565InPlace(Span<byte> bgra, int width, int height, AioLcdDitherMode dither)
    {
        if (dither == AioLcdDitherMode.FloydSteinberg)
        {
            var sim565 = AioLcdPixelPipeline.EncodeRgb565(bgra, width, height, AioLcdWirePixelFormat.Rgb565LittleEndian, dither);
            var decoded = AioLcdPixelPipeline.DecodeRgb565ToBgra(sim565, width, height, AioLcdWirePixelFormat.Rgb565LittleEndian);
            decoded.AsSpan(0, bgra.Length).CopyTo(bgra);
            return;
        }

        bool useBayer = dither == AioLcdDitherMode.OrderedBayer4x4;
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width * 4;
            int bayerRow = (y & 3) << 2;

            for (int x = 0; x < width; x++)
            {
                int idx = rowBase + x * 4;
                int b = bgra[idx];
                int g = bgra[idx + 1];
                int r = bgra[idx + 2];

                if (useBayer)
                {
                    int bayerPos = bayerRow | (x & 3);
                    int d5 = PreviewBayer5Delta[bayerPos];
                    int d6 = PreviewBayer6Delta[bayerPos];
                    b = Math.Clamp(b + d5, 0, 255);
                    g = Math.Clamp(g + d6, 0, 255);
                    r = Math.Clamp(r + d5, 0, 255);
                }

                int r5 = (r * 31 + 127) / 255;
                int g6 = (g * 63 + 127) / 255;
                int b5 = (b * 31 + 127) / 255;

                bgra[idx] = (byte)((b5 << 3) | (b5 >> 2));
                bgra[idx + 1] = (byte)((g6 << 2) | (g6 >> 4));
                bgra[idx + 2] = (byte)((r5 << 3) | (r5 >> 2));
                bgra[idx + 3] = 255;
            }
        }
    }

    public static BitmapSource CreateFrozenBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            bgra,
            checked(width * 4));
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Legacy frame rendering overload preserved for backwards compatibility.
    /// </summary>
    public static (BitmapSource Preview, byte[] WirePayload, int WireWidth, int WireHeight) RenderFrame(
        BitmapSource? backgroundFrame,
        HardwareTelemetrySnapshot telemetry,
        AioLcdRenderOptions options)
    {
        var wireW = Math.Clamp(options.Width, 128, 1920);
        var wireH = Math.Clamp(options.Height, 128, 1200);
        var rot = ((options.RotationDegrees % 360) + 360) % 360;
        var composeW = rot is 90 or 270 ? wireH : wireW;
        var composeH = rot is 90 or 270 ? wireW : wireH;

        byte[]? resampledBg = null;
        if (backgroundFrame is not null)
        {
            var bgra = backgroundFrame.Format == PixelFormats.Bgra32
                ? backgroundFrame
                : new FormatConvertedBitmap(backgroundFrame, PixelFormats.Bgra32, null, 0);
            int srcW = Math.Max(1, bgra.PixelWidth);
            int srcH = Math.Max(1, bgra.PixelHeight);
            var srcPixels = new byte[checked(srcW * srcH * 4)];
            bgra.CopyPixels(srcPixels, srcW * 4, 0);
            resampledBg = AioLcdPixelPipeline.ResampleLanczos3(
                srcPixels,
                srcW,
                srcH,
                composeW,
                composeH,
                new AioLcdMediaTransform { FitMode = AioLcdImageFitMode.Cover });
        }

        var preset = new AioLcdLayoutPreset
        {
            CanvasWidth = composeW,
            CanvasHeight = composeH,
            RotationDegrees = rot,
            UseFahrenheit = options.UseFahrenheit,
            Calibration = new AioLcdCalibrationSettings
            {
                BackgroundDimOpacity = options.ShowCpuOverlay || options.ShowGpuOverlay || options.ShowRamOverlay || options.ShowClockOverlay ? 0.55 : 0.0
            }
        };

        if (!string.IsNullOrWhiteSpace(options.CustomTitle))
        {
            preset.Widgets.Add(new AioLcdWidgetConfig
            {
                SensorKind = AioLcdSensorKind.CustomText,
                CustomText = options.CustomTitle,
                ShowLabel = false,
                X = 12,
                Y = 12,
                Width = composeW - 24,
                Height = 28,
                FontSize = 16,
                TextColorHex = options.AccentHex
            });
        }
        else if (options.ShowClockOverlay)
        {
            preset.Widgets.Add(new AioLcdWidgetConfig
            {
                SensorKind = AioLcdSensorKind.LiveClock,
                ShowLabel = false,
                ShowSeconds = true,
                X = 12,
                Y = 12,
                Width = composeW - 24,
                Height = 28,
                FontSize = 16,
                TextColorHex = options.AccentHex
            });
        }

        if (options.ShowCpuOverlay)
        {
            preset.Widgets.Add(new AioLcdWidgetConfig
            {
                SensorKind = AioLcdSensorKind.CpuTemp,
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                X = 16,
                Y = composeH * 0.22,
                Width = composeW - 32,
                Height = composeH * 0.24,
                FontSize = Math.Max(22, composeH * 0.09),
                BorderColorHex = options.AccentHex,
                LabelColorHex = options.AccentHex
            });
        }

        if (options.ShowGpuOverlay)
        {
            preset.Widgets.Add(new AioLcdWidgetConfig
            {
                SensorKind = AioLcdSensorKind.GpuTemp,
                DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                X = 16,
                Y = composeH * 0.52,
                Width = composeW - 32,
                Height = composeH * 0.24,
                FontSize = Math.Max(22, composeH * 0.09),
                BorderColorHex = "#34D399",
                LabelColorHex = "#34D399"
            });
        }

        if (options.ShowRamOverlay)
        {
            preset.Widgets.Add(new AioLcdWidgetConfig
            {
                SensorKind = AioLcdSensorKind.RamUsagePercent,
                X = 16,
                Y = composeH - 36,
                Width = composeW - 32,
                Height = 26,
                FontSize = 14,
                TextColorHex = "#94A3B8"
            });
        }

        var overlay = RenderWidgetsOverlayPbgra(preset, telemetry, composeW, composeH);
        var (previewBgra, wirePayload, outW, outH) = ComposeFinalFrameOffThread(
            resampledBg,
            overlay,
            composeW,
            composeH,
            preset,
            options.UseRgb565,
            options.BigEndianRgb565,
            rot,
            simulateWirePreview: false);

        return (CreateFrozenBitmapFromBgra(previewBgra, composeW, composeH), wirePayload, outW, outH);
    }

    public static string FormatTemp(float? tempC, bool useFahrenheit)
    {
        if (!tempC.HasValue) return useFahrenheit ? "--°F" : "--°C";
        var val = useFahrenheit ? (tempC.Value * 9f / 5f) + 32f : tempC.Value;
        return useFahrenheit ? $"{val:0}°F" : $"{val:0}°C";
    }

    private static byte[] EncodeJpegFromBgra(byte[] bgra, int width, int height, int preferredQuality)
    {
        var frozen = CreateFrozenBitmapFromBgra(bgra, width, height);
        int q0 = Math.Clamp(preferredQuality, 50, 100);
        int[] qualities = [q0, Math.Min(q0, 85), Math.Min(q0, 72), 58];

        foreach (var quality in qualities.Distinct())
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(frozen));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            if (ms.Length <= MaxWireJpegBytes || quality == 58)
            {
                return ms.ToArray();
            }
        }

        return [];
    }

    private static void FillOpaqueBgra(byte[] buf, int length, byte r, byte g, byte b)
    {
        int len = Math.Min(buf.Length, length) & ~3;
        for (int i = 0; i < len; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
    }

    private static void FlattenBackgroundAlphaInPlace(byte[] buf, int length, byte fillR, byte fillG, byte fillB)
    {
        int len = Math.Min(buf.Length, length) & ~3;
        for (int i = 0; i < len; i += 4)
        {
            byte a = buf[i + 3];
            if (a == 255)
            {
                continue;
            }

            if (a == 0)
            {
                buf[i] = fillB;
                buf[i + 1] = fillG;
                buf[i + 2] = fillR;
                buf[i + 3] = 255;
                continue;
            }

            int invA = 255 - a;
            buf[i] = (byte)((buf[i] * a + fillB * invA + 127) / 255);
            buf[i + 1] = (byte)((buf[i + 1] * a + fillG * invA + 127) / 255);
            buf[i + 2] = (byte)((buf[i + 2] * a + fillR * invA + 127) / 255);
            buf[i + 3] = 255;
        }
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (AioLcdPixelPipeline.TryParseHexColor(hex, out byte a, out byte r, out byte g, out byte b))
        {
            return Color.FromArgb(a, r, g, b);
        }

        return fallback;
    }

    private static SolidColorBrush ParseFrozenBrush(string? hex, Color fallback)
    {
        var brush = new SolidColorBrush(ParseColor(hex, fallback));
        brush.Freeze();
        return brush;
    }

    private static FontFamily ResolveFontFamily(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new FontFamily("Segoe UI");
        }

        try
        {
            return new FontFamily(name);
        }
        catch
        {
            return new FontFamily("Segoe UI");
        }
    }

    private static FontWeight ParseFontWeight(string? weightName) =>
        weightName?.Trim().ToUpperInvariant() switch
        {
            "NORMAL" or "REGULAR" => FontWeights.Normal,
            "MEDIUM" => FontWeights.Medium,
            "SEMIBOLD" or "SEMI-BOLD" => FontWeights.SemiBold,
            "EXTRABOLD" or "EXTRA-BOLD" or "HEAVY" => FontWeights.ExtraBold,
            "BLACK" => FontWeights.Black,
            _ => FontWeights.Bold
        };
}
