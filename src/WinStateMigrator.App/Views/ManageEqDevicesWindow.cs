using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.App.Views;

/// <summary>
/// 100% Built-In Native WPF EQ Device Manager replacing external Equalizer APO DeviceSelector.exe.
/// Allows toggling WAOM's self-contained Child-APO v2 DSP hook on any Speaker/Headphone or Microphone.
/// </summary>
public sealed class ManageEqDevicesWindow : Window
{
    private sealed class EndpointToggleRow
    {
        public required AudioEndpointInfo Endpoint { get; init; }
        public required CheckBox CheckBox { get; init; }
        public bool WasInitiallyHooked => Endpoint.IsApoHooked;
    }

    private readonly List<EndpointToggleRow> _speakerRows = [];
    private readonly List<EndpointToggleRow> _micRows = [];

    public ManageEqDevicesWindow(
        IReadOnlyList<AudioEndpointInfo> speakers,
        IReadOnlyList<AudioEndpointInfo> microphones,
        string? preselectSpeakerGuid = null)
    {
        Title = "WAOM Built-In EQ Device Manager";
        Width = 600;
        Height = 520;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;

        var bgBrush = FreezeBrush(0x12, 0x15, 0x1C);
        var cardBrush = FreezeBrush(0x1A, 0x1F, 0x2B);
        var rowBrush = FreezeBrush(0x14, 0x18, 0x22);
        var elevatedBrush = FreezeBrush(0x25, 0x2C, 0x3B);
        var borderBrush = FreezeBrush(0x2D, 0x34, 0x44);
        var primaryBrush = FreezeBrush(0x25, 0x63, 0xEB);
        var primaryBorderBrush = FreezeBrush(0x60, 0xA5, 0xFA);
        var textPrimaryBrush = FreezeBrush(0xF9, 0xFA, 0xFB);
        var textMutedBrush = FreezeBrush(0x9C, 0xA3, 0xAF);
        var badgeGreenBg = FreezeBrush(0x11, 0x2E, 0x25);
        var badgeGreenBd = FreezeBrush(0x10, 0xB9, 0x81);
        var badgeGreenFg = FreezeBrush(0x6E, 0xE7, 0xB7);
        var badgeGrayBg = FreezeBrush(0x1F, 0x26, 0x35);
        var badgeGrayBd = FreezeBrush(0x37, 0x41, 0x51);
        var badgeGrayFg = FreezeBrush(0x9C, 0xA3, 0xAF);

        Background = bgBrush;
        Foreground = textPrimaryBrush;

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header banner
        var headerStack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        headerStack.Children.Add(new TextBlock
        {
            Text = "Built-In Native Audio DSP Engine (Zero External Apps Required)",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = textPrimaryBrush
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = "Tick any Speaker/Headphone (or Microphone for 24/7 hardware-level Studio EQ) to activate WAOM's built-in DSP hook. Vendor audio effects (Razer, Alienware, Realtek, USB DACs) stay safely chained.",
            FontSize = 11.5,
            Foreground = textMutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetRow(headerStack, 0);
        root.Children.Add(headerStack);

        // Scrollable Speakers + Microphones lists
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var contentStack = new StackPanel();

        // 1. Speakers & Headphones Card
        var spkCard = new Border
        {
            Background = cardBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var spkStack = new StackPanel();
        spkStack.Children.Add(new TextBlock
        {
            Text = "🔊 Speakers & Headphones (10-Band Output EQ)",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = textPrimaryBrush,
            Margin = new Thickness(0, 0, 0, 8)
        });

        if (speakers.Count == 0)
        {
            spkStack.Children.Add(new TextBlock
            {
                Text = "No active speaker or headphone endpoints detected.",
                FontSize = 12,
                Foreground = textMutedBrush
            });
        }
        else
        {
            foreach (var spk in speakers)
            {
                bool shouldCheck = spk.IsApoHooked ||
                                   (!string.IsNullOrWhiteSpace(preselectSpeakerGuid) &&
                                    spk.EndpointGuid.Equals(preselectSpeakerGuid, StringComparison.OrdinalIgnoreCase));

                var (rowBorder, chk) = CreateDeviceRow(
                    spk,
                    shouldCheck,
                    rowBrush,
                    borderBrush,
                    textPrimaryBrush,
                    badgeGreenBg,
                    badgeGreenBd,
                    badgeGreenFg,
                    badgeGrayBg,
                    badgeGrayBd,
                    badgeGrayFg);

                _speakerRows.Add(new EndpointToggleRow { Endpoint = spk, CheckBox = chk });
                spkStack.Children.Add(rowBorder);
            }
        }

        spkCard.Child = spkStack;
        contentStack.Children.Add(spkCard);

        // 2. Microphones Card
        var micCard = new Border
        {
            Background = cardBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12)
        };
        var micStack = new StackPanel();
        micStack.Children.Add(new TextBlock
        {
            Text = "🎙️ Microphones (Optional 24/7 Hardware Studio EQ)",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = textPrimaryBrush,
            Margin = new Thickness(0, 0, 0, 3)
        });
        micStack.Children.Add(new TextBlock
        {
            Text = "Note: Discord Voice Changer & Local AI Voices work automatically without hooking here. Tick a mic below only if you also want always-on Studio Mic EQ across all apps even when WAOM is closed.",
            FontSize = 11,
            Foreground = textMutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        if (microphones.Count == 0)
        {
            micStack.Children.Add(new TextBlock
            {
                Text = "No active physical microphone endpoints detected.",
                FontSize = 12,
                Foreground = textMutedBrush
            });
        }
        else
        {
            foreach (var mic in microphones)
            {
                var (rowBorder, chk) = CreateDeviceRow(
                    mic,
                    mic.IsApoHooked,
                    rowBrush,
                    borderBrush,
                    textPrimaryBrush,
                    badgeGreenBg,
                    badgeGreenBd,
                    badgeGreenFg,
                    badgeGrayBg,
                    badgeGrayBd,
                    badgeGrayFg);

                _micRows.Add(new EndpointToggleRow { Endpoint = mic, CheckBox = chk });
                micStack.Children.Add(rowBorder);
            }
        }

        micCard.Child = micStack;
        contentStack.Children.Add(micCard);

        scroll.Content = contentStack;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // Footer buttons
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };

        var leftActions = new StackPanel { Orientation = Orientation.Horizontal };
        var selectAllSpkBtn = new Button
        {
            Content = "Select All Speakers",
            Background = elevatedBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(11, 6, 11, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        selectAllSpkBtn.Click += (_, _) =>
        {
            foreach (var r in _speakerRows) r.CheckBox.IsChecked = true;
        };

        var uncheckAllBtn = new Button
        {
            Content = "Uncheck All (Stock)",
            Background = elevatedBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(11, 6, 11, 6)
        };
        uncheckAllBtn.Click += (_, _) =>
        {
            foreach (var r in _speakerRows) r.CheckBox.IsChecked = false;
            foreach (var r in _micRows) r.CheckBox.IsChecked = false;
        };

        leftActions.Children.Add(selectAllSpkBtn);
        leftActions.Children.Add(uncheckAllBtn);
        DockPanel.SetDock(leftActions, Dock.Left);
        footer.Children.Add(leftActions);

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Background = elevatedBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };

        var applyBtn = new Button
        {
            Content = "Apply Native EQ Hooks",
            IsDefault = true,
            Background = primaryBrush,
            Foreground = Brushes.White,
            BorderBrush = primaryBorderBrush,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(16, 6, 16, 6)
        };
        applyBtn.Click += (_, _) =>
        {
            DialogResult = true;
            Close();
        };

        rightActions.Children.Add(cancelBtn);
        rightActions.Children.Add(applyBtn);
        DockPanel.SetDock(rightActions, Dock.Right);
        footer.Children.Add(rightActions);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }

    public IReadOnlyList<AudioEndpointInfo> EndpointsToHook =>
        _speakerRows.Concat(_micRows)
            .Where(r => r.CheckBox.IsChecked == true)
            .Select(r => r.Endpoint)
            .ToList();

    public IReadOnlyList<AudioEndpointInfo> EndpointsToUnhook =>
        _speakerRows.Concat(_micRows)
            .Where(r => r.WasInitiallyHooked && r.CheckBox.IsChecked != true)
            .Select(r => r.Endpoint)
            .ToList();

    private static (Border RowBorder, CheckBox CheckBox) CreateDeviceRow(
        AudioEndpointInfo endpoint,
        bool isChecked,
        Brush rowBg,
        Brush borderBrush,
        Brush textPrimary,
        Brush greenBg,
        Brush greenBd,
        Brush greenFg,
        Brush grayBg,
        Brush grayBd,
        Brush grayFg)
    {
        var bd = new Border
        {
            Background = rowBg,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };

        var dock = new DockPanel();

        var badge = new Border
        {
            Background = endpoint.IsApoHooked ? greenBg : grayBg,
            BorderBrush = endpoint.IsApoHooked ? greenBd : grayBd,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = endpoint.IsApoHooked ? "✓ Hooked" : "Stock Driver",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = endpoint.IsApoHooked ? greenFg : grayFg
            }
        };
        DockPanel.SetDock(badge, Dock.Right);
        dock.Children.Add(badge);

        var chk = new CheckBox
        {
            Content = endpoint.DisplayLabel,
            IsChecked = isChecked,
            Foreground = textPrimary,
            FontSize = 12.5,
            FontWeight = endpoint.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        dock.Children.Add(chk);

        bd.Child = dock;
        return (bd, chk);
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
