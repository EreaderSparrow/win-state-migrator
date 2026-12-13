using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Reusable dark-mode color swatch chip with an on-demand circular HSV color wheel,
/// live brightness/intensity slider, editable hex input, and 8 quick basic color dots.
/// </summary>
public partial class ColorPickerChip : UserControl
{
    private const int WheelPixelSize = 164;
    private const double WheelCenter = 82.0;
    private const double WheelRadius = 80.0;

    private static readonly BitmapSource CachedWheelBitmap = CreateCachedWheelBitmap();

    private static readonly (string Name, string Hex)[] QuickBasicColors =
    [
        ("White", "#FFFFFF"),
        ("Black", "#000000"),
        ("Cyan", "#22D3EE"),
        ("Blue", "#3B82F6"),
        ("Emerald", "#10B981"),
        ("Amber", "#F59E0B"),
        ("Red", "#EF4444"),
        ("Purple", "#A855F7")
    ];

    public static readonly DependencyProperty HexColorProperty = DependencyProperty.Register(
        nameof(HexColor),
        typeof(string),
        typeof(ColorPickerChip),
        new FrameworkPropertyMetadata(
            "#FFFFFF",
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnHexColorChanged));

    public static readonly DependencyProperty ChipSizeProperty = DependencyProperty.Register(
        nameof(ChipSize),
        typeof(double),
        typeof(ColorPickerChip),
        new PropertyMetadata(24.0));

