using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Clean dark-themed interactive collision prompt shown when pasting or moving items
/// whose destination names already exist (Replace / Keep Both / Skip / Cancel).
/// </summary>
public sealed class FileConflictDialog : Window
{
    public FileCollisionBehavior? SelectedBehavior { get; private set; }

    private FileConflictDialog(bool isMove, string destinationDirectory, IReadOnlyList<string> conflictingNames)
    {
        Title = isMove ? "Move Conflict — Item(s) Already Exist" : "Copy Conflict — Item(s) Already Exist";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = BrushFromHex("#111622");
        Foreground = BrushFromHex("#F3F4F6");

        var root = new StackPanel { Margin = new Thickness(20) };

        var header = new TextBlock
        {
            Text = conflictingNames.Count == 1
                ? $"'{conflictingNames[0]}' already exists in the destination folder."
                : $"{conflictingNames.Count} item(s) already exist in the destination folder.",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushFromHex("#F9FAFB"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        root.Children.Add(header);

        var destInfo = new TextBlock
        {
            Text = $"Destination: {destinationDirectory}",
            FontSize = 11.5,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = BrushFromHex("#9CA3AF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        root.Children.Add(destInfo);

        var previewBorder = new Border
        {
            Background = BrushFromHex("#1A2130"),
            BorderBrush = BrushFromHex("#2E374A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 14)
        };

        var lines = conflictingNames.Take(5).Select(n => $"• {n}").ToList();
        if (conflictingNames.Count > 5)
        {
            lines.Add($"• … and {conflictingNames.Count - 5} more");
        }

        previewBorder.Child = new TextBlock
        {
            Text = string.Join(Environment.NewLine, lines),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Foreground = BrushFromHex("#FCD34D"),
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(previewBorder);

        var prompt = new TextBlock
        {
            Text = "Choose how to handle these conflicts (applies to all conflicting items in this batch):",
            FontSize = 12,
            Foreground = BrushFromHex("#D1D5DB"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        root.Children.Add(prompt);

        var buttonsPanel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };

        buttonsPanel.Children.Add(CreateActionButton(
            "Replace Existing",
            "#7F1D1D",
            "#DC2626",
            "#FEE2E2",
            () => { SelectedBehavior = FileCollisionBehavior.Overwrite; DialogResult = true; }));

        buttonsPanel.Children.Add(CreateActionButton(
            "Keep Both (Auto-Rename)",
            "#1E3A8A",
            "#3B82F6",
            "#FFFFFF",
            () => { SelectedBehavior = FileCollisionBehavior.AutoRename; DialogResult = true; }));

        buttonsPanel.Children.Add(CreateActionButton(
            "Skip Existing",
            "#252A36",
            "#3B4458",
            "#E5E7EB",
            () => { SelectedBehavior = FileCollisionBehavior.Skip; DialogResult = true; }));

        buttonsPanel.Children.Add(CreateActionButton(
            "Cancel",
            "#1C212D",
            "#333A4B",
            "#9CA3AF",
            () => { SelectedBehavior = null; DialogResult = false; }));

        root.Children.Add(buttonsPanel);
        Content = root;
    }

    public static FileCollisionBehavior? Prompt(
        Window? owner,
        bool isMove,
        string destinationDirectory,
        IReadOnlyList<string> conflictingNames)
    {
        var dlg = new FileConflictDialog(isMove, destinationDirectory, conflictingNames);
        if (owner is not null && owner.IsLoaded)
        {
            dlg.Owner = owner;
        }

        return dlg.ShowDialog() == true ? dlg.SelectedBehavior : null;
    }

    private static Button CreateActionButton(string text, string bgHex, string borderHex, string fgHex, Action onClick)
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
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
}
