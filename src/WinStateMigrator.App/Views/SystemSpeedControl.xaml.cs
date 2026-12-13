using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

public partial class SystemSpeedControl : UserControl
{
    public SystemSpeedControl()
    {
        InitializeComponent();
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            StartupTabItem.IsSelected)
        {
            StartupSearchBox.Focus();
            StartupSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void StartupSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is SystemSpeedViewModel vm)
        {
            if (vm.ClearStartupSearchCommand.CanExecute(null))
            {
                vm.ClearStartupSearchCommand.Execute(null);
            }

            StartupAppsDataGrid.Focus();
            e.Handled = true;
        }
    }

    private void StartupAppsDataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row is not null)
        {
            row.IsSelected = true;
            if (row.Item is StartupAppItemViewModel item && DataContext is SystemSpeedViewModel vm)
            {
                vm.SelectedStartupApp = item;
            }
        }
    }

    private void StartupAppsDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space &&
            FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) is null &&
            DataContext is SystemSpeedViewModel vm &&
            vm.ToggleStartupItemCommand.CanExecute(vm.SelectedStartupApp))
        {
            vm.ToggleStartupItemCommand.Execute(vm.SelectedStartupApp);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }
}
