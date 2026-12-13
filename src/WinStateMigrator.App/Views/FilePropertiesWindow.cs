using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Dark-mode modal dialog displaying detailed NTFS properties, size on disk,
/// timestamps, symlink targets, optional SHA-256 digest, and interactive attributes.
/// </summary>
public sealed class FilePropertiesWindow : Window
{
    private readonly IReadOnlyList<string> _targetPaths;
    private readonly Action<string, bool, bool>? _onAttributesApplied;
    private readonly CancellationTokenSource _loadCts = new();
    private CancellationTokenSource? _hashCts;

    private FilePropertiesReport? _report;
    private bool _initialReadOnly;
    private bool _initialHidden;
    private bool _suppressCheckboxEvents;

    private readonly TextBlock _loadingBanner;
    private readonly StackPanel _contentStack;

    private readonly Border _badgeBorder;
    private readonly TextBlock _badgeText;
    private readonly TextBlock _titleText;
    private readonly TextBlock _typeSubtitleText;

    private readonly TextBox _locationBox;
    private readonly TextBlock _fullPathLabel;
    private readonly TextBox _fullPathBox;
    private readonly TextBlock _symlinkLabel;
    private readonly TextBox _symlinkBox;

    private readonly TextBlock _logicalSizeText;
    private readonly TextBlock _sizeOnDiskText;

    private readonly Border _timestampsCard;
    private readonly TextBlock _createdText;
    private readonly TextBlock _modifiedText;
    private readonly TextBlock _accessedText;

    private readonly Border _hashCard;
    private readonly Button _computeHashButton;
    private readonly TextBox _hashBox;

    private readonly CheckBox _readOnlyCheckBox;
    private readonly CheckBox _hiddenCheckBox;
    private readonly TextBlock _extraAttrsText;
    private readonly TextBlock _statusText;

    private readonly Button _okButton;
    private readonly Button _applyButton;

