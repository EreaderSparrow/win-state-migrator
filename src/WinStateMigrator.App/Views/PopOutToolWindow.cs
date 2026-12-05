using System.Windows;
using System.Windows.Media;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Detachable native WPF tool window (Owner = null) so users can drag panes onto
/// secondary monitors or snap them using Windows 11 Snap Layouts, and re-dock on close.
/// </summary>
public sealed class PopOutToolWindow : Window
{
    private readonly Action _onReDock;

    public PopOutToolWindow(string title, UIElement content, object dataContext, Action onReDock, double width = 900, double height = 680)
    {
        _onReDock = onReDock;
        Title = $"WinState Migrator — {title}";
        Width = width;
        Height = height;
        MinWidth = 480;
        MinHeight = 360;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x15, 0x1C));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Owner = null; // Preserves native Windows 11 Snap Layouts & independent multi-monitor dragging

        DataContext = dataContext;
        Content = content;
    }

    protected override void OnClosed(EventArgs e)
    {
        Content = null;
        DataContext = null;
        base.OnClosed(e);
        _onReDock();
    }
}
