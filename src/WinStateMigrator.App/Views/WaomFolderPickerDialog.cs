using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Views;

/// <summary>
/// WAOM-native dark-themed Folder Picker window replacing the stock Windows OpenFolderDialog
/// for Move To, Copy To, Extract To, and Search Folder/Destination selection.
/// </summary>
public sealed class WaomFolderPickerDialog : Window
{
    private const string ThisPcSentinel = "This PC";

    private sealed class FolderRow
    {
        public string DisplayName { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public string DetailText { get; init; } = string.Empty;
        public bool IsParent { get; init; }
        public bool IsDrive { get; init; }
    }

    private readonly Stack<string> _backStack = new();
    private readonly TextBox _pathBox;
    private readonly TextBox _filterBox;
    private readonly ListBox _folderList;
    private readonly TextBlock _selectedSummaryText;
    private readonly TextBlock _freeSpaceText;
    private readonly Button _backButton;
    private readonly Button _upButton;
    private readonly Button _newFolderButton;
    private readonly Button _confirmButton;

    private List<FolderRow> _currentRows = [];
    private string _currentDirectory = string.Empty;

    public string? SelectedFolderPath { get; private set; }

    private WaomFolderPickerDialog(string title, string initialDirectory, string confirmButtonText)
    {
        Title = title;
        Width = 760;
        Height = 560;
        MinWidth = 600;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = BrushFromHex("#0F141F");
        Foreground = BrushFromHex("#F3F4F6");

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Quick-jump drives & user folders
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Nav + Path bar + New Folder
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Filter box
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Folder list
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Selected summary + Action buttons

        // ROW 0: Quick-Jump Drives & Common Folders
        var quickWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        quickWrap.Children.Add(CreateQuickChip("This PC", () => NavigateTo(ThisPcSentinel, recordHistory: true), accent: true));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                var drivePath = drive.Name;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name.TrimEnd('\\') : $"{drive.Name.TrimEnd('\\')} ({drive.VolumeLabel})";
                var chip = CreateQuickChip(label, () => NavigateTo(drivePath, recordHistory: true));
                chip.ToolTip = $"{drivePath} — {ByteSizeFormatter.Format(drive.AvailableFreeSpace)} free / {ByteSizeFormatter.Format(drive.TotalSize)}";
                quickWrap.Children.Add(chip);
            }
            catch { }
        }