    private static readonly SolidColorBrush BgBrush = FreezeBrush(0x12, 0x15, 0x1C);
    private static readonly SolidColorBrush CardBrush = FreezeBrush(0x1D, 0x21, 0x2A);
    private static readonly SolidColorBrush ElevatedBrush = FreezeBrush(0x25, 0x2A, 0x36);
    private static readonly SolidColorBrush BorderBrushDef = FreezeBrush(0x33, 0x3A, 0x4B);
    private static readonly SolidColorBrush InputBgBrush = FreezeBrush(0x14, 0x18, 0x22);
    private static readonly SolidColorBrush PrimaryBrush = FreezeBrush(0x25, 0x63, 0xEB);
    private static readonly SolidColorBrush PrimaryBorderBrush = FreezeBrush(0x3B, 0x82, 0xF6);
    private static readonly SolidColorBrush TextPrimaryBrush = FreezeBrush(0xF3, 0xF4, 0xF6);
    private static readonly SolidColorBrush TextMutedBrush = FreezeBrush(0x9C, 0xA3, 0xAF);
    private static readonly SolidColorBrush AccentBrush = FreezeBrush(0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush CyanBrush = FreezeBrush(0x22, 0xD3, 0xEE);
    private static readonly SolidColorBrush GreenBrush = FreezeBrush(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush ErrorBrush = FreezeBrush(0xF8, 0x71, 0x71);

    public FilePropertiesWindow(
        IReadOnlyList<string> targetPaths,
        Action<string, bool, bool>? onAttributesApplied = null)
    {
        _targetPaths = targetPaths;
        _onAttributesApplied = onAttributesApplied;

        Title = targetPaths.Count == 1
            ? $"{Path.GetFileName(targetPaths[0].TrimEnd('\\', '/'))} — Properties"
            : $"{targetPaths.Count} Items — Properties";
        Width = 520;
        MinWidth = 480;
        MaxHeight = 760;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        Background = BgBrush;
        Foreground = TextPrimaryBrush;

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var body = new StackPanel();

        _loadingBanner = new TextBlock
        {
            Text = "Inspecting filesystem metadata & NTFS cluster allocation...",
            Foreground = AccentBrush,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Margin = new Thickness(2, 2, 2, 10)
        };
        body.Children.Add(_loadingBanner);

        _contentStack = new StackPanel { Visibility = Visibility.Collapsed };

        // 1. Header Card
        var headerCard = CreateCard();
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _badgeBorder = new Border
        {
            Background = ElevatedBrush,
            BorderBrush = BorderBrushDef,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 56
        };
        _badgeText = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _badgeBorder.Child = _badgeText;
        Grid.SetColumn(_badgeBorder, 0);
        headerGrid.Children.Add(_badgeBorder);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _titleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _typeSubtitleText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = TextMutedBrush,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_typeSubtitleText);
        Grid.SetColumn(titleStack, 1);
        headerGrid.Children.Add(titleStack);

        headerCard.Child = headerGrid;
        _contentStack.Children.Add(headerCard);

        // 2. Location & Target Card
        var locationCard = CreateCard();
        var locGrid = CreateTwoColumnGrid();

        AddRowLabel(locGrid, 0, "Location:");
        _locationBox = CreateReadOnlyFieldBox();
        Grid.SetRow(_locationBox, 0);
        Grid.SetColumn(_locationBox, 1);
        locGrid.Children.Add(_locationBox);

        _fullPathLabel = AddRowLabel(locGrid, 1, "Full Path:");
        _fullPathBox = CreateReadOnlyFieldBox();
        Grid.SetRow(_fullPathBox, 1);
        Grid.SetColumn(_fullPathBox, 1);
        locGrid.Children.Add(_fullPathBox);

        _symlinkLabel = AddRowLabel(locGrid, 2, "Link Target:");
        _symlinkBox = CreateReadOnlyFieldBox(CyanBrush);
        Grid.SetRow(_symlinkBox, 2);
        Grid.SetColumn(_symlinkBox, 1);
        locGrid.Children.Add(_symlinkBox);

        locationCard.Child = locGrid;
        _contentStack.Children.Add(locationCard);

        // 3. Size & Allocation Card
        var sizeCard = CreateCard();
        var sizeGrid = CreateTwoColumnGrid();

        AddRowLabel(sizeGrid, 0, "Logical Size:");
        _logicalSizeText = CreateValueText(AccentBrush);
        Grid.SetRow(_logicalSizeText, 0);
        Grid.SetColumn(_logicalSizeText, 1);
        sizeGrid.Children.Add(_logicalSizeText);

        AddRowLabel(sizeGrid, 1, "Size on Disk:");
        _sizeOnDiskText = CreateValueText(TextPrimaryBrush);
        Grid.SetRow(_sizeOnDiskText, 1);
        Grid.SetColumn(_sizeOnDiskText, 1);
        sizeGrid.Children.Add(_sizeOnDiskText);

        sizeCard.Child = sizeGrid;
        _contentStack.Children.Add(sizeCard);

        // 4. Timestamps Card
        _timestampsCard = CreateCard();
        var timeGrid = CreateTwoColumnGrid();

        AddRowLabel(timeGrid, 0, "Created:");
        _createdText = CreateValueText(TextPrimaryBrush);
        Grid.SetRow(_createdText, 0);
        Grid.SetColumn(_createdText, 1);
        timeGrid.Children.Add(_createdText);

        AddRowLabel(timeGrid, 1, "Modified:");
        _modifiedText = CreateValueText(TextPrimaryBrush);
        Grid.SetRow(_modifiedText, 1);
        Grid.SetColumn(_modifiedText, 1);
        timeGrid.Children.Add(_modifiedText);

        AddRowLabel(timeGrid, 2, "Accessed:");
        _accessedText = CreateValueText(TextPrimaryBrush);
        Grid.SetRow(_accessedText, 2);
        Grid.SetColumn(_accessedText, 1);
        timeGrid.Children.Add(_accessedText);

        _timestampsCard.Child = timeGrid;
        _contentStack.Children.Add(_timestampsCard);

        // 5. SHA-256 Digest Card (Single File Only)
        _hashCard = CreateCard();
        var hashGrid = new Grid();
        hashGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hashGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _computeHashButton = new Button
        {
            Content = "Compute SHA-256",
            Background = ElevatedBrush,
            Foreground = TextPrimaryBrush,
            BorderBrush = BorderBrushDef,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _computeHashButton.Click += OnComputeSha256Clicked;
        Grid.SetColumn(_computeHashButton, 0);
        hashGrid.Children.Add(_computeHashButton);

        _hashBox = CreateReadOnlyFieldBox(GreenBrush);
        _hashBox.Text = "Click Compute SHA-256 to verify digest";
        _hashBox.Foreground = TextMutedBrush;
        Grid.SetColumn(_hashBox, 1);
        hashGrid.Children.Add(_hashBox);

        _hashCard.Child = hashGrid;
        _contentStack.Children.Add(_hashCard);

        // 6. Attributes Card
        var attrsCard = CreateCard(bottomMargin: 0);
        var attrsStack = new StackPanel();

        var attrsRow = new StackPanel { Orientation = Orientation.Horizontal };
        var attrsLabel = new TextBlock
        {
            Text = "Attributes:",
            Foreground = TextMutedBrush,
            FontSize = 11.5,
            Width = 96,
            VerticalAlignment = VerticalAlignment.Center
        };
        _readOnlyCheckBox = new CheckBox
        {
            Content = "Read-only",
            Foreground = TextPrimaryBrush,
            FontSize = 12,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _readOnlyCheckBox.Checked += OnAttributeCheckChanged;
        _readOnlyCheckBox.Unchecked += OnAttributeCheckChanged;

        _hiddenCheckBox = new CheckBox
        {
            Content = "Hidden",
            Foreground = TextPrimaryBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hiddenCheckBox.Checked += OnAttributeCheckChanged;
        _hiddenCheckBox.Unchecked += OnAttributeCheckChanged;

        attrsRow.Children.Add(attrsLabel);
        attrsRow.Children.Add(_readOnlyCheckBox);
        attrsRow.Children.Add(_hiddenCheckBox);
        attrsStack.Children.Add(attrsRow);

        _extraAttrsText = new TextBlock
        {
            Foreground = TextMutedBrush,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            Margin = new Thickness(96, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        attrsStack.Children.Add(_extraAttrsText);

        attrsCard.Child = attrsStack;
        _contentStack.Children.Add(attrsCard);

        body.Children.Add(_contentStack);
        scroll.Content = body;
        Grid.SetRow(scroll, 0);
        root.Children.Add(scroll);

        // Footer
        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statusText = new TextBlock
        {
            Foreground = TextMutedBrush,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 10, 0)
        };
        Grid.SetColumn(_statusText, 0);
        footer.Children.Add(_statusText);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        _okButton = new Button
        {
            Content = "OK",
            IsDefault = true,
            Background = PrimaryBrush,
            Foreground = Brushes.White,
            BorderBrush = PrimaryBorderBrush,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 74,
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(0, 0, 6, 0)
        };
        _okButton.Click += OnOkClicked;

        var cancelButton = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Background = ElevatedBrush,
            Foreground = TextPrimaryBrush,
            BorderBrush = BorderBrushDef,
            MinWidth = 74,
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(0, 0, 6, 0)
        };

        _applyButton = new Button
        {
            Content = "Apply",
            IsEnabled = false,
            Background = ElevatedBrush,
            Foreground = TextPrimaryBrush,
            BorderBrush = BorderBrushDef,
            MinWidth = 74,
            Padding = new Thickness(14, 5, 14, 5)
        };
        _applyButton.Click += OnApplyClicked;

        buttonPanel.Children.Add(_okButton);
        buttonPanel.Children.Add(cancelButton);
        buttonPanel.Children.Add(_applyButton);
        Grid.SetColumn(buttonPanel, 1);
        footer.Children.Add(buttonPanel);

        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        Content = root;
        Loaded += async (_, _) => await LoadPropertiesAsync();
    }

    private async Task LoadPropertiesAsync()
    {
        try
        {
            var report = await FileManagementService.GetDetailedPropertiesAsync(_targetPaths, _loadCts.Token);
            if (_loadCts.IsCancellationRequested)
            {
                return;
            }

            _report = report;
            PopulateReport(report);
        }
        catch (OperationCanceledException)
        {
            // Window closed
        }
        catch (Exception ex)
        {
            _loadingBanner.Text = $"Could not load properties: {ex.Message}";
            _loadingBanner.Foreground = ErrorBrush;
        }
    }

    private void PopulateReport(FilePropertiesReport report)
    {
        _loadingBanner.Visibility = Visibility.Collapsed;
        _contentStack.Visibility = Visibility.Visible;

        _titleText.Text = report.DisplayName;
        _titleText.ToolTip = report.DisplayName;

        if (report.IsMultiSelection)
        {
            _badgeText.Text = "MULTI";
            _typeSubtitleText.Text = $"{report.ItemCount} selected items — Contains {report.FileCount:N0} file(s), {report.DirectoryCount:N0} folder(s)";
        }
        else if (report.IsSymlink)
        {
            _badgeText.Text = "LINK";
            _badgeText.Foreground = CyanBrush;
            _typeSubtitleText.Text = report.IsDirectory ? "Symbolic Link / Directory Junction" : "Symbolic Link (File)";
        }
        else if (report.IsDirectory)
        {
            _badgeText.Text = "DIR";
            _typeSubtitleText.Text = $"File Folder — Contains {report.FileCount:N0} file(s), {report.DirectoryCount:N0} subfolder(s)";
        }
        else
        {
            var ext = Path.GetExtension(report.FullPath);
            _badgeText.Text = string.IsNullOrEmpty(ext) ? "FILE" : ext.TrimStart('.').ToUpperInvariant();
            _typeSubtitleText.Text = string.IsNullOrEmpty(ext) ? "File" : $"{ext.TrimStart('.').ToUpperInvariant()} File";
        }

        _locationBox.Text = string.IsNullOrWhiteSpace(report.ParentDirectory) ? report.FullPath : report.ParentDirectory;

        var showSingleDetails = !report.IsMultiSelection;
        _fullPathLabel.Visibility = showSingleDetails ? Visibility.Visible : Visibility.Collapsed;
        _fullPathBox.Visibility = showSingleDetails ? Visibility.Visible : Visibility.Collapsed;
        _fullPathBox.Text = report.FullPath;

        var showSymlink = report.IsSymlink;
        _symlinkLabel.Visibility = showSymlink ? Visibility.Visible : Visibility.Collapsed;
        _symlinkBox.Visibility = showSymlink ? Visibility.Visible : Visibility.Collapsed;
        _symlinkBox.Text = report.LinkTarget ?? "(unresolved target)";

        _logicalSizeText.Text = $"{ByteSizeFormatter.Format(report.LogicalSizeBytes)} ({report.LogicalSizeBytes:N0} bytes)";
        _sizeOnDiskText.Text = $"{ByteSizeFormatter.Format(report.SizeOnDiskBytes)} ({report.SizeOnDiskBytes:N0} bytes)";

        _timestampsCard.Visibility = showSingleDetails ? Visibility.Visible : Visibility.Collapsed;
        _createdText.Text = FormatTimestamp(report.CreatedUtc);
        _modifiedText.Text = FormatTimestamp(report.ModifiedUtc);
        _accessedText.Text = FormatTimestamp(report.AccessedUtc);

        _hashCard.Visibility = (!report.IsMultiSelection && !report.IsDirectory)
            ? Visibility.Visible
            : Visibility.Collapsed;

        _suppressCheckboxEvents = true;
        _initialReadOnly = report.IsReadOnly;
        _initialHidden = report.IsHidden;
        _readOnlyCheckBox.IsChecked = report.IsReadOnly;
        _hiddenCheckBox.IsChecked = report.IsHidden;
        _suppressCheckboxEvents = false;

        var isDriveRoot = !report.IsMultiSelection && IsDriveOrShareRoot(report.FullPath);
        var canEditAttributes = !report.IsMultiSelection && !isDriveRoot;
        _readOnlyCheckBox.IsEnabled = canEditAttributes;
        _hiddenCheckBox.IsEnabled = canEditAttributes;

        var flags = new List<string>();
        if (report.IsSystem) flags.Add("System");
        if (report.IsArchive) flags.Add("Archive");
        if (report.IsCompressed) flags.Add("Compressed");
        if (report.IsEncrypted) flags.Add("Encrypted");
        if (report.IsSymlink) flags.Add("ReparsePoint");

        if (!canEditAttributes)
        {
            _extraAttrsText.Text = report.IsMultiSelection
                ? "Attribute editing is available when inspecting a single file or folder."
                : "Drive root attributes cannot be modified.";
        }
        else
        {
            _extraAttrsText.Text = flags.Count > 0
                ? $"Additional flags: {string.Join(", ", flags)}"
                : "No special NTFS flags (System / Compressed / Encrypted).";
        }

        UpdateApplyButtonState();
    }

    private async void OnComputeSha256Clicked(object sender, RoutedEventArgs e)
    {
        if (_report is null || _report.IsDirectory || _report.IsMultiSelection)
        {
            return;
        }

        _hashCts?.Cancel();
        _hashCts?.Dispose();
        _hashCts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);

        _computeHashButton.IsEnabled = false;
        _hashBox.Foreground = AccentBrush;
        _hashBox.Text = "Computing SHA-256...";

        try
        {
            var hex = await FileInspectorService.ComputeSha256Async(_report.FullPath, _hashCts.Token);
            _hashBox.Foreground = GreenBrush;
            _hashBox.Text = hex;
        }
        catch (OperationCanceledException)
        {
            _hashBox.Foreground = TextMutedBrush;
            _hashBox.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            _hashBox.Foreground = ErrorBrush;
            _hashBox.Text = $"Hash failed: {ex.Message}";
        }
        finally
        {
            _computeHashButton.IsEnabled = true;
        }
    }

    private void OnAttributeCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressCheckboxEvents)
        {
            return;
        }

        UpdateApplyButtonState();
    }

    private void UpdateApplyButtonState()
    {
        if (_report is null || !_readOnlyCheckBox.IsEnabled)
        {
            _applyButton.IsEnabled = false;
            return;
        }

        var isReadOnly = _readOnlyCheckBox.IsChecked == true;
        var isHidden = _hiddenCheckBox.IsChecked == true;
        _applyButton.IsEnabled = isReadOnly != _initialReadOnly || isHidden != _initialHidden;
    }

    private bool TryApplyAttributeChanges()
    {
        if (_report is null || !_readOnlyCheckBox.IsEnabled)
        {
            return true;
        }

        var isReadOnly = _readOnlyCheckBox.IsChecked == true;
        var isHidden = _hiddenCheckBox.IsChecked == true;
        if (isReadOnly == _initialReadOnly && isHidden == _initialHidden)
        {
            return true;
        }

        try
        {
            FileManagementService.SetEntryAttributes(_report.FullPath, isReadOnly, isHidden);
            _initialReadOnly = isReadOnly;
            _initialHidden = isHidden;
            UpdateApplyButtonState();
            _statusText.Foreground = GreenBrush;
            _statusText.Text = "Attributes updated.";
            _onAttributesApplied?.Invoke(_report.FullPath, isReadOnly, isHidden);
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Foreground = ErrorBrush;
            _statusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "Attribute Update Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void OnApplyClicked(object sender, RoutedEventArgs e)
    {
        _ = TryApplyAttributeChanges();
    }

    private void OnOkClicked(object sender, RoutedEventArgs e)
    {
        if (!TryApplyAttributeChanges())
        {
            return;
        }

        DialogResult = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _loadCts.Cancel();
        _loadCts.Dispose();
        _hashCts?.Cancel();
        _hashCts?.Dispose();
        base.OnClosed(e);
    }

    private static string FormatTimestamp(DateTimeOffset? utc) =>
        utc.HasValue ? utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static bool IsDriveOrShareRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        return string.Equals(
            Path.TrimEndingDirectorySeparator(root),
            Path.TrimEndingDirectorySeparator(fullPath),
            StringComparison.OrdinalIgnoreCase);
    }

    private static Border CreateCard(double bottomMargin = 8) => new()
    {
        Background = CardBrush,
        BorderBrush = BorderBrushDef,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 9, 12, 9),
        Margin = new Thickness(0, 0, 0, bottomMargin)
    };

    private static Grid CreateTwoColumnGrid()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 3; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        return grid;
    }

    private static TextBlock AddRowLabel(Grid grid, int row, string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = TextMutedBrush,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 8, 3)
        };
        Grid.SetRow(tb, row);
        Grid.SetColumn(tb, 0);
        grid.Children.Add(tb);
        return tb;
    }

    private static TextBlock CreateValueText(Brush foreground) => new()
    {
        Foreground = foreground,
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 11.5,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 3, 0, 3),
        TextWrapping = TextWrapping.Wrap
    };

    private static TextBox CreateReadOnlyFieldBox(Brush? foreground = null) => new()
    {
        IsReadOnly = true,
        Background = InputBgBrush,
        BorderBrush = BorderBrushDef,
        BorderThickness = new Thickness(1),
        Foreground = foreground ?? TextPrimaryBrush,
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 11,
        Padding = new Thickness(6, 3, 6, 3),
        Margin = new Thickness(0, 2, 0, 2),
        VerticalContentAlignment = VerticalAlignment.Center
    };

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
