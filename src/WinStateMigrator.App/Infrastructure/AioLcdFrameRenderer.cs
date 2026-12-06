using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
/// Renders crisp AIO watercooler LCD frames (static images, animated GIF frames, and live CPU/GPU temp overlays)
/// into both an upright WPF BitmapSource for in-app preview and an exact-dimension JPEG or RGB565 wire payload.
/// </summary>
public static class AioLcdFrameRenderer
{
    private const int MaxWireJpegBytes = 440_000;

    public static List<(BitmapSource Frame, int DelayMs)> LoadMediaFrames(string filePath)
    {
        var result = new List<(BitmapSource, int)>();
        if (!File.Exists(filePath)) return result;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        foreach (var frame in decoder.Frames)
        {
            var delayMs = 80;
            try
            {
                if (frame.Metadata is BitmapMetadata meta &&
                    meta.ContainsQuery("/grctlext/Delay") &&
                    meta.GetQuery("/grctlext/Delay") is ushort rawDelay &&
                    rawDelay > 0)
                {
                    delayMs = Math.Clamp(rawDelay * 10, 40, 2000);
                }
            }
            catch { }

            var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            var frozen = new WriteableBitmap(converted);
            frozen.Freeze();
            result.Add((frozen, delayMs));
        }

        return result;
    }

    public static (BitmapSource Preview, byte[] WirePayload, int WireWidth, int WireHeight) RenderFrame(
        BitmapSource? backgroundFrame,
        HardwareTelemetrySnapshot telemetry,
        AioLcdRenderOptions options)
    {
        var wireW = Math.Clamp(options.Width, 128, 1920);
        var wireH = Math.Clamp(options.Height, 128, 1200);
        var rot = ((options.RotationDegrees % 360) + 360) % 360;

        // If rotated 90/270 on a rectangular panel, compose in transposed dimensions so after rotation
        // the wire payload is still EXACTLY (wireW x wireH) matching the USBLCDNew header (#262).
        var composeW = rot is 90 or 270 ? wireH : wireW;
        var composeH = rot is 90 or 270 ? wireW : wireH;

        var accent = ParseBrush(options.AccentHex, Color.FromRgb(56, 189, 248));
        var visual = new DrawingVisual();

        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(
                new LinearGradientBrush(Color.FromRgb(10, 14, 24), Color.FromRgb(20, 27, 45), 90),
                null,
                new Rect(0, 0, composeW, composeH));

            if (backgroundFrame is not null)
            {
                var scale = Math.Max(composeW / backgroundFrame.Width, composeH / backgroundFrame.Height);
                var drawW = backgroundFrame.Width * scale;
                var drawH = backgroundFrame.Height * scale;
                var drawX = (composeW - drawW) / 2.0;
                var drawY = (composeH - drawH) / 2.0;

                dc.PushClip(new RectangleGeometry(new Rect(0, 0, composeW, composeH)));
                dc.DrawImage(backgroundFrame, new Rect(drawX, drawY, drawW, drawH));
                dc.Pop();

                if (options.ShowCpuOverlay || options.ShowGpuOverlay || options.ShowRamOverlay || options.ShowClockOverlay)
                {
                    dc.DrawRectangle(
                        new LinearGradientBrush(
                            Color.FromArgb(145, 8, 10, 18),
                            Color.FromArgb(190, 8, 10, 18),
                            90),
                        null,
                        new Rect(0, 0, composeW, composeH));
                }
            }

            var minDim = Math.Min(composeW, composeH);
            var pad = Math.Max(14, minDim * 0.06);
            var titleSize = Math.Max(13, minDim * 0.055);
            var labelSize = Math.Max(12, minDim * 0.050);
            var bigTempSize = Math.Max(28, minDim * 0.145);
            var subSize = Math.Max(12, minDim * 0.046);

            var topText = !string.IsNullOrWhiteSpace(options.CustomTitle)
                ? options.CustomTitle
                : (options.ShowClockOverlay ? DateTime.Now.ToString("HH:mm:ss") : string.Empty);

            if (!string.IsNullOrWhiteSpace(topText))
            {
                DrawCenteredText(dc, topText, titleSize, FontWeights.SemiBold, accent, composeW, pad);
            }

            var cards = new List<(string Label, string MainValue, string SubValue, Brush Accent)>();

            if (options.ShowCpuOverlay)
            {
                var tempStr = FormatTemp(telemetry.CpuTempC, options.UseFahrenheit);
                var loadStr = telemetry.CpuLoadPercent.HasValue ? $"LOAD {telemetry.CpuLoadPercent.Value:0}%" : telemetry.CpuName;
                cards.Add(("CPU", tempStr, loadStr, accent));
            }

            if (options.ShowGpuOverlay)
            {
                var tempStr = FormatTemp(telemetry.GpuTempC, options.UseFahrenheit);
                var loadStr = telemetry.GpuLoadPercent.HasValue ? $"LOAD {telemetry.GpuLoadPercent.Value:0}%" : telemetry.GpuName;
                cards.Add(("GPU", tempStr, loadStr, new SolidColorBrush(Color.FromRgb(52, 211, 153))));
            }

            if (cards.Count > 0)
            {
                var startY = string.IsNullOrWhiteSpace(topText) ? composeH * 0.14 : composeH * 0.20;
                var availH = composeH * (options.ShowRamOverlay ? 0.62 : 0.72);
                var cardH = Math.Max(48, (availH - (cards.Count - 1) * 12) / cards.Count);

                for (var i = 0; i < cards.Count; i++)
                {
                    var y = startY + i * (cardH + 12);
                    var rect = new Rect(pad, y, composeW - pad * 2, cardH);

                    dc.DrawRoundedRectangle(
                        new SolidColorBrush(Color.FromArgb(155, 17, 24, 39)),
                        new Pen(cards[i].Accent, Math.Max(2, minDim * 0.006)),
                        rect,
                        14,
                        14);

                    DrawText(dc, cards[i].Label, labelSize, FontWeights.Bold, cards[i].Accent, rect.Left + 16, rect.Top + 10);
                    DrawText(dc, cards[i].SubValue, subSize, FontWeights.Medium, new SolidColorBrush(Color.FromRgb(203, 213, 225)), rect.Left + 16, rect.Bottom - subSize - 12);

                    var valFt = CreateFormattedText(cards[i].MainValue, bigTempSize, FontWeights.Bold, Brushes.White);
                    dc.DrawText(valFt, new Point(rect.Right - valFt.Width - 18, rect.Top + (rect.Height - valFt.Height) / 2.0));
                }
            }

            if (options.ShowRamOverlay)
            {
                var ramStr = telemetry.RamUsedPercent.HasValue ? $"RAM {telemetry.RamUsedPercent.Value:0}%" : "RAM --%";
                DrawCenteredText(dc, ramStr, subSize, FontWeights.SemiBold, new SolidColorBrush(Color.FromRgb(148, 163, 184)), composeW, composeH - pad - subSize - 4);
            }
        }

