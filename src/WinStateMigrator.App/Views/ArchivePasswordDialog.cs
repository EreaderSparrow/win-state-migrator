using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Dark-themed password prompt for encrypted .7z, .zip, and .rar archives with
/// optional Windows DPAPI encrypted "Remember password for this archive" toggle.
/// </summary>
public sealed class ArchivePasswordDialog : Window
{
    private readonly PasswordBox _passwordBox;
    private readonly TextBox _plainBox;
    private readonly CheckBox _rememberCheck;
    private bool _showPassword;

    public string? EnteredPassword { get; private set; }
    public bool RememberPassword { get; private set; }

    private ArchivePasswordDialog(string archiveDisplayName, string? subtitle, bool showRememberOption)
    {
        Title = "Archive Password Required";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = BrushFromHex("#111622");
        Foreground = BrushFromHex("#F3F4F6");

        var root = new StackPanel { Margin = new Thickness(20) };

        root.Children.Add(new TextBlock
        {
            Text = $"Enter password for '{archiveDisplayName}'",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushFromHex("#F9FAFB"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });

        root.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(subtitle)
                ? "This archive is encrypted. Once unlocked, it stays unlocked for browsing, previewing, copying, and extracting."
                : subtitle,
            FontSize = 11.5,
            Foreground = BrushFromHex("#9CA3AF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var inputGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        _passwordBox = new PasswordBox
        {
            Background = BrushFromHex("#1A2130"),
            BorderBrush = BrushFromHex("#3B4458"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex("#F9FAFB"),
            CaretBrush = BrushFromHex("#F9FAFB"),
            FontSize = 13,
            Padding = new Thickness(10, 7, 10, 7)
        };
        _plainBox = new TextBox
        {
            Background = BrushFromHex("#1A2130"),
            BorderBrush = BrushFromHex("#3B4458"),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex("#F9FAFB"),
            CaretBrush = BrushFromHex("#F9FAFB"),
            FontSize = 13,
            Padding = new Thickness(10, 7, 10, 7),
            Visibility = Visibility.Collapsed
        };

        inputGrid.Children.Add(_passwordBox);
        inputGrid.Children.Add(_plainBox);
        root.Children.Add(inputGrid);

        var showCheck = new CheckBox
        {
            Content = "Show password",
            Foreground = BrushFromHex("#D1D5DB"),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 6)
        };
        showCheck.Checked += (_, _) => ToggleVisibility(true);
        showCheck.Unchecked += (_, _) => ToggleVisibility(false);
        root.Children.Add(showCheck);

        _rememberCheck = new CheckBox
        {
            Content = "Remember password for this archive across restarts (Windows DPAPI encrypted)",
            Foreground = BrushFromHex("#93C5FD"),
            FontSize = 11.5,
            IsChecked = false,
            Visibility = showRememberOption ? Visibility.Visible : Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 14)
        };
        root.Children.Add(_rememberCheck);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = CreateButton("Cancel", "#1C212D", "#333A4B", "#9CA3AF", () =>
        {
            EnteredPassword = null;
            DialogResult = false;
        });
        cancelBtn.IsCancel = true;

        var okBtn = CreateButton("Unlock", "#1E3A8A", "#3B82F6", "#FFFFFF", Commit);
        okBtn.IsDefault = true;

        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(okBtn);
        root.Children.Add(btnPanel);

        Content = root;
        Loaded += (_, _) => _passwordBox.Focus();
    }

    private void ToggleVisibility(bool show)
    {
        _showPassword = show;
        if (show)
        {
            _plainBox.Text = _passwordBox.Password;
            _passwordBox.Visibility = Visibility.Collapsed;
            _plainBox.Visibility = Visibility.Visible;
            _plainBox.Focus();
            _plainBox.CaretIndex = _plainBox.Text.Length;
        }
        else
        {
            _passwordBox.Password = _plainBox.Text;
            _plainBox.Visibility = Visibility.Collapsed;
            _passwordBox.Visibility = Visibility.Visible;
            _passwordBox.Focus();
        }
    }

    private void Commit()
    {
        EnteredPassword = _showPassword ? _plainBox.Text : _passwordBox.Password;
        RememberPassword = _rememberCheck.IsChecked == true;
        DialogResult = true;
    }

    public static string? Prompt(Window? owner, string archiveDisplayName, string? subtitle = null)
    {
        var result = PromptWithRemember(owner, archiveDisplayName, subtitle);
        return result?.Password;
    }

    public static (string Password, bool Remember)? PromptWithRemember(
        Window? owner,
        string archiveDisplayName,
        string? subtitle = null)
    {
        var dlg = new ArchivePasswordDialog(archiveDisplayName, subtitle, showRememberOption: true);
        if (owner is not null && owner.IsLoaded)
        {
            dlg.Owner = owner;
        }
        return dlg.ShowDialog() == true && dlg.EnteredPassword is not null
            ? (dlg.EnteredPassword, dlg.RememberPassword)
            : null;
    }

    /// <summary>
    /// Prompts the user to choose Merge vs. Subfolder-per-Archive when extracting 2+ archive groups
    /// to a chosen destination folder.
    /// </summary>
    public static ArchiveExtractionMode? PromptExtractionMode(
        Window? owner,
        int archiveGroupCount,
        string destinationFolder)
    {
        ArchiveExtractionMode? selected = null;
        var win = new Window
        {
            Title = "Multi-Archive Extraction Mode",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = BrushFromHex("#111622"),
            Foreground = BrushFromHex("#F3F4F6")
        };
        if (owner is not null && owner.IsLoaded) win.Owner = owner;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = $"How should these {archiveGroupCount} archives be extracted?",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushFromHex("#F9FAFB"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Destination: {destinationFolder}",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Foreground = BrushFromHex("#9CA3AF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        root.Children.Add(new TextBlock
        {
            Text = "• Merge All into One Folder — ideal for 2-part game/mod archives that combine into one folder.\n" +
                   "• Separate Subfolder Per Archive — keeps each archive isolated in its own named folder.",
            FontSize = 12,
            Foreground = BrushFromHex("#D1D5DB"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });

        var btns = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(CreateButton("Merge All into One Folder", "#1E3A2F", "#10B981", "#6EE7B7", () =>
        {
            selected = ArchiveExtractionMode.MergeIntoSingleFolder;
            win.DialogResult = true;
        }));
        btns.Children.Add(CreateButton("Separate Subfolder Each", "#1E3A8A", "#3B82F6", "#FFFFFF", () =>
        {
            selected = ArchiveExtractionMode.SubfolderPerArchive;
            win.DialogResult = true;
        }));
        btns.Children.Add(CreateButton("Cancel", "#1C212D", "#333A4B", "#9CA3AF", () =>
        {
            selected = null;
            win.DialogResult = false;
        }));
        root.Children.Add(btns);
        win.Content = root;

        return win.ShowDialog() == true ? selected : null;
    }

    private static Button CreateButton(string text, string bgHex, string borderHex, string fgHex, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Background = BrushFromHex(bgHex),
            BorderBrush = BrushFromHex(borderHex),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex(fgHex),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 4, 0, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
}
