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
    bool ShowCpuOverlay,
    bool ShowGpuOverlay,
    bool ShowRamOverlay,
    bool ShowClockOverlay,
    string AccentHex,
    string CustomTitle);

/// <summary>
/// Renders crisp AIO watercooler LCD frames (static images, animated GIF frames, and live CPU/GPU temp overlays)
/// into both a WPF BitmapSource for live in-app preview and a JPEG byte[] for direct USB streaming.
/// </summary>
public static class AioLcdFrameRenderer
{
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

            var frozen = new WriteableBitmap(frame);
            frozen.Freeze();
            result.Add((frozen, delayMs));
        }

        return result;
    }

    public static (BitmapSource Preview, byte[] JpegBytes) RenderFrame(
        BitmapSource? backgroundFrame,
        HardwareTelemetrySnapshot telemetry,
        AioLcdRenderOptions options)
    {
        var w = Math.Clamp(options.Width, 128, 1600);
        var h = Math.Clamp(options.Height, 128, 1200);

        var accent = ParseBrush(options.AccentHex, Color.FromRgb(56, 189, 248));
        var visual = new DrawingVisual();

        using (var dc = visual.RenderOpen())
        {
            // Dark OLED-style background
            dc.DrawRectangle(
                new LinearGradientBrush(Color.FromRgb(10, 14, 24), Color.FromRgb(20, 27, 45), 90),
                null,
                new Rect(0, 0, w, h));

            // Optional background image / GIF frame (aspect-fill crop)
            if (backgroundFrame is not null)
            {
                var scale = Math.Max(w / backgroundFrame.Width, h / backgroundFrame.Height);
                var drawW = backgroundFrame.Width * scale;
                var drawH = backgroundFrame.Height * scale;
                var drawX = (w - drawW) / 2.0;
                var drawY = (h - drawH) / 2.0;

                dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
                dc.DrawImage(backgroundFrame, new Rect(drawX, drawY, drawW, drawH));
                dc.Pop();

                // Subtle dark vignette when telemetry overlays are enabled so text stays readable
                if (options.ShowCpuOverlay || options.ShowGpuOverlay || options.ShowRamOverlay || options.ShowClockOverlay)
                {
                    dc.DrawRectangle(
                        new LinearGradientBrush(
                            Color.FromArgb(145, 8, 10, 18),
                            Color.FromArgb(190, 8, 10, 18),
                            90),
                        null,
                        new Rect(0, 0, w, h));
                }
            }

            var pad = Math.Max(16, w * 0.06);
            var titleSize = Math.Max(14, w * 0.052);
            var labelSize = Math.Max(13, w * 0.048);
            var bigTempSize = Math.Max(34, w * 0.145);
            var subSize = Math.Max(13, w * 0.045);

            // Top bar: custom title or live clock
            var topText = !string.IsNullOrWhiteSpace(options.CustomTitle)
                ? options.CustomTitle
                : (options.ShowClockOverlay ? DateTime.Now.ToString("HH:mm:ss") : string.Empty);

            if (!string.IsNullOrWhiteSpace(topText))
            {
                DrawCenteredText(dc, topText, titleSize, FontWeights.SemiBold, accent, w, pad);
            }

            // Telemetry cards
            var cards = new List<(string Label, string MainValue, string SubValue, Brush Accent)>();

            if (options.ShowCpuOverlay)
            {
                var tempStr = telemetry.CpuTempC.HasValue ? $"{telemetry.CpuTempC.Value:0}°C" : "--°C";
                var loadStr = telemetry.CpuLoadPercent.HasValue ? $"LOAD {telemetry.CpuLoadPercent.Value:0}%" : telemetry.CpuName;
                cards.Add(("CPU", tempStr, loadStr, accent));
            }

            if (options.ShowGpuOverlay)
            {
                var tempStr = telemetry.GpuTempC.HasValue ? $"{telemetry.GpuTempC.Value:0}°C" : "--°C";
                var loadStr = telemetry.GpuLoadPercent.HasValue ? $"LOAD {telemetry.GpuLoadPercent.Value:0}%" : telemetry.GpuName;
                cards.Add(("GPU", tempStr, loadStr, new SolidColorBrush(Color.FromRgb(52, 211, 153))));
            }

            if (cards.Count > 0)
            {
                var startY = string.IsNullOrWhiteSpace(topText) ? h * 0.16 : h * 0.20;
                var availH = h * (options.ShowRamOverlay ? 0.62 : 0.72);
                var cardH = (availH - (cards.Count - 1) * 14) / cards.Count;

                for (var i = 0; i < cards.Count; i++)
                {
                    var y = startY + i * (cardH + 14);
                    var rect = new Rect(pad, y, w - pad * 2, cardH);

                    dc.DrawRoundedRectangle(
                        new SolidColorBrush(Color.FromArgb(150, 17, 24, 39)),
                        new Pen(cards[i].Accent, Math.Max(2, w * 0.006)),
                        rect,
                        16,
                        16);

                    DrawText(dc, cards[i].Label, labelSize, FontWeights.Bold, cards[i].Accent, rect.Left + 18, rect.Top + 12);
                    DrawText(dc, cards[i].SubValue, subSize, FontWeights.Medium, new SolidColorBrush(Color.FromRgb(203, 213, 225)), rect.Left + 18, rect.Bottom - subSize - 16);

                    var valFt = CreateFormattedText(cards[i].MainValue, bigTempSize, FontWeights.Bold, Brushes.White);
                    dc.DrawText(valFt, new Point(rect.Right - valFt.Width - 20, rect.Top + (rect.Height - valFt.Height) / 2.0));
                }
            }

            if (options.ShowRamOverlay)
            {
                var ramStr = telemetry.RamUsedPercent.HasValue ? $"RAM {telemetry.RamUsedPercent.Value:0}%" : "RAM --%";
                DrawCenteredText(dc, ramStr, subSize, FontWeights.SemiBold, new SolidColorBrush(Color.FromRgb(148, 163, 184)), w, h - pad - subSize - 4);
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        BitmapSource finalBitmap = rtb;
        if (options.RotationDegrees is 90 or 180 or 270)
        {
            finalBitmap = new TransformedBitmap(rtb, new RotateTransform(options.RotationDegrees));
        }

        finalBitmap.Freeze();

        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(finalBitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);

        return (finalBitmap, ms.ToArray());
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
