using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
    }

    private void BackupItemCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is CheckBox)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: BackupItemNodeViewModel item })
        {
            _viewModel.InspectBackupItemCommand.Execute(item);
        }
    }

    private void RestoreGroupCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is CheckBox)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: RestoreGroupNodeViewModel group })
        {
            _viewModel.InspectRestoreGroupCommand.Execute(group);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