    private static readonly DependencyPropertyKey ChipBrushPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ChipBrush),
        typeof(Brush),
        typeof(ColorPickerChip),
        new PropertyMetadata(CreateFrozenBrush(Color.FromRgb(255, 255, 255))));

    public static readonly DependencyProperty ChipBrushProperty = ChipBrushPropertyKey.DependencyProperty;

    private double _hue = 0.0;
    private double _saturation = 0.0;
    private double _value = 1.0;
    private byte _alpha = 255;
    private bool _preserveAlphaFormat;
    private bool _isSyncing;
    private bool _isDraggingWheel;

    public ColorPickerChip()
    {
        InitializeComponent();
        WheelImage.Source = CachedWheelBitmap;
        BuildQuickBasicDots();
        SyncStateFromHex(HexColor, updateHexBox: true);
    }

    public string HexColor
    {
        get => (string)GetValue(HexColorProperty);
        set => SetValue(HexColorProperty, value);
    }

    public double ChipSize
    {
        get => (double)GetValue(ChipSizeProperty);
        set => SetValue(ChipSizeProperty, value);
    }

    public Brush ChipBrush
    {
        get => (Brush)GetValue(ChipBrushProperty);
        private set => SetValue(ChipBrushPropertyKey, value);
    }

    private static void OnHexColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ColorPickerChip chip && !chip._isSyncing)
        {
            chip.SyncStateFromHex(e.NewValue as string, updateHexBox: true);
        }
    }

    private void PickerPopup_Opened(object? sender, EventArgs e)
    {
        SyncStateFromHex(HexColor, updateHexBox: true);
    }

    private void BuildQuickBasicDots()
    {
        QuickDotsPanel.Children.Clear();
        foreach (var (name, hex) in QuickBasicColors)
        {
            AioLcdPixelPipeline.TryParseHexColor(hex, out byte a, out byte r, out byte g, out byte b);
            var dotBrush = CreateFrozenBrush(Color.FromArgb(a, r, g, b));

            var btn = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = $"{name} ({hex})",
                Tag = hex,
                Focusable = false,
                Background = dotBrush,
                BorderBrush = CreateFrozenBrush(Color.FromRgb(100, 116, 139)),
                BorderThickness = new Thickness(1)
            };

            var template = new ControlTemplate(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
            borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            template.VisualTree = borderFactory;
            btn.Template = template;

            btn.Click += QuickDot_Click;
            QuickDotsPanel.Children.Add(btn);
        }
    }

    private void QuickDot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string dotHex)
        {
            return;
        }

        if (AioLcdPixelPipeline.TryParseHexColor(dotHex, out _, out byte r, out byte g, out byte b))
        {
            RgbToHsv(r, g, b, out double h, out double s, out double v);
            if (s > 1e-4)
            {
                _hue = h;
            }
            _saturation = s;
            _value = v;
            ApplyHsvToBoundHex(updateHexBox: true);
        }
    }

    private void WheelCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingWheel = true;
        WheelCanvas.CaptureMouse();
        UpdateHueSaturationFromPoint(e.GetPosition(WheelCanvas));
        e.Handled = true;
    }

    private void WheelCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingWheel && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateHueSaturationFromPoint(e.GetPosition(WheelCanvas));
        }
    }

    private void WheelCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingWheel)
        {
            _isDraggingWheel = false;
            if (WheelCanvas.IsMouseCaptured)
            {
                WheelCanvas.ReleaseMouseCapture();
            }
            e.Handled = true;
        }
    }

    private void WheelCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDraggingWheel = false;
    }

    private void UpdateHueSaturationFromPoint(Point point)
    {
        double dx = point.X - WheelCenter;
        double dy = point.Y - WheelCenter;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        _saturation = Math.Clamp(dist / WheelRadius, 0.0, 1.0);
        if (dist > 1e-4)
        {
            _hue = (Math.Atan2(dy, dx) * (180.0 / Math.PI) + 360.0) % 360.0;
        }

        // If color was pure black before dragging wheel, lift intensity automatically so picked hue is visible
        if (_value <= 0.01)
        {
            _value = 1.0;
        }

        ApplyHsvToBoundHex(updateHexBox: true);
    }

    private void IntensitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncing)
        {
            return;
        }

        _value = Math.Clamp(e.NewValue, 0.0, 1.0);
        ApplyHsvToBoundHex(updateHexBox: true);
    }

    private void HexInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing)
        {
            return;
        }

        string text = HexInputBox.Text?.Trim() ?? string.Empty;
        if (IsExactHexLength(text) &&
            AioLcdPixelPipeline.TryParseHexColor(text, out byte a, out byte r, out byte g, out byte b))
        {
            string normalized = text.TrimStart('#');
            _preserveAlphaFormat = normalized.Length == 8;
            _alpha = _preserveAlphaFormat ? a : (byte)255;

            RgbToHsv(r, g, b, out double h, out double s, out double v);
            if (s > 1e-4)
            {
                _hue = h;
            }
            _saturation = s;
            _value = v;

            _isSyncing = true;
            try
            {
                string formatted = FormatHex(_alpha, r, g, b, _preserveAlphaFormat);
                HexColor = formatted;
                ChipBrush = CreateFrozenBrush(Color.FromArgb(_alpha, r, g, b));
                UpdatePickerVisuals();
            }
            finally
            {
                _isSyncing = false;
            }
        }
    }

    private void HexInputBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SyncStateFromHex(HexColor, updateHexBox: true);
    }

    private void HexInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SyncStateFromHex(HexColor, updateHexBox: true);
            e.Handled = true;
        }
    }

    private void ApplyHsvToBoundHex(bool updateHexBox)
    {
        var (r, g, b) = RgbLightingService.HsvToRgb(_hue, _saturation, _value);
        string hex = FormatHex(_alpha, r, g, b, _preserveAlphaFormat);

        _isSyncing = true;
        try
        {
            HexColor = hex;
            ChipBrush = CreateFrozenBrush(Color.FromArgb(_alpha, r, g, b));
            UpdatePickerVisuals();
            if (updateHexBox && !string.Equals(HexInputBox.Text, hex, StringComparison.OrdinalIgnoreCase))
            {
                HexInputBox.Text = hex;
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void SyncStateFromHex(string? hex, bool updateHexBox)
    {
        string clean = (hex ?? string.Empty).Trim();
        string bare = clean.TrimStart('#');
        bool isEightDigit = bare.Length == 8;

        if (!AioLcdPixelPipeline.TryParseHexColor(clean, out byte a, out byte r, out byte g, out byte b, defaultAlpha: 255, fallbackR: 255, fallbackG: 255, fallbackB: 255))
        {
            a = 255;
            r = 255;
            g = 255;
            b = 255;
            isEightDigit = false;
        }

        _isSyncing = true;
        try
        {
            _preserveAlphaFormat = isEightDigit;
            _alpha = isEightDigit ? a : (byte)255;

            RgbToHsv(r, g, b, out double h, out double s, out double v);
            if (s > 1e-4)
            {
                _hue = h;
            }
            _saturation = s;
            _value = v;

            ChipBrush = CreateFrozenBrush(Color.FromArgb(_alpha, r, g, b));
            UpdatePickerVisuals();

            if (updateHexBox)
            {
                string formatted = FormatHex(_alpha, r, g, b, _preserveAlphaFormat);
                if (!string.Equals(HexInputBox.Text, formatted, StringComparison.OrdinalIgnoreCase))
                {
                    HexInputBox.Text = formatted;
                }
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void UpdatePickerVisuals()
    {
        double rad = _hue * (Math.PI / 180.0);
        double dist = Math.Clamp(_saturation, 0.0, 1.0) * WheelRadius;
        double cx = WheelCenter + Math.Cos(rad) * dist;
        double cy = WheelCenter + Math.Sin(rad) * dist;

        Canvas.SetLeft(WheelIndicator, cx - 6.0);
        Canvas.SetTop(WheelIndicator, cy - 6.0);

        IntensitySlider.Value = Math.Clamp(_value, 0.0, 1.0);
        IntensityPercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(_value * 100.0)}%");

        var (fullR, fullG, fullB) = RgbLightingService.HsvToRgb(_hue, _saturation, 1.0);
        var grad = new LinearGradientBrush(
            Color.FromRgb(0, 0, 0),
            Color.FromRgb(fullR, fullG, fullB),
            new Point(0, 0.5),
            new Point(1, 0.5));
        grad.Freeze();
        IntensityTrackBorder.Background = grad;
    }

    private static bool IsExactHexLength(string text)
    {
        var bare = text.Trim().TrimStart('#');
        return bare.Length is 6 or 8;
    }

    private static string FormatHex(byte alpha, byte r, byte g, byte b, bool eightDigit) =>
        eightDigit || alpha < 255
            ? $"#{alpha:X2}{r:X2}{g:X2}{b:X2}"
            : $"#{r:X2}{g:X2}{b:X2}";

    private static void RgbToHsv(byte r, byte g, byte b, out double hue, out double sat, out double val)
    {
        double rf = r / 255.0;
        double gf = g / 255.0;
        double bf = b / 255.0;

        double max = Math.Max(rf, Math.Max(gf, bf));
        double min = Math.Min(rf, Math.Min(gf, bf));
        double delta = max - min;

        val = max;
        sat = max <= 1e-8 ? 0.0 : delta / max;

        if (delta <= 1e-8)
        {
            hue = 0.0;
            return;
        }

        double h;
        if (Math.Abs(max - rf) < 1e-8)
        {
            h = (gf - bf) / delta + (gf < bf ? 6.0 : 0.0);
        }
        else if (Math.Abs(max - gf) < 1e-8)
        {
            h = (bf - rf) / delta + 2.0;
        }
        else
        {
            h = (rf - gf) / delta + 4.0;
        }

        hue = (h * 60.0) % 360.0;
        if (hue < 0.0) hue += 360.0;
    }

    private static BitmapSource CreateCachedWheelBitmap()
    {
        int stride = WheelPixelSize * 4;
        var pixels = new byte[WheelPixelSize * stride];

        for (int y = 0; y < WheelPixelSize; y++)
        {
            double dy = (y + 0.5) - WheelCenter;
            int rowOffset = y * stride;

            for (int x = 0; x < WheelPixelSize; x++)
            {
                double dx = (x + 0.5) - WheelCenter;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > WheelRadius + 1.0)
                {
                    continue;
                }

                double sat = Math.Clamp(dist / WheelRadius, 0.0, 1.0);
                double hue = (Math.Atan2(dy, dx) * (180.0 / Math.PI) + 360.0) % 360.0;
                var (r, g, b) = RgbLightingService.HsvToRgb(hue, sat, 1.0);

                byte alpha = dist <= WheelRadius
                    ? (byte)255
                    : (byte)Math.Clamp((int)Math.Round((WheelRadius + 1.0 - dist) * 255.0), 0, 255);

                int idx = rowOffset + x * 4;
                pixels[idx] = b;
                pixels[idx + 1] = g;
                pixels[idx + 2] = r;
                pixels[idx + 3] = alpha;
            }
        }

        var bmp = BitmapSource.Create(
            WheelPixelSize,
            WheelPixelSize,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        bmp.Freeze();
        return bmp;
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
