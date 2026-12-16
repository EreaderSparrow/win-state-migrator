using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.App.ViewModels;
using WinStateMigrator.App.Views;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly List<PopOutToolWindow> _popOutWindows = [];
    private PopOutToolWindow? _explorerPopOut;
    private PopOutToolWindow? _searchPopOut;
    private MainWindowTrayHost? _trayHost;
    private GridLength _savedTerminalHeight = new(150);
    private bool _exitConfirmedByUser;

    public MainWindow() : this(new MainViewModel())
    {
    }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.TerminalLines.CollectionChanged += TerminalLines_CollectionChanged;
        ApplyWorkspaceLayout();
        SyncCategoryGridSortIndicators();
    }

    private void ScrollTerminalToEnd()
    {
        if (TerminalListBox.Items.Count > 0)
        {
            TerminalListBox.ScrollIntoView(TerminalListBox.Items[TerminalListBox.Items.Count - 1]);
        }
    }

    private void TerminalLines_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _viewModel.IsTerminalExpanded)
        {
            Dispatcher.InvokeAsync(ScrollTerminalToEnd, DispatcherPriority.Background);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedLayoutMode) or nameof(MainViewModel.IsExplorerPoppedOut))
        {
            ApplyWorkspaceLayout();
        }
        else if (e.PropertyName is nameof(MainViewModel.ActiveBackupCategory) or nameof(MainViewModel.SelectedSection))
        {
            SyncCategoryGridSortIndicators();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsTerminalExpanded))
        {
            if (_viewModel.IsTerminalExpanded)
            {
                TerminalSplitterRow.Height = new GridLength(6);
                TerminalPanelRow.MinHeight = 85;
                TerminalPanelRow.Height = _savedTerminalHeight.Value >= 85 ? _savedTerminalHeight : new GridLength(150);
                Dispatcher.InvokeAsync(ScrollTerminalToEnd, DispatcherPriority.Background);
            }
            else
            {
                if (TerminalPanelRow.ActualHeight >= 85)
                {
                    _savedTerminalHeight = new GridLength(TerminalPanelRow.ActualHeight);
                }
                TerminalSplitterRow.Height = new GridLength(0);
                TerminalPanelRow.MinHeight = 0;
                TerminalPanelRow.Height = new GridLength(0);
            }
        }
    }

    private void ApplyWorkspaceLayout()
    {
        var effectiveMode = _viewModel.IsExplorerPoppedOut
            ? WorkspaceLayoutMode.FullList
            : _viewModel.SelectedLayoutMode.Mode;

        // Reset defaults
        CategoryListPane.Visibility = Visibility.Visible;
        DockedCategoryExplorer.Visibility = Visibility.Visible;
        CategoryPaneSplitter.Visibility = Visibility.Visible;

        switch (effectiveMode)
        {
            case WorkspaceLayoutMode.SideBySide:
                SetHorizontalSplit(listOnLeft: true);
                break;

            case WorkspaceLayoutMode.Swapped:
                SetHorizontalSplit(listOnLeft: false);
                break;

            case WorkspaceLayoutMode.TopBottom:
                SetVerticalSplit();
                break;

            case WorkspaceLayoutMode.FullList:
                SplitCol0.Width = new GridLength(1, GridUnitType.Star);
                SplitCol0.MinWidth = 0;
                SplitColSplitter.Width = new GridLength(0);
                SplitCol2.Width = new GridLength(0);
                SplitCol2.MinWidth = 0;
                SplitRow0.Height = new GridLength(1, GridUnitType.Star);
                SplitRow0.MinHeight = 0;
                SplitRowSplitter.Height = new GridLength(0);
                SplitRow2.Height = new GridLength(0);
                SplitRow2.MinHeight = 0;

                Grid.SetColumn(CategoryListPane, 0);
                Grid.SetRow(CategoryListPane, 0);
                DockedCategoryExplorer.Visibility = Visibility.Collapsed;
                CategoryPaneSplitter.Visibility = Visibility.Collapsed;
                break;

            case WorkspaceLayoutMode.FullExplorer:
                SplitCol0.Width = new GridLength(1, GridUnitType.Star);
                SplitCol0.MinWidth = 0;
                SplitColSplitter.Width = new GridLength(0);
                SplitCol2.Width = new GridLength(0);
                SplitCol2.MinWidth = 0;
                SplitRow0.Height = new GridLength(1, GridUnitType.Star);
                SplitRow0.MinHeight = 0;
                SplitRowSplitter.Height = new GridLength(0);
                SplitRow2.Height = new GridLength(0);
                SplitRow2.MinHeight = 0;

                Grid.SetColumn(DockedCategoryExplorer, 0);
                Grid.SetRow(DockedCategoryExplorer, 0);
                CategoryListPane.Visibility = Visibility.Collapsed;
                CategoryPaneSplitter.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void SetHorizontalSplit(bool listOnLeft)
    {
        SplitRow0.Height = new GridLength(1, GridUnitType.Star);
        SplitRow0.MinHeight = 0;
        SplitRowSplitter.Height = new GridLength(0);
        SplitRow2.Height = new GridLength(0);
        SplitRow2.MinHeight = 0;

        SplitCol0.Width = new GridLength(listOnLeft ? 1.1 : 1.0, GridUnitType.Star);
        SplitCol0.MinWidth = 260;
        SplitColSplitter.Width = new GridLength(8);
        SplitCol2.Width = new GridLength(listOnLeft ? 1.0 : 1.1, GridUnitType.Star);
        SplitCol2.MinWidth = 260;

        Grid.SetRow(CategoryListPane, 0);
        Grid.SetRow(DockedCategoryExplorer, 0);
        Grid.SetRow(CategoryPaneSplitter, 0);

        Grid.SetColumn(CategoryListPane, listOnLeft ? 0 : 2);
        Grid.SetColumn(CategoryPaneSplitter, 1);
        Grid.SetColumn(DockedCategoryExplorer, listOnLeft ? 2 : 0);

        CategoryPaneSplitter.Width = 8;
        CategoryPaneSplitter.Height = double.NaN;
        CategoryPaneSplitter.HorizontalAlignment = HorizontalAlignment.Center;
        CategoryPaneSplitter.VerticalAlignment = VerticalAlignment.Stretch;
        CategoryPaneSplitter.ResizeDirection = GridResizeDirection.Columns;
        CategoryPaneSplitter.Cursor = Cursors.SizeWE;
    }

    private void SetVerticalSplit()
    {
        SplitCol0.Width = new GridLength(1, GridUnitType.Star);
        SplitCol0.MinWidth = 0;
        SplitColSplitter.Width = new GridLength(0);
        SplitCol2.Width = new GridLength(0);
        SplitCol2.MinWidth = 0;

        SplitRow0.Height = new GridLength(1.05, GridUnitType.Star);
        SplitRow0.MinHeight = 160;
        SplitRowSplitter.Height = new GridLength(8);
        SplitRow2.Height = new GridLength(1.0, GridUnitType.Star);
        SplitRow2.MinHeight = 160;

        Grid.SetColumn(CategoryListPane, 0);
        Grid.SetColumn(CategoryPaneSplitter, 0);
        Grid.SetColumn(DockedCategoryExplorer, 0);

        Grid.SetRow(CategoryListPane, 0);
        Grid.SetRow(CategoryPaneSplitter, 1);
        Grid.SetRow(DockedCategoryExplorer, 2);

        CategoryPaneSplitter.Height = 8;
        CategoryPaneSplitter.Width = double.NaN;
        CategoryPaneSplitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        CategoryPaneSplitter.VerticalAlignment = VerticalAlignment.Center;
        CategoryPaneSplitter.ResizeDirection = GridResizeDirection.Rows;
        CategoryPaneSplitter.Cursor = Cursors.SizeNS;
    }

    private void FileExplorer_PopOutRequested(object? sender, EventArgs e)
    {
        if (_explorerPopOut is not null)
        {
            _explorerPopOut.Activate();
            return;
        }

        var control = new FileExplorerControl { ShowPopOutButton = false };
        _viewModel.IsExplorerPoppedOut = true;

        var win = new PopOutToolWindow(
            "File Explorer",
            control,
            _viewModel.FileExplorer,
            onReDock: () =>
            {
                _explorerPopOut = null;
                _viewModel.IsExplorerPoppedOut = false;
            },
            width: 960,
            height: 700);

        _explorerPopOut = win;
        _popOutWindows.Add(win);
        win.Closed += (_, _) => _popOutWindows.Remove(win);
        win.Show();
    }

    private void AdvancedSearch_PopOutRequested(object? sender, EventArgs e)
    {
        if (_searchPopOut is not null)
        {
            _searchPopOut.Activate();
            return;
        }

        var control = new AdvancedSearchControl { ShowPopOutButton = false };
        _viewModel.IsSearchPoppedOut = true;

        var win = new PopOutToolWindow(
            "Advanced Search & File Mover",
            control,
            _viewModel.AdvancedSearch,
            onReDock: () =>
            {
                _searchPopOut = null;
                _viewModel.IsSearchPoppedOut = false;
            },
            width: 1100,
            height: 740);

        _searchPopOut = win;
        _popOutWindows.Add(win);
        win.Closed += (_, _) => _popOutWindows.Remove(win);
        win.Show();
    }

    private void CategoryItemsDataGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        SortCategoryGridByMember(e.Column.SortMemberPath);
    }

    internal void SortCategoryGridByMember(string? sortMemberPath)
    {
        var activeCategory = _viewModel.ActiveBackupCategory;
        if (activeCategory is null)
        {
            return;
        }

        var sortCol = sortMemberPath switch
        {
            "Name" => BackupSortColumn.Name,
            "Size" => BackupSortColumn.Size,
            "Date" => BackupSortColumn.Date,
            "Files" => BackupSortColumn.Files,
            "Selected" => BackupSortColumn.Selected,
            _ => BackupSortColumn.Size
        };

        activeCategory.ToggleSort(sortCol);
        SyncCategoryGridSortIndicators();
    }

    internal void SyncCategoryGridSortIndicators()
    {
        if (CategoryItemsDataGrid is null)
        {
            return;
        }

        var activeCategory = _viewModel.ActiveBackupCategory;
        var activeMember = activeCategory?.SortColumn switch
        {
            BackupSortColumn.Name => "Name",
            BackupSortColumn.Size => "Size",
            BackupSortColumn.Date => "Date",
            BackupSortColumn.Files => "Files",
            BackupSortColumn.Selected => "Selected",
            _ => null
        };

        var activeDirection = activeCategory is not null
            ? (activeCategory.SortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending)
            : (ListSortDirection?)null;

        foreach (var col in CategoryItemsDataGrid.Columns)
        {
            col.SortDirection = !string.IsNullOrEmpty(activeMember) &&
                                string.Equals(col.SortMemberPath, activeMember, StringComparison.OrdinalIgnoreCase)
                ? activeDirection
                : null;
        }
    }

    private void CategoryItemRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualAncestor<CheckBox>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        if (sender is DataGridRow { Item: BackupItemNodeViewModel item })
        {
            if (HandleCategoryRowClick(item, e.ClickCount))
            {
                e.Handled = true;
            }
        }
    }

    internal bool HandleCategoryRowClick(BackupItemNodeViewModel item, int clickCount)
    {
        if (clickCount >= 2)
        {
            _viewModel.OpenBackupItemCommand.Execute(item);
            return true;
        }

        if (clickCount == 1)
        {
            _viewModel.HighlightBackupItemCommand.Execute(item);
        }

        return false;
    }

    private void CategoryItemsDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (CategoryItemsDataGrid.SelectedItem is not BackupItemNodeViewModel item)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            _viewModel.OpenBackupItemCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Space)
        {
            item.IsChecked = !item.IsChecked;
            e.Handled = true;
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnsureTrayHostInitialized();
    }

    private MainWindowTrayHost EnsureTrayHostInitialized()
    {
        _trayHost ??= new MainWindowTrayHost(
            onRestoreWindowRequested: RestoreFromSystemTray,
            onRgbLightsOutRequested: () => _viewModel.RgbLighting.LightsOutCommand.Execute(null),
            onExitApplicationRequested: () => App.RequestExplicitApplicationShutdown(0));
        return _trayHost;
    }

    public void RestoreFromSystemTray()
    {
        _trayHost?.HideTrayIcon();

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>
    /// Prompts before exiting if an operation is currently active. Returns false if the user chose
    /// to keep WAOM running so Application.Shutdown() is never invoked.
    /// </summary>
    public bool TryConfirmExplicitExit()
    {
        if (_exitConfirmedByUser || !_viewModel.IsBusy)
        {
            return true;
        }

        var confirm = MessageBox.Show(
            $"An operation ('{_viewModel.CurrentPhase}') is currently running.\n\n" +
            "Exiting WAOM right now will cancel the operation and clean up temporary files and Volume Shadow Copies.\n\n" +
            "Are you sure you want to exit?",
            "Operation in Progress — Confirm Exit",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return false;
        }

        _exitConfirmedByUser = true;
        CancelActiveOperationAndWaitForCleanup();
        return true;
    }

    private void CancelActiveOperationAndWaitForCleanup()
    {
        if (_viewModel.CancelOperationCommand.CanExecute(null))
        {
            _viewModel.CancelOperationCommand.Execute(null);
        }

        // Give the background engine a brief bounded window to dispose VSS snapshots and clean up .part files
        var deadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (_viewModel.IsBusy && DateTime.UtcNow < deadline)
        {
            System.Threading.Thread.Sleep(50);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var appCfg = AppSettingsService.Load();
        var keepAioAlive = appCfg.KeepAioVideoAliveInBackground && _viewModel.RgbLighting.LcdStudio.IsStreaming;

        if (!App.IsExplicitShutdownRequested && (appCfg.CloseButtonMinimizesToTray || keepAioAlive))
        {
            e.Cancel = true;

            foreach (var win in _popOutWindows.ToList())
            {
                win.Close();
            }

            EnsureTrayHostInitialized().ShowTrayIcon();
            Hide();
            LiveTerminalBus.Info(keepAioAlive && !appCfg.CloseButtonMinimizesToTray
                ? "Minimized WAOM to system tray to keep AIO LCD video/GIF streaming alive in background (right-click tray icon → Exit WAOM to quit)."
                : "Minimized WAOM to system tray (click tray icon to reopen, or right-click tray icon → Exit WAOM).");
            return;
        }

        if (_viewModel.IsBusy && !_exitConfirmedByUser)
        {
            if (!TryConfirmExplicitExit())
            {
                e.Cancel = true;
                return;
            }
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ProWindowsSetupService.StopLiveTrayAutoPromoter();
        _trayHost?.Dispose();
        _trayHost = null;

        foreach (var win in _popOutWindows.ToList())
        {
            win.Close();
        }

        _viewModel.TerminalLines.CollectionChanged -= TerminalLines_CollectionChanged;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    internal void DetachForTest()
    {
        _viewModel.TerminalLines.CollectionChanged -= TerminalLines_CollectionChanged;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }
}
