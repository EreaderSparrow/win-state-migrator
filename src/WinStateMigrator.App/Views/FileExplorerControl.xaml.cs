using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

public partial class FileExplorerControl : UserControl
{
    private FileExplorerViewModel? _subscribedVm;
    private bool _handlingRenameFocusLoss;
    private bool _isSyncingListBoxSelection;

    public FileExplorerControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        IsVisibleChanged += OnControlIsVisibleChanged;
    }

    public event EventHandler? PopOutRequested;

    public bool ShowPopOutButton
    {
        get => PopOutButton.Visibility == Visibility.Visible;
        set => PopOutButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UnsubscribeFromViewModel();

        if (e.NewValue is FileExplorerViewModel vm)
        {
            SubscribeToViewModel(vm);
            if (IsVisible)
            {
                vm.EnsureInitialized();
                SyncActiveListBoxSelectionFromViewModel();
            }
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm)
        {
            if (!ReferenceEquals(_subscribedVm, vm))
            {
                UnsubscribeFromViewModel();
                SubscribeToViewModel(vm);
            }

            if (IsVisible)
            {
                vm.EnsureInitialized();
                SyncActiveListBoxSelectionFromViewModel();
            }
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeFromViewModel();
    }

    private void OnControlIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is FileExplorerViewModel vm)
        {
            vm.EnsureInitialized();
            SyncActiveListBoxSelectionFromViewModel();
        }
    }

    private void SubscribeToViewModel(FileExplorerViewModel vm)
    {
        _subscribedVm = vm;
        _subscribedVm.ScrollEntryIntoViewRequested += OnScrollEntryIntoViewRequested;
        _subscribedVm.SelectionSyncRequested += OnSelectionSyncRequested;
    }

    private void UnsubscribeFromViewModel()
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.ScrollEntryIntoViewRequested -= OnScrollEntryIntoViewRequested;
            _subscribedVm.SelectionSyncRequested -= OnSelectionSyncRequested;
            _subscribedVm = null;
        }
    }

    private void OnSelectionSyncRequested(object? sender, EventArgs e)
    {
        SyncActiveListBoxSelectionFromViewModel();
    }

    private void OnScrollEntryIntoViewRequested(object? sender, FileEntryViewModel entry)
    {
        var listBox = GetActiveListBox();
        if (listBox is null)
        {
            return;
        }

        listBox.ScrollIntoView(entry);
        listBox.UpdateLayout();
    }

    private ListBox? GetActiveListBox()
    {
        if (CompactListBox.IsVisible) return CompactListBox;
        if (DetailedListBox.IsVisible) return DetailedListBox;
        if (TilesListBox.IsVisible) return TilesListBox;
        return null;
    }

    private void SyncActiveListBoxSelectionFromViewModel()
    {
        var listBox = GetActiveListBox();
        if (listBox is not null && DataContext is FileExplorerViewModel vm)
        {
            SyncListBoxSelectionFromViewModel(listBox, vm);
        }
    }

    private void SyncListBoxSelectionFromViewModel(ListBox listBox, FileExplorerViewModel vm)
    {
        if (_isSyncingListBoxSelection || !listBox.IsVisible)
        {
            return;
        }

        _isSyncingListBoxSelection = true;
        try
        {
            var desired = vm.Entries.Where(entry => entry.IsSelected).ToList();
            if (desired.Count == 0)
            {
                if (listBox.SelectedItems.Count > 0)
                {
                    listBox.SelectedItems.Clear();
                }

                listBox.SelectedItem = null;
            }
            else if (desired.Count == 1)
            {
                if (listBox.SelectedItems.Count != 1 || !ReferenceEquals(listBox.SelectedItem, desired[0]))
                {
                    listBox.SelectedItem = desired[0];
                }
            }
            else if (desired.Count == vm.Entries.Count)
            {
                listBox.SelectAll();
            }
            else if (desired.Count == vm.Entries.Count - 1 &&
                     vm.Entries.Count > 1 &&
                     vm.Entries[0].IsParentLink &&
                     !desired.Contains(vm.Entries[0]))
            {
                listBox.SelectAll();
                listBox.SelectedItems.Remove(vm.Entries[0]);
            }
            else
            {
                var desiredSet = new HashSet<FileEntryViewModel>(desired);
                for (var i = listBox.SelectedItems.Count - 1; i >= 0; i--)
                {
                    if (listBox.SelectedItems[i] is FileEntryViewModel current && !desiredSet.Contains(current))
                    {
                        listBox.SelectedItems.Remove(current);
                    }
                }

                var existingSet = new HashSet<FileEntryViewModel>(listBox.SelectedItems.OfType<FileEntryViewModel>());
                if (existingSet.Count == 0 &&
                    vm.SelectedEntry is not null &&
                    desiredSet.Contains(vm.SelectedEntry))
                {
                    listBox.SelectedItems.Add(vm.SelectedEntry);
                    existingSet.Add(vm.SelectedEntry);
                }

                foreach (var entry in desired)
                {
                    if (!existingSet.Contains(entry))
                    {
                        listBox.SelectedItems.Add(entry);
                    }
                }
            }
        }
        finally
        {
            _isSyncingListBoxSelection = false;
        }
    }

    private void EntriesListBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ListBox listBox && listBox.IsVisible && DataContext is FileExplorerViewModel vm)
        {
            SyncListBoxSelectionFromViewModel(listBox, vm);
            if (vm.SelectedEntry is not null)
            {
                listBox.ScrollIntoView(vm.SelectedEntry);
            }
        }
    }

    private void EntriesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingListBoxSelection ||
            sender is not ListBox listBox ||
            !listBox.IsVisible ||
            DataContext is not FileExplorerViewModel vm ||
            vm.IsSuppressingSelectionSync)
        {
            return;
        }

        var selectedItems = listBox.SelectedItems
            .OfType<FileEntryViewModel>()
            .ToList();
        var primary = listBox.SelectedItem as FileEntryViewModel;
        vm.SyncSelectionFromListBox(selectedItems, primary);
    }

    private void PopOutButton_Click(object sender, RoutedEventArgs e)
    {
        PopOutRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PathInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is FileExplorerViewModel vm)
        {
            vm.GoToEditablePathCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ClearFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm)
        {
            vm.FilterText = string.Empty;
        }

        FilterBox.Focus();
    }

    private void EntriesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            sender is not ListBox listBox ||
            DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(listBox, e.OriginalSource as DependencyObject) is ListBoxItem item &&
            item.DataContext is FileEntryViewModel entry &&
            !entry.IsRenaming)
        {
            vm.ActivateEntryCommand.Execute(entry);
            e.Handled = true;
        }
    }

    private void EntriesListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox || DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        var container = ItemsControl.ContainerFromElement(listBox, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is FileEntryViewModel entry)
        {
            if (!entry.IsSelected)
            {
                listBox.SelectedItems.Clear();
                listBox.SelectedItems.Add(entry);
                listBox.SelectedItem = entry;
            }

            container.Focus();
        }
        else
        {
            listBox.SelectedItems.Clear();
            vm.ClearSelectionCommand.Execute(null);
            listBox.Focus();
        }

        // Preserve existing multi-selection when right-clicking an already-selected item;
        // ContextMenu still opens on MouseRightButtonUp.
        e.Handled = true;
    }

    private void EntriesListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm)
        {
            vm.RefreshCommandStates();
        }
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;

        // Ctrl+H toggles hidden & system items anywhere inside the explorer control
        if (e.Key == Key.H && modifiers == ModifierKeys.Control)
        {
            vm.ToggleHiddenCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Never intercept typing/editing shortcuts when focus is inside a TextBox
        if (Keyboard.FocusedElement is TextBoxBase)
        {
            return;
        }

        var inFileList = IsFocusInsideFileList(Keyboard.FocusedElement as DependencyObject);

        if (e.Key == Key.N && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (vm.NewFolderCommand.CanExecute(null))
            {
                vm.NewFolderCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.System && e.SystemKey == Key.Enter && modifiers == ModifierKeys.Alt)
        {
            if (vm.PropertiesCommand.CanExecute(null))
            {
                vm.PropertiesCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (!inFileList)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F2 when modifiers == ModifierKeys.None:
                if (vm.BeginRenameCommand.CanExecute(null))
                {
                    vm.BeginRenameCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Delete when modifiers == ModifierKeys.Shift:
                if (vm.DeletePermanentlyCommand.CanExecute(null))
                {
                    vm.DeletePermanentlyCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Delete when modifiers == ModifierKeys.None:
                if (vm.DeleteToRecycleBinCommand.CanExecute(null))
                {
                    vm.DeleteToRecycleBinCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.C when modifiers == ModifierKeys.Control:
                if (vm.CopyEntriesCommand.CanExecute(null))
                {
                    vm.CopyEntriesCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.X when modifiers == ModifierKeys.Control:
                if (vm.CutEntriesCommand.CanExecute(null))
                {
                    vm.CutEntriesCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.V when modifiers == ModifierKeys.Control:
                if (vm.PasteEntriesCommand.CanExecute(null))
                {
                    vm.PasteEntriesCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.D when modifiers == ModifierKeys.Control:
                if (vm.DuplicateEntriesCommand.CanExecute(null))
                {
                    vm.DuplicateEntriesCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.A when modifiers == ModifierKeys.Control:
                if (vm.SelectAllCommand.CanExecute(null))
                {
                    vm.SelectAllCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Enter when modifiers == ModifierKeys.None:
                if (vm.SelectedEntry is not null && !vm.SelectedEntry.IsRenaming)
                {
                    vm.ActivateEntryCommand.Execute(vm.SelectedEntry);
                    e.Handled = true;
                }
                break;

            case Key.Back when modifiers == ModifierKeys.None:
                if (vm.NavigateUpCommand.CanExecute(null))
                {
                    vm.NavigateUpCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Escape when modifiers == ModifierKeys.None:
                if (vm.HasSelection)
                {
                    vm.ClearSelectionCommand.Execute(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private bool IsFocusInsideFileList(DependencyObject? focused)
    {
        var current = focused;
        while (current is not null)
        {
            if (ReferenceEquals(current, CompactListBox) ||
                ReferenceEquals(current, DetailedListBox) ||
                ReferenceEquals(current, TilesListBox))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    // ─── Inline Rename TextBox Lifecycle ──────────────────────────────────────

    private void InlineRenameTextBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            ScheduleRenameBoxFocus(tb);
        }
    }

    private void InlineRenameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible)
        {
            ScheduleRenameBoxFocus(tb);
        }
    }

    private static void ScheduleRenameBoxFocus(TextBox tb)
    {
        if (tb.DataContext is not FileEntryViewModel { IsRenaming: true } entry)
        {
            return;
        }

        _ = tb.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!tb.IsVisible || !entry.IsRenaming)
            {
                return;
            }

            tb.Focus();
            Keyboard.Focus(tb);

            var text = tb.Text ?? string.Empty;
            if (!entry.IsDirectory)
            {
                var lastDot = text.LastIndexOf('.');
                if (lastDot > 0)
                {
                    tb.Select(0, lastDot);
                    return;
                }
            }

            tb.SelectAll();
        });
    }

    private void InlineRenameTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb ||
            tb.DataContext is not FileEntryViewModel entry ||
            DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.CommitRenameCommand.Execute(entry);
            e.Handled = true;
            GetActiveListBox()?.Focus();
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelRenameCommand.Execute(entry);
            e.Handled = true;
            GetActiveListBox()?.Focus();
        }
    }

    private void InlineRenameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_handlingRenameFocusLoss ||
            sender is not TextBox tb ||
            tb.DataContext is not FileEntryViewModel entry ||
            !entry.IsRenaming ||
            DataContext is not FileExplorerViewModel vm)
        {
            return;
        }

        _handlingRenameFocusLoss = true;
        try
        {
            vm.CommitRenameCommand.Execute(entry);
        }
        finally
        {
            _handlingRenameFocusLoss = false;
        }
    }
}
