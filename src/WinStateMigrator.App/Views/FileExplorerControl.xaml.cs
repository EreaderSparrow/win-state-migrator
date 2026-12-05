using System.Windows.Controls;
using System.Windows.Input;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

public partial class FileExplorerControl : UserControl
{
    public FileExplorerControl()
    {
        InitializeComponent();
    }

    private void PathInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is FileExplorerViewModel vm)
        {
            vm.GoToEditablePathCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void EntriesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm && vm.SelectedEntry is { IsDirectory: true })
        {
            vm.ActivateEntryCommand.Execute(vm.SelectedEntry);
        }
    }

    private void EntriesListView_KeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter && vm.SelectedEntry is { IsDirectory: true })
        {
            vm.ActivateEntryCommand.Execute(vm.SelectedEntry);
            e.Handled = true;
        }
        else if (e.Key == Key.Back && vm.NavigateUpCommand.CanExecute(null))
        {
            vm.NavigateUpCommand.Execute(null);
            e.Handled = true;
        }
    }
}
