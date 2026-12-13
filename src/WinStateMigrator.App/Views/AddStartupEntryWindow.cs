using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Dark-mode modal dialog for registering a new Windows startup entry
/// (HKCU\Run, Current User Startup Folder .lnk, or HKLM\Run).
/// </summary>
public sealed class AddStartupEntryWindow : Window
{
    private sealed record LocationChoice(string Label, StartupRegistrationLocation Location);

    private static readonly LocationChoice[] LocationChoices =
    [
        new("Current User Registry (HKCU\\Run)", StartupRegistrationLocation.CurrentUserRun),
        new("Current User Startup Folder (.lnk)", StartupRegistrationLocation.CurrentUserStartupFolder),
        new("All Users Registry (HKLM\\Run — Requires Admin)", StartupRegistrationLocation.LocalMachineRun)
    ];

    private readonly TextBox _nameBox;
    private readonly TextBox _pathBox;
    private readonly TextBox _argsBox;
    private readonly ComboBox _locationBox;
    private readonly TextBlock _validationText;
    private string? _lastAutoFilledName;

    public AddStartupEntryWindow()
    {
        Title = "Add Startup Entry";
        Width = 480;
        Height = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;

        var bgBrush = FreezeBrush(0x12, 0x15, 0x1C);
        var cardBrush = FreezeBrush(0x1D, 0x21, 0x2A);
        var elevatedBrush = FreezeBrush(0x25, 0x2A, 0x36);
        var borderBrush = FreezeBrush(0x33, 0x3A, 0x4B);
        var inputBgBrush = FreezeBrush(0x14, 0x18, 0x22);
        var primaryBrush = FreezeBrush(0x25, 0x63, 0xEB);
        var primaryBorderBrush = FreezeBrush(0x3B, 0x82, 0xF6);
        var textPrimaryBrush = FreezeBrush(0xF3, 0xF4, 0xF6);
        var textMutedBrush = FreezeBrush(0x9C, 0xA3, 0xAF);
        var errorBrush = FreezeBrush(0xF8, 0x71, 0x71);

        Background = bgBrush;
        Foreground = textPrimaryBrush;

        var root = new Grid
        {
            Margin = new Thickness(14)
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerText = new TextBlock
        {
            Text = "Register an application or script to launch automatically when Windows signs in.",
            Foreground = textMutedBrush,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 2, 10)
        };
        Grid.SetRow(headerText, 0);
        root.Children.Add(headerText);

        var card = new Border
        {
            Background = cardBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10)
        };
        Grid.SetRow(card, 1);

        var fields = new StackPanel();

        // 1. App / Entry Name
        fields.Children.Add(CreateFieldLabel("App / Entry Name", textPrimaryBrush));
        _nameBox = CreateDarkTextBox(inputBgBrush, borderBrush, textPrimaryBrush);
        _nameBox.ToolTip = "Display name used for the Registry value or Startup Folder shortcut";
        _nameBox.Margin = new Thickness(0, 0, 0, 8);
        fields.Children.Add(_nameBox);

        // 2. Executable / Target Path + Browse...
        fields.Children.Add(CreateFieldLabel("Executable / Target Path", textPrimaryBrush));
        var pathRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pathBox = CreateDarkTextBox(inputBgBrush, borderBrush, textPrimaryBrush);
        _pathBox.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        _pathBox.FontSize = 11.5;
        _pathBox.ToolTip = "Full path to .exe, .bat, .cmd, or .ps1 target";
        Grid.SetColumn(_pathBox, 0);
        pathRow.Children.Add(_pathBox);

