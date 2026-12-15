using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Dark-mode post-operation QA & assurance popup shown after Backup, Restore, Combine,
/// and Integrity Verification runs. Displays exact verified file counts, any warnings/errors,
/// direct links to saved log files, and a 1-click "Copy for AI" troubleshooting prompt.
/// </summary>
public sealed class OperationReportWindow : Window
{
    private static readonly SolidColorBrush BgBrush = FreezeBrush(0x12, 0x15, 0x1C);
    private static readonly SolidColorBrush CardBrush = FreezeBrush(0x1D, 0x21, 0x2A);
    private static readonly SolidColorBrush ElevatedBrush = FreezeBrush(0x25, 0x2A, 0x36);
    private static readonly SolidColorBrush BorderBrushDef = FreezeBrush(0x33, 0x3A, 0x4B);
    private static readonly SolidColorBrush InputBgBrush = FreezeBrush(0x14, 0x18, 0x22);
    private static readonly SolidColorBrush PrimaryBrush = FreezeBrush(0x25, 0x63, 0xEB);
    private static readonly SolidColorBrush PrimaryBorderBrush = FreezeBrush(0x3B, 0x82, 0xF6);
    private static readonly SolidColorBrush TextPrimaryBrush = FreezeBrush(0xF3, 0xF4, 0xF6);
    private static readonly SolidColorBrush TextMutedBrush = FreezeBrush(0x9C, 0xA3, 0xAF);
    private static readonly SolidColorBrush AccentBrush = FreezeBrush(0x93, 0xC5, 0xFD);

    public OperationReportWindow(OperationReportData data)
    {
        Title = data.WindowTitle;
        Width = 680;
        MinWidth = 600;
        MaxHeight = 780;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        Background = BgBrush;
        Foreground = TextPrimaryBrush;

        var (accentHex, bannerBgHex, iconGlyph) = data.Outcome switch
        {
            OperationOutcomeKind.AllPassed => ("#34D399", "#132A24", "✓"),
            OperationOutcomeKind.PassedWithWarnings => ("#F59E0B", "#2B2214", "!"),
            _ => ("#F87171", "#2D181B", "✕")
        };

        var accentBrush = ParseBrush(accentHex);
        var bannerBgBrush = ParseBrush(bannerBgHex);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var body = new StackPanel();

        // 1. Outcome Banner Card
        var headerCard = new Border
        {
            Background = bannerBgBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12)
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconCircle = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(21),
            Background = BgBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(2),
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = iconGlyph,
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconCircle, 0);
        headerGrid.Children.Add(iconCircle);