        var composedBitmap = new RenderTargetBitmap(composeW, composeH, 96, 96, PixelFormats.Pbgra32);
        composedBitmap.Render(visual);
        composedBitmap.Freeze();

        BitmapSource wireBitmap = composedBitmap;
        if (rot is 90 or 180 or 270)
        {
            var rotated = new TransformedBitmap(composedBitmap, new RotateTransform(rot));
            rotated.Freeze();
            wireBitmap = rotated;
        }

        byte[] payload = options.UseRgb565
            ? EncodeRgb565(wireBitmap, wireW, wireH, options.BigEndianRgb565)
            : EncodeJpegWithCap(wireBitmap);

        return (composedBitmap, payload, wireW, wireH);
    }

    private static byte[] EncodeJpegWithCap(BitmapSource bitmap)
    {
        foreach (var quality in new[] { 86, 72, 58 })
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            if (ms.Length <= MaxWireJpegBytes || quality == 58)
            {
                return ms.ToArray();
            }
        }

        return [];
    }

    private static byte[] EncodeRgb565(BitmapSource source, int width, int height, bool bigEndian)
    {
        var bgraSource = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var stride = width * 4;
        var pixels = new byte[height * stride];
        bgraSource.CopyPixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);

        var output = new byte[width * height * 2];
        var dst = 0;

        for (var i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];

            ushort rgb565 = (ushort)(((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3));
            if (bigEndian)
            {
                output[dst++] = (byte)(rgb565 >> 8);
                output[dst++] = (byte)(rgb565 & 0xFF);
            }
            else
            {
                output[dst++] = (byte)(rgb565 & 0xFF);
                output[dst++] = (byte)(rgb565 >> 8);
            }
        }

        return output;
    }

    public static string FormatTemp(float? tempC, bool useFahrenheit)
    {
        if (!tempC.HasValue) return useFahrenheit ? "--°F" : "--°C";
        var val = useFahrenheit ? (tempC.Value * 9f / 5f) + 32f : tempC.Value;
        return useFahrenheit ? $"{val:0}°F" : $"{val:0}°C";
    }

    private static SolidColorBrush ParseBrush(string hex, Color fallback)
    {
        if (RgbLightingService.TryParseHexColor(hex, out var r, out var g, out var b))
        {
            return new SolidColorBrush(Color.FromRgb(r, g, b));
        }

        return new SolidColorBrush(fallback);
    }

    private static FormattedText CreateFormattedText(string text, double size, FontWeight weight, Brush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            1.0);
    }

    private static void DrawText(DrawingContext dc, string text, double size, FontWeight weight, Brush brush, double x, double y)
    {
        dc.DrawText(CreateFormattedText(text, size, weight, brush), new Point(x, y));
    }

    private static void DrawCenteredText(DrawingContext dc, string text, double size, FontWeight weight, Brush brush, double canvasW, double y)
    {
        var ft = CreateFormattedText(text, size, weight, brush);
        dc.DrawText(ft, new Point((canvasW - ft.Width) / 2.0, y));
    }
}