        AddQuickFolderChip(quickWrap, "Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddQuickFolderChip(quickWrap, "Downloads", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        AddQuickFolderChip(quickWrap, "Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddQuickFolderChip(quickWrap, "Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Grid.SetRow(quickWrap, 0);
        root.Children.Add(quickWrap);

        // ROW 1: Nav Buttons + Editable Path Bar + New Folder
        var navGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var navBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
        _backButton = CreateToolbarButton("←", "Back (Alt+Left)", NavigateBack);
        _upButton = CreateToolbarButton("↑", "Up to Parent / This PC (Backspace)", NavigateUp);
        var refreshBtn = CreateToolbarButton("↻", "Refresh (F5)", () => NavigateTo(_currentDirectory, recordHistory: false));
        navBtns.Children.Add(_backButton);
        navBtns.Children.Add(_upButton);
        navBtns.Children.Add(refreshBtn);
        Grid.SetColumn(navBtns, 0);
        navGrid.Children.Add(navBtns);

        _pathBox = new TextBox
        {
            Background = BrushFromHex("#182030"),
            Foreground = BrushFromHex("#F3F4F6"),
            BorderBrush = BrushFromHex("#334155"),
            BorderThickness = new Thickness(1),
            CaretBrush = BrushFromHex("#F3F4F6"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                NavigateTo(_pathBox.Text.Trim(), recordHistory: true);
                e.Handled = true;
            }
        };
        Grid.SetColumn(_pathBox, 1);
        navGrid.Children.Add(_pathBox);

        _newFolderButton = new Button
        {
            Content = "+ New Folder",
            Background = BrushFromHex("#1F2937"),
            BorderBrush = BrushFromHex("#374151"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex("#E5E7EB"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11.5,
            Cursor = Cursors.Hand
        };
        _newFolderButton.Click += (_, _) => CreateNewSubfolder();
        Grid.SetColumn(_newFolderButton, 2);
        navGrid.Children.Add(_newFolderButton);

        Grid.SetRow(navGrid, 1);
        root.Children.Add(navGrid);

        // ROW 2: Live Folder Filter
        var filterGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var filterLabel = new TextBlock
        {
            Text = "Filter folders:",
            Foreground = BrushFromHex("#9CA3AF"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(filterLabel, 0);
        filterGrid.Children.Add(filterLabel);

        _filterBox = new TextBox
        {
            Background = BrushFromHex("#151C2A"),
            Foreground = BrushFromHex("#E5E7EB"),
            BorderBrush = BrushFromHex("#2D3748"),
            BorderThickness = new Thickness(1),
            CaretBrush = BrushFromHex("#F3F4F6"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(8, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _filterBox.TextChanged += (_, _) => ApplyFilter();
        Grid.SetColumn(_filterBox, 1);
        filterGrid.Children.Add(_filterBox);

        Grid.SetRow(filterGrid, 2);
        root.Children.Add(filterGrid);

        // ROW 3: Folder ListBox
        var listBorder = new Border
        {
            Background = BrushFromHex("#131926"),
            BorderBrush = BrushFromHex("#293245"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4)
        };

        _folderList = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = BrushFromHex("#E5E7EB"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        _folderList.ItemTemplate = BuildRowTemplate();
        _folderList.SelectionChanged += (_, _) => UpdateSelectedSummary();
        _folderList.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && _folderList.SelectedItem is FolderRow row)
            {
                NavigateTo(row.FullPath, recordHistory: true);
                e.Handled = true;
            }
        };
        _folderList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _folderList.SelectedItem is FolderRow row)
            {
                NavigateTo(row.FullPath, recordHistory: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Back)
            {
                NavigateUp();
                e.Handled = true;
            }
        };

        listBorder.Child = _folderList;
        Grid.SetRow(listBorder, 3);
        root.Children.Add(listBorder);

        // ROW 4: Selected Destination Readout + Free Space + Confirm / Cancel
        var bottomGrid = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        _selectedSummaryText = new TextBlock
        {
            Foreground = BrushFromHex("#93C5FD"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _freeSpaceText = new TextBlock
        {
            Foreground = BrushFromHex("#9CA3AF"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0)
        };
        infoStack.Children.Add(_selectedSummaryText);
        infoStack.Children.Add(_freeSpaceText);
        Grid.SetColumn(infoStack, 0);
        bottomGrid.Children.Add(infoStack);

        var actionStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _confirmButton = new Button
        {
            Content = confirmButtonText,
            Background = BrushFromHex("#2563EB"),
            BorderBrush = BrushFromHex("#3B82F6"),
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0),
            Cursor = Cursors.Hand
        };
        _confirmButton.Click += (_, _) => ConfirmSelection();

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Background = BrushFromHex("#1F2937"),
            BorderBrush = BrushFromHex("#374151"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex("#D1D5DB"),
            Padding = new Thickness(14, 7, 14, 7),
            Cursor = Cursors.Hand,
            IsCancel = true
        };
        cancelBtn.Click += (_, _) => { SelectedFolderPath = null; DialogResult = false; };

        actionStack.Children.Add(_confirmButton);
        actionStack.Children.Add(cancelBtn);
        Grid.SetColumn(actionStack, 1);
        bottomGrid.Children.Add(actionStack);

        Grid.SetRow(bottomGrid, 4);
        root.Children.Add(bottomGrid);

        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.F5)
            {
                NavigateTo(_currentDirectory, recordHistory: false);
                e.Handled = true;
            }
            else if (key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
            {
                NavigateBack();
                e.Handled = true;
            }
            else if (key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _pathBox.Focus();
                _pathBox.SelectAll();
                e.Handled = true;
            }
            else if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _filterBox.Focus();
                _filterBox.SelectAll();
                e.Handled = true;
            }
        };

        var startDir = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
            ? Path.GetFullPath(initialDirectory)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(startDir))
        {
            startDir = ThisPcSentinel;
        }

        NavigateTo(startDir, recordHistory: false);
    }

    public static string? PickFolder(
        Window? owner,
        string title,
        string? initialDirectory = null,
        string confirmButtonText = "Select Folder")
    {
        var dlg = new WaomFolderPickerDialog(title, initialDirectory ?? string.Empty, confirmButtonText);
        if (owner is not null && owner.IsLoaded)
        {
            dlg.Owner = owner;
        }

        return dlg.ShowDialog() == true ? dlg.SelectedFolderPath : null;
    }

    private void NavigateTo(string targetPath, bool recordHistory)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var isThisPc = string.Equals(targetPath, ThisPcSentinel, StringComparison.OrdinalIgnoreCase);
        string resolved = ThisPcSentinel;

        if (!isThisPc)
        {
            try
            {
                resolved = Path.GetFullPath(targetPath);
                if (!Directory.Exists(resolved))
                {
                    MessageBox.Show(this, $"Folder not found:\n{resolved}", "Folder Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Invalid path:\n{ex.Message}", "Invalid Path", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (recordHistory && !string.IsNullOrWhiteSpace(_currentDirectory) &&
            !string.Equals(_currentDirectory, resolved, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(_currentDirectory);
        }

        _currentDirectory = resolved;
        _pathBox.Text = resolved;
        _filterBox.Text = string.Empty;

        var rows = new List<FolderRow>();
        if (isThisPc)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    var lbl = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel;
                    rows.Add(new FolderRow
                    {
                        DisplayName = $"{d.Name.TrimEnd('\\')}  ({lbl})",
                        FullPath = d.Name,
                        DetailText = $"{ByteSizeFormatter.Format(d.AvailableFreeSpace)} free / {ByteSizeFormatter.Format(d.TotalSize)}",
                        IsDrive = true
                    });
                }
                catch { }
            }
        }
        else
        {
            var parent = Directory.GetParent(resolved);
            rows.Add(new FolderRow
            {
                DisplayName = "..",
                FullPath = parent is not null ? parent.FullName : ThisPcSentinel,
                DetailText = parent is not null ? "Parent folder" : "This PC (All Drives)",
                IsParent = true
            });

            try
            {
                var enumOpts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
                    RecurseSubdirectories = false
                };

                foreach (var dir in new DirectoryInfo(resolved)
                    .EnumerateDirectories("*", enumOpts)
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    rows.Add(new FolderRow
                    {
                        DisplayName = dir.Name + "/",
                        FullPath = dir.FullName,
                        DetailText = dir.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                    });
                }
            }
            catch
            {
                // Partial listing on restricted folders
            }
        }

        _currentRows = rows;
        ApplyFilter();
        _backButton.IsEnabled = _backStack.Count > 0;
        _upButton.IsEnabled = !isThisPc;
        _newFolderButton.IsEnabled = !isThisPc;
        UpdateSelectedSummary();
    }

    private void ApplyFilter()
    {
        var q = _filterBox.Text?.Trim();
        IEnumerable<FolderRow> filtered = string.IsNullOrWhiteSpace(q)
            ? _currentRows
            : _currentRows.Where(r => r.IsParent || r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));

        _folderList.ItemsSource = filtered.ToList();
        _folderList.SelectedItem = null;
        UpdateSelectedSummary();
    }

    private void NavigateBack()
    {
        if (_backStack.Count == 0) return;
        var prev = _backStack.Pop();
        NavigateTo(prev, recordHistory: false);
    }

    private void NavigateUp()
    {
        if (string.Equals(_currentDirectory, ThisPcSentinel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var parent = Directory.GetParent(_currentDirectory);
        NavigateTo(parent is not null ? parent.FullName : ThisPcSentinel, recordHistory: true);
    }

    private string? ResolveEffectiveTargetPath()
    {
        if (_folderList.SelectedItem is FolderRow { IsParent: false } row && Directory.Exists(row.FullPath))
        {
            return row.FullPath;
        }

        if (!string.Equals(_currentDirectory, ThisPcSentinel, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(_currentDirectory))
        {
            return _currentDirectory;
        }

        return null;
    }

    private void UpdateSelectedSummary()
    {
        var target = ResolveEffectiveTargetPath();
        if (string.IsNullOrWhiteSpace(target))
        {
            _selectedSummaryText.Text = "Target: Select a drive or folder above";
            _freeSpaceText.Text = "Double-click a drive to open it, or single-click a folder to pick it.";
            _confirmButton.IsEnabled = false;
            return;
        }

        _selectedSummaryText.Text = $"Target: {target}";
        _confirmButton.IsEnabled = true;

        if (DiskSpacePreflightService.TryGetAvailableFreeSpace(target, out var freeBytes))
        {
            var root = Path.GetPathRoot(target) ?? target;
            _freeSpaceText.Text = $"Free space on {root}: {ByteSizeFormatter.Format(freeBytes)}  •  Double-click a folder to browse inside it";
        }
        else
        {
            _freeSpaceText.Text = "Double-click a folder to browse inside it";
        }
    }

    private void ConfirmSelection()
    {
        var target = ResolveEffectiveTargetPath();
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        SelectedFolderPath = target;
        DialogResult = true;
    }

    private void CreateNewSubfolder()
    {
        if (string.Equals(_currentDirectory, ThisPcSentinel, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(_currentDirectory))
        {
            return;
        }

        var name = PromptNewFolderName();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (!FileManagementService.IsValidFileName(name, out var err))
        {
            MessageBox.Show(this, err ?? "Invalid folder name.", "Invalid Folder Name", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var newPath = Path.Combine(_currentDirectory, name.Trim());
            Directory.CreateDirectory(newPath);
            NavigateTo(newPath, recordHistory: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not create folder:\n{ex.Message}", "Create Folder Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string? PromptNewFolderName()
    {
        var promptWin = new Window
        {
            Title = "New Folder",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = BrushFromHex("#111622"),
            Foreground = BrushFromHex("#F3F4F6")
        };

        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock
        {
            Text = "Enter new folder name:",
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = BrushFromHex("#E5E7EB")
        });

        var box = new TextBox
        {
            Text = "New Folder",
            Background = BrushFromHex("#182030"),
            Foreground = BrushFromHex("#F3F4F6"),
            BorderBrush = BrushFromHex("#3B82F6"),
            CaretBrush = BrushFromHex("#F3F4F6"),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 12)
        };
        stack.Children.Add(box);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button
        {
            Content = "Create",
            IsDefault = true,
            Background = BrushFromHex("#2563EB"),
            BorderBrush = BrushFromHex("#3B82F6"),
            Foreground = Brushes.White,
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        ok.Click += (_, _) => promptWin.DialogResult = true;

        var cancel = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Background = BrushFromHex("#1F2937"),
            BorderBrush = BrushFromHex("#374151"),
            Foreground = BrushFromHex("#D1D5DB"),
            Padding = new Thickness(12, 5, 12, 5)
        };

        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        stack.Children.Add(btns);
        promptWin.Content = stack;
        promptWin.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return promptWin.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private void AddQuickFolderChip(WrapPanel panel, string label, string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            panel.Children.Add(CreateQuickChip(label, () => NavigateTo(path, recordHistory: true)));
        }
    }

    private static Button CreateQuickChip(string text, Action onClick, bool accent = false)
    {
        var btn = new Button
        {
            Content = text,
            Background = BrushFromHex(accent ? "#1E3A8A" : "#1C2333"),
            BorderBrush = BrushFromHex(accent ? "#3B82F6" : "#334155"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex(accent ? "#FFFFFF" : "#CBD5E1"),
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 4),
            FontSize = 11,
            FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateToolbarButton(string glyph, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = glyph,
            ToolTip = tooltip,
            Background = BrushFromHex("#1C2333"),
            BorderBrush = BrushFromHex("#334155"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex("#E5E7EB"),
            FontWeight = FontWeights.Bold,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static DataTemplate BuildRowTemplate()
    {
        var template = new DataTemplate(typeof(FolderRow));
        var gridFactory = new FrameworkElementFactory(typeof(Grid));
        gridFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3));

        var col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        gridFactory.AppendChild(col0);
        gridFactory.AppendChild(col1);

        var nameText = new FrameworkElementFactory(typeof(TextBlock));
        nameText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(FolderRow.DisplayName)));
        nameText.SetValue(TextBlock.ForegroundProperty, BrushFromHex("#93C5FD"));
        nameText.SetValue(Grid.ColumnProperty, 0);

        var detailText = new FrameworkElementFactory(typeof(TextBlock));
        detailText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(FolderRow.DetailText)));
        detailText.SetValue(TextBlock.ForegroundProperty, BrushFromHex("#9CA3AF"));
        detailText.SetValue(TextBlock.FontSizeProperty, 11.0);
        detailText.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 0, 0));
        detailText.SetValue(Grid.ColumnProperty, 1);

        gridFactory.AppendChild(nameText);
        gridFactory.AppendChild(detailText);
        template.VisualTree = gridFactory;
        return template;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
}
