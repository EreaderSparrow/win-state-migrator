using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.App.ViewModels;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Dark-mode Live Progress &amp; Post-Operation QA Report window.
/// Opens immediately when a Backup, Restore, Combine, or Verification starts so the user sees
/// live progress, throughput, elapsed time, and milestones — then seamlessly transitions in-place
/// into the full SHA-256 QA Assurance Report with log links and a 1-click "Copy for AI" helper.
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
    private static readonly SolidColorBrush DangerBgBrush = FreezeBrush(0x3B, 0x1D, 0x24);
    private static readonly SolidColorBrush DangerBorderBrush = FreezeBrush(0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush DangerTextBrush = FreezeBrush(0xFC, 0xA5, 0xA5);
    private static readonly SolidColorBrush TextPrimaryBrush = FreezeBrush(0xF3, 0xF4, 0xF6);
    private static readonly SolidColorBrush TextMutedBrush = FreezeBrush(0x9C, 0xA3, 0xAF);
    private static readonly SolidColorBrush AccentBrush = FreezeBrush(0x93, 0xC5, 0xFD);

    private readonly Action? _onCancelRequested;
    private readonly Stopwatch _elapsedStopwatch = Stopwatch.StartNew();
    private readonly DispatcherTimer _elapsedTimer;
    private readonly List<string> _liveFeedLines = [];

    private bool _isLiveRunning;
    private long _lastProgressTickMs;
    private long _lastFeedFlushMs;
    private bool _feedDirty;

    // Live UI controls (nullable when created directly in final report mode)
    private TextBlock? _livePhaseText;
    private TextBlock? _liveCurrentItemText;
    private ProgressBar? _liveProgressBar;
    private TextBlock? _livePercentText;
    private TextBlock? _liveFilesTileValue;
    private TextBlock? _liveSpeedTileValue;
    private TextBlock? _liveDataTileValue;
    private TextBlock? _liveElapsedTileValue;
    private TextBlock? _liveVssTileValue;
    private TextBlock? _liveSkippedTileValue;
    private TextBox? _liveFeedBox;
    private Button? _cancelBtn;

    /// <summary>
    /// Creates the window directly in Live Progress mode (for Backup / Restore / Combine / Verify).
    /// </summary>
    public OperationReportWindow(string operationTitle, string initialSubtitle, Action onCancelRequested)
    {
        _onCancelRequested = onCancelRequested;
        _isLiveRunning = true;

        ConfigureWindowChrome($"WAOM — {operationTitle}");

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_liveElapsedTileValue is not null)
            {
                _liveElapsedTileValue.Text = FormatClock(_elapsedStopwatch.Elapsed);
            }
            if (_feedDirty)
            {
                FlushLiveFeed();
            }
        };
        _elapsedTimer.Start();

        Closing += (_, e) =>
        {
            if (_isLiveRunning)
            {
                // Closing the popup while running hides it to background instead of killing the backup!
                e.Cancel = true;
                Hide();
            }
        };

        Closed += (_, _) => _elapsedTimer.Stop();

        BuildLiveProgressContent(operationTitle, initialSubtitle);
    }

    /// <summary>
    /// Creates the window directly in Final QA Report mode.
    /// </summary>
    public OperationReportWindow(OperationReportData data)
    {
        _isLiveRunning = false;
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        ConfigureWindowChrome(data.WindowTitle);
        BuildFinalReportContent(data);
    }

    public void UpdateLiveStage(string phase, string detail)
    {
        if (!_isLiveRunning) return;

        if (_livePhaseText is not null && !string.IsNullOrWhiteSpace(phase))
        {
            _livePhaseText.Text = phase;
        }
        if (_liveCurrentItemText is not null && !string.IsNullOrWhiteSpace(detail))
        {
            _liveCurrentItemText.Text = detail;
        }
    }

    public void UpdateLiveProgress(OperationProgress progress)
    {
        if (!_isLiveRunning) return;

        var nowMs = _elapsedStopwatch.ElapsedMilliseconds;
        var isImportant = progress.LatestLog is not null ||
                          (progress.TotalFiles > 0 && progress.ProcessedFiles >= progress.TotalFiles);

        // Throttle rapid UI repaints (~15 fps) so 75,000+ file loops stay silky smooth
        if (!isImportant && nowMs - _lastProgressTickMs < 65)
        {
            return;
        }
        _lastProgressTickMs = nowMs;

        if (_livePhaseText is not null && !string.IsNullOrWhiteSpace(progress.Phase))
        {
            _livePhaseText.Text = progress.Phase;
        }
        if (_liveCurrentItemText is not null && !string.IsNullOrWhiteSpace(progress.CurrentItem))
        {
            _liveCurrentItemText.Text = progress.CurrentItem;
        }

        if (_liveProgressBar is not null)
        {
            if (progress.TotalFiles <= 0)
            {
                _liveProgressBar.IsIndeterminate = true;
                if (_livePercentText is not null) _livePercentText.Text = "Working...";
            }
            else
            {
                _liveProgressBar.IsIndeterminate = false;
                var pct = Math.Clamp((progress.ProcessedFiles * 100.0) / progress.TotalFiles, 0, 100);
                _liveProgressBar.Value = pct;
                if (_livePercentText is not null) _livePercentText.Text = $"{pct:F0}%";
            }
        }

        if (_liveFilesTileValue is not null)
        {
            _liveFilesTileValue.Text = progress.TotalFiles > 0
                ? $"{progress.ProcessedFiles:N0} / {progress.TotalFiles:N0}"
                : $"{progress.ProcessedFiles:N0}";
        }

        if (_liveSpeedTileValue is not null)
        {
            _liveSpeedTileValue.Text = $"{progress.ThroughputMegabytesPerSec:F1} MB/s";
        }

        if (_liveDataTileValue is not null)
        {
            _liveDataTileValue.Text = progress.TotalBytes > 0
                ? $"{ByteSizeFormatter.Format(progress.ProcessedBytes)} / {ByteSizeFormatter.Format(progress.TotalBytes)}"
                : ByteSizeFormatter.Format(progress.ProcessedBytes);
        }

        if (_liveElapsedTileValue is not null)
        {
            _liveElapsedTileValue.Text = FormatClock(_elapsedStopwatch.Elapsed);
        }

        if (_liveVssTileValue is not null)
        {
            _liveVssTileValue.Text = $"{progress.VssFilesRead:N0} recovered";
        }

        if (_liveSkippedTileValue is not null)
        {
            _liveSkippedTileValue.Text = $"{progress.SkippedLockedFiles:N0} skipped";
            _liveSkippedTileValue.Foreground = ParseBrush(progress.SkippedLockedFiles > 0 ? "#FBBF24" : "#34D399");
        }
    }

    public void AppendLiveLog(AuditLogEntry entry)
    {
        if (!_isLiveRunning || _liveFeedBox is null) return;

        var line = $"[{entry.Timestamp.ToLocalTime():HH:mm:ss}] [{entry.Stage}] {entry.Message}";
        _liveFeedLines.Add(line);
        if (_liveFeedLines.Count > 120)
        {
            _liveFeedLines.RemoveAt(0);
        }

        _feedDirty = true;
        var nowMs = _elapsedStopwatch.ElapsedMilliseconds;
        if (nowMs - _lastFeedFlushMs >= 150)
        {
            FlushLiveFeed();
        }
    }

    private void FlushLiveFeed()
    {
        if (_liveFeedBox is null || !_feedDirty) return;
        _feedDirty = false;
        _lastFeedFlushMs = _elapsedStopwatch.ElapsedMilliseconds;
        _liveFeedBox.Text = string.Join(Environment.NewLine, _liveFeedLines);
        _liveFeedBox.ScrollToEnd();
    }

    public void TransitionToFinalReport(OperationReportData data)
    {
        _isLiveRunning = false;
        _elapsedTimer.Stop();
        _elapsedStopwatch.Stop();

        Title = data.WindowTitle;
        BuildFinalReportContent(data);
        RevealAndFocus();
    }

    public void TransitionToCancelledOrError(string operationTitle, string detailMessage, bool isCancelled)
    {
        var elapsed = _elapsedStopwatch.Elapsed;
        var outcome = isCancelled ? OperationOutcomeKind.PassedWithWarnings : OperationOutcomeKind.Failed;
        var badge = isCancelled ? "CANCELLED" : "OPERATION FAILED";
        var headline = isCancelled
            ? $"{operationTitle} was cancelled before completion."
            : $"{operationTitle} encountered an error and could not finish.";

        var issues = new List<OperationReportIssue>
        {
            new(isCancelled ? "WARN" : "ERROR", isCancelled ? "Cancelled" : "Error", detailMessage, null)
        };

        var metrics = new List<OperationReportMetric>
        {
            new("Status", isCancelled ? "Cancelled by user" : "Failed", isCancelled ? "#FBBF24" : "#F87171"),
            new("Elapsed Time", FormatClock(elapsed), "#60A5FA")
        };

        var sb = new StringBuilder();
        sb.AppendLine($"I ran '{operationTitle}' in WAOM (WinState Migrator) and it {(isCancelled ? "was cancelled" : "failed")}:");
        sb.AppendLine($"- Detail: {detailMessage}");
        sb.AppendLine($"- Elapsed: {FormatClock(elapsed)}");
        if (_liveFeedLines.Count > 0)
        {
            sb.AppendLine("- Recent activity log:");
            foreach (var l in _liveFeedLines.TakeLast(15))
            {
                sb.AppendLine($"  {l}");
            }
        }
        sb.AppendLine("Can you help explain what happened and how to resolve it?");

        var data = new OperationReportData(
            WindowTitle: $"{operationTitle} — {(isCancelled ? "Cancelled" : "Error Report")}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: detailMessage,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: isCancelled
                ? ["You can safely re-run this operation at any time — previously completed files can be reused incrementally."]
                : ["Inspect the error message below or click 'Copy for AI' to troubleshoot with an AI assistant."],
            Issues: issues,
            OutputDirectoryPath: null,
            LogFilePath: null,
            AiTroubleshootingPrompt: sb.ToString().TrimEnd());

        TransitionToFinalReport(data);
    }

    private void ConfigureWindowChrome(string title)
    {
        Title = title;
        Width = 680;
        MinWidth = 600;
        MaxHeight = 790;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        Background = BgBrush;
        Foreground = TextPrimaryBrush;
    }

    private void RevealAndFocus()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Focus();
    }

    private void BuildLiveProgressContent(string operationTitle, string initialSubtitle)
    {
        var accentBrush = ParseBrush("#60A5FA");
        var bannerBgBrush = ParseBrush("#162136");

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var body = new StackPanel();

        // 1. Live Running Banner
        var headerCard = new Border
        {
            Background = bannerBgBrush,
            BorderBrush = PrimaryBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12)
        };

        var headerStack = new StackPanel();
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _livePercentText = new TextBlock
        {
            Text = "Working...",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(_livePercentText, Dock.Right);
        topRow.Children.Add(_livePercentText);

        var badgePill = new Border
        {
            Background = BgBrush,
            BorderBrush = PrimaryBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = "LIVE PROGRESS • RUNNING",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = accentBrush
            }
        };
        topRow.Children.Add(badgePill);
        headerStack.Children.Add(topRow);

        headerStack.Children.Add(new TextBlock
        {
            Text = operationTitle,
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        });

        _livePhaseText = new TextBlock
        {
            Text = initialSubtitle,
            FontSize = 12,
            Foreground = AccentBrush,
            Margin = new Thickness(0, 4, 0, 8),
            TextWrapping = TextWrapping.Wrap
        };
        headerStack.Children.Add(_livePhaseText);

        _liveProgressBar = new ProgressBar
        {
            Height = 10,
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            Background = InputBgBrush,
            Foreground = PrimaryBorderBrush,
            BorderThickness = new Thickness(0)
        };
        headerStack.Children.Add(_liveProgressBar);

        _liveCurrentItemText = new TextBlock
        {
            Text = "Preparing files...",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Foreground = TextMutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0)
        };
        headerStack.Children.Add(_liveCurrentItemText);

        headerCard.Child = headerStack;
        body.Children.Add(headerCard);

        // 2. Live KPI Tiles
        var metricsGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        (_liveFilesTileValue, _) = AddMetricTile(metricsGrid, "Files Processed", "0", "#34D399");
        (_liveSpeedTileValue, _) = AddMetricTile(metricsGrid, "Throughput", "0.0 MB/s", "#60A5FA");
        (_liveElapsedTileValue, _) = AddMetricTile(metricsGrid, "Elapsed Time", "00:00", "#93C5FD");
        (_liveDataTileValue, _) = AddMetricTile(metricsGrid, "Data Processed", "0 B", "#A78BFA");
        (_liveVssTileValue, _) = AddMetricTile(metricsGrid, "Locked via VSS", "0 recovered", "#22D3EE");
        (_liveSkippedTileValue, _) = AddMetricTile(metricsGrid, "Skipped / Locked", "0 skipped", "#34D399");
        body.Children.Add(metricsGrid);

        // 3. Live Activity Feed
        var feedCard = CreateCard("LIVE ACTIVITY & QA MILESTONES");
        var feedStack = (StackPanel)feedCard.Child;
        _liveFeedBox = new TextBox
        {
            Text = $"[{DateTime.Now:HH:mm:ss}] Started: {operationTitle}",
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 150,
            Background = InputBgBrush,
            Foreground = TextPrimaryBrush,
            BorderBrush = BorderBrushDef,
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Padding = new Thickness(8)
        };
        _liveFeedLines.Add(_liveFeedBox.Text);
        feedStack.Children.Add(_liveFeedBox);

        feedStack.Children.Add(new TextBlock
        {
            Text = "This window will automatically turn into the final SHA-256 QA Report as soon as the operation finishes. Closing or hiding it keeps the job running in the background.",
            FontSize = 11,
            Foreground = TextMutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        body.Children.Add(feedCard);

        Grid.SetRow(body, 0);
        root.Children.Add(body);

        // 4. Live Footer (Hide to Background + Cancel)
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };

        var hideBtn = CreateButton("Hide to Background", isPrimary: false);
        hideBtn.Click += (_, _) => Hide();
        DockPanel.SetDock(hideBtn, Dock.Right);
        footer.Children.Add(hideBtn);

        _cancelBtn = new Button
        {
            Content = "Cancel Operation",
            Background = DangerBgBrush,
            BorderBrush = DangerBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = DangerTextBrush,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Padding = new Thickness(14, 7, 14, 7),
            Cursor = System.Windows.Input.Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _cancelBtn.Click += (_, _) =>
        {
            _cancelBtn.IsEnabled = false;
            _cancelBtn.Content = "Cancelling...";
            _onCancelRequested?.Invoke();
        };
        footer.Children.Add(_cancelBtn);

        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        Content = root;
    }

    private void BuildFinalReportContent(OperationReportData data)
    {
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
                AddMetricTile(metricsGrid, metric.Label, metric.Value, metric.AccentHex);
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

    private static (TextBlock ValueBlock, Border Tile) AddMetricTile(UniformGrid grid, string label, string value, string accentHex)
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
            Text = label.ToUpperInvariant(),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextMutedBrush
        });
        var valBlock = new TextBlock
        {
            Text = value,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = ParseBrush(accentHex),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        tileStack.Children.Add(valBlock);
        tile.Child = tileStack;
        grid.Children.Add(tile);
        return (valBlock, tile);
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

    private static string FormatClock(TimeSpan ts) =>
        ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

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