        var browseButton = new Button
        {
            Content = "Browse...",
            Background = elevatedBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(6, 0, 0, 0),
            Height = 26,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        browseButton.Click += OnBrowseClicked;
        Grid.SetColumn(browseButton, 1);
        pathRow.Children.Add(browseButton);
        fields.Children.Add(pathRow);

        // 3. Optional Arguments
        fields.Children.Add(CreateFieldLabel("Optional Arguments", textPrimaryBrush));
        _argsBox = CreateDarkTextBox(inputBgBrush, borderBrush, textPrimaryBrush);
        _argsBox.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        _argsBox.FontSize = 11.5;
        _argsBox.ToolTip = "Optional command-line flags (e.g. --minimized or --silent)";
        _argsBox.Margin = new Thickness(0, 0, 0, 8);
        fields.Children.Add(_argsBox);

        // 4. Startup Location
        fields.Children.Add(CreateFieldLabel("Startup Location", textPrimaryBrush));
        _locationBox = new ComboBox
        {
            ItemsSource = LocationChoices,
            DisplayMemberPath = nameof(LocationChoice.Label),
            SelectedIndex = 0,
            Height = 26,
            Background = inputBgBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            FontSize = 12
        };
        fields.Children.Add(_locationBox);

        card.Child = fields;
        root.Children.Add(card);

        // Footer: Validation message + Add / Cancel buttons
        var footer = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _validationText = new TextBlock
        {
            Foreground = errorBrush,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 10, 0)
        };
        Grid.SetColumn(_validationText, 0);
        footer.Children.Add(_validationText);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var addButton = new Button
        {
            Content = "Add Startup Entry",
            IsDefault = true,
            Background = primaryBrush,
            Foreground = Brushes.White,
            BorderBrush = primaryBorderBrush,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        addButton.Click += OnAddClicked;

        var cancelButton = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Background = elevatedBrush,
            Foreground = textPrimaryBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(14, 6, 14, 6)
        };

        buttonPanel.Children.Add(addButton);
        buttonPanel.Children.Add(cancelButton);
        Grid.SetColumn(buttonPanel, 1);
        footer.Children.Add(buttonPanel);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;

        Loaded += (_, _) => _nameBox.Focus();
    }

    public string EntryName => _nameBox.Text.Trim();

    public string TargetPath => _pathBox.Text.Trim().Trim('"');

    public string? Arguments => string.IsNullOrWhiteSpace(_argsBox.Text) ? null : _argsBox.Text.Trim();

    public StartupRegistrationLocation SelectedLocation =>
        (_locationBox.SelectedItem as LocationChoice)?.Location ?? StartupRegistrationLocation.CurrentUserRun;

    private void OnBrowseClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Startup Program or Script",
            Filter = "Programs & Scripts (*.exe;*.bat;*.cmd;*.ps1)|*.exe;*.bat;*.cmd;*.ps1|All Files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        _pathBox.Text = dlg.FileName;
        _validationText.Text = string.Empty;

        var currentName = _nameBox.Text.Trim();
        if (string.IsNullOrEmpty(currentName) ||
            string.Equals(currentName, _lastAutoFilledName, StringComparison.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                _nameBox.Text = stem;
                _lastAutoFilledName = stem;
            }
        }
    }

    private void OnAddClicked(object sender, RoutedEventArgs e)
    {
        _validationText.Text = string.Empty;

        var name = EntryName;
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowValidationError("Please enter an App / Entry Name.", _nameBox);
            return;
        }

        var rawPath = TargetPath;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            ShowValidationError("Please choose or enter an Executable / Target Path.", _pathBox);
            return;
        }

        var expandedPath = Environment.ExpandEnvironmentVariables(rawPath);
        if (!File.Exists(expandedPath))
        {
            ShowValidationError("Target file does not exist on disk.", _pathBox);
            return;
        }

        if (SelectedLocation == StartupRegistrationLocation.CurrentUserStartupFolder &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowValidationError("Name contains invalid filename characters for a .lnk shortcut.", _nameBox);
            return;
        }

        DialogResult = true;
        Close();
    }

    private void ShowValidationError(string message, Control focusTarget)
    {
        _validationText.Text = message;
        _validationText.ToolTip = message;
        focusTarget.Focus();
    }

    private static TextBlock CreateFieldLabel(string text, Brush foreground) => new()
    {
        Text = text,
        Foreground = foreground,
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 3)
    };

    private static TextBox CreateDarkTextBox(Brush background, Brush border, Brush foreground) => new()
    {
        Background = background,
        BorderBrush = border,
        Foreground = foreground,
        CaretBrush = foreground,
        Height = 26,
        Padding = new Thickness(6, 2, 6, 2),
        VerticalContentAlignment = VerticalAlignment.Center,
        FontSize = 12
    };

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