        var headerTextStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var badgePill = new Border
        {
            Background = BgBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 5),
            Child = new TextBlock
            {
                Text = data.BadgeText,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = accentBrush
            }
        };
        headerTextStack.Children.Add(badgePill);
        headerTextStack.Children.Add(new TextBlock
        {
            Text = data.Headline,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        });
        headerTextStack.Children.Add(new TextBlock
        {
            Text = data.QaSummaryLine,
            FontSize = 12,
            Foreground = TextMutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetColumn(headerTextStack, 1);
        headerGrid.Children.Add(headerTextStack);
        headerCard.Child = headerGrid;
        body.Children.Add(headerCard);

        // 2. KPI Metrics Grid (3 columns)
        if (data.Metrics.Count > 0)
        {
            var metricsGrid = new UniformGrid
            {
                Columns = Math.Min(3, data.Metrics.Count),
                Margin = new Thickness(0, 0, 0, 10)
            };

            foreach (var metric in data.Metrics)
            {
                var tile = new Border
                {
                    Background = CardBrush,
                    BorderBrush = BorderBrushDef,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(3)
                };

                var tileStack = new StackPanel();
                tileStack.Children.Add(new TextBlock
                {
                    Text = metric.Label.ToUpperInvariant(),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextMutedBrush
                });
                tileStack.Children.Add(new TextBlock
                {
                    Text = metric.Value,
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = ParseBrush(metric.AccentHex),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
                tile.Child = tileStack;
                metricsGrid.Children.Add(tile);
            }

            body.Children.Add(metricsGrid);
        }

        // 3. QA Assurance Breakdown Card
        if (data.Highlights.Count > 0)
        {
            var qaCard = CreateCard("QA ASSURANCE CHECKLIST");
            var qaStack = (StackPanel)qaCard.Child;
            foreach (var line in data.Highlights)
            {
                qaStack.Children.Add(new TextBlock
                {
                    Text = $"• {line}",
                    FontSize = 12,
                    Foreground = TextPrimaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            body.Children.Add(qaCard);
        }

        // 4. Issues / Warnings + AI Troubleshooting Guidance Card
        if (data.Issues.Count > 0)
        {
            var issuesCard = new Border
            {
                Background = ParseBrush("#1E1A16"),
                BorderBrush = ParseBrush(data.Outcome == OperationOutcomeKind.Failed ? "#F87171" : "#F59E0B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var issuesStack = new StackPanel();
            issuesStack.Children.Add(new TextBlock
            {
                Text = $"WARNINGS & ERRORS ({data.Issues.Count:N0})",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = ParseBrush(data.Outcome == OperationOutcomeKind.Failed ? "#FCA5A5" : "#FDE68A"),
                Margin = new Thickness(0, 0, 0, 6)
            });

            var listText = string.Join(
                Environment.NewLine,
                data.Issues.Take(60).Select(i => $"[{i.SeverityLabel}] [{i.Stage}] {i.Message}"));
            if (data.Issues.Count > 60)
            {
                listText += $"{Environment.NewLine}... and {data.Issues.Count - 60:N0} more — open the full log file below.";
            }

            var issueBox = new TextBox
            {
                Text = listText,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 160,
                Background = InputBgBrush,
                Foreground = ParseBrush("#FDE68A"),
                BorderBrush = BorderBrushDef,
                BorderThickness = new Thickness(1),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                Padding = new Thickness(8)
            };
            issuesStack.Children.Add(issueBox);

            issuesStack.Children.Add(new TextBlock
            {
                Text = "Tip: Open the saved log file below to inspect full details, or click 'Copy for AI' and paste it into an AI assistant to diagnose and fix any errors quickly.",
                FontSize = 11.5,
                Foreground = TextMutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            });

            issuesCard.Child = issuesStack;
            body.Children.Add(issuesCard);
        }
        else
        {
            var tipBanner = new Border
            {
                Background = ParseBrush("#161E2E"),
                BorderBrush = ParseBrush("#2B3B58"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Child = new TextBlock
                {
                    Text = "Everything passed cleanly with 0 errors. A full audit report log was saved in the snapshot folder — if you ever run into issues later, open the log or click 'Copy for AI' to review it with an AI assistant.",
                    FontSize = 11.5,
                    Foreground = AccentBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            body.Children.Add(tipBanner);
        }

        // 5. Locations Card (Output Folder + Log File)
        if (!string.IsNullOrWhiteSpace(data.OutputDirectoryPath) || !string.IsNullOrWhiteSpace(data.LogFilePath))
        {
            var locCard = CreateCard("SAVED LOCATION & REPORT LOG");
            var locStack = (StackPanel)locCard.Child;

            if (!string.IsNullOrWhiteSpace(data.OutputDirectoryPath))
            {
                locStack.Children.Add(CreateReadOnlyPathRow("Folder:", data.OutputDirectoryPath));
            }
            if (!string.IsNullOrWhiteSpace(data.LogFilePath))
            {
                locStack.Children.Add(CreateReadOnlyPathRow("Log File:", data.LogFilePath));
            }

            body.Children.Add(locCard);
        }

        scroll.Content = body;
        Grid.SetRow(scroll, 0);
        root.Children.Add(scroll);

        // 6. Action Footer
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };

        var doneButton = CreateButton("Done", isPrimary: true);
        doneButton.IsDefault = true;
        doneButton.IsCancel = true;
        doneButton.MinWidth = 96;
        doneButton.Click += (_, _) => Close();
        DockPanel.SetDock(doneButton, Dock.Right);
        footer.Children.Add(doneButton);

        var leftActions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (!string.IsNullOrWhiteSpace(data.LogFilePath) && File.Exists(data.LogFilePath))
        {
            var openLogBtn = CreateButton("Open Log File");
            openLogBtn.Margin = new Thickness(0, 0, 8, 0);
            openLogBtn.Click += (_, _) => TryOpenShellPath(data.LogFilePath);
            leftActions.Children.Add(openLogBtn);
        }

        if (!string.IsNullOrWhiteSpace(data.OutputDirectoryPath) && Directory.Exists(data.OutputDirectoryPath))
        {
            var openFolderBtn = CreateButton("Open Folder");
            openFolderBtn.Margin = new Thickness(0, 0, 8, 0);
            openFolderBtn.Click += (_, _) => TryOpenShellPath(data.OutputDirectoryPath);
            leftActions.Children.Add(openFolderBtn);
        }

        var copyAiBtn = CreateButton("Copy for AI");
        copyAiBtn.ToolTip = "Copies the QA summary, error details, and log path so you can paste them into an AI assistant for instant help.";
        copyAiBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetDataObject(data.AiTroubleshootingPrompt, copy: true);
                copyAiBtn.Content = "Copied for AI ✓";
            }
            catch
            {
                copyAiBtn.Content = "Clipboard Busy";
            }
        };
        leftActions.Children.Add(copyAiBtn);

        footer.Children.Add(leftActions);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        Content = root;
    }

    private static Border CreateCard(string header)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = header,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextMutedBrush,
            Margin = new Thickness(0, 0, 0, 6)
        });

        return new Border
        {
            Background = CardBrush,
            BorderBrush = BorderBrushDef,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    private static Grid CreateReadOnlyPathRow(string label, string path)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var box = new TextBox
        {
            Text = path,
            IsReadOnly = true,
            Background = InputBgBrush,
            Foreground = AccentBrush,
            BorderBrush = BorderBrushDef,
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Padding = new Thickness(6, 4, 6, 4)
        };
        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(box, 1);
        grid.Children.Add(lbl);
        grid.Children.Add(box);
        return grid;
    }

    private static Button CreateButton(string text, bool isPrimary = false) => new()
    {
        Content = text,
        Background = isPrimary ? PrimaryBrush : ElevatedBrush,
        BorderBrush = isPrimary ? PrimaryBorderBrush : BorderBrushDef,
        BorderThickness = new Thickness(1),
        Foreground = TextPrimaryBrush,
        FontSize = 12,
        FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Medium,
        Padding = new Thickness(14, 7, 14, 7),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    private static void TryOpenShellPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch error
        }
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush ParseBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
