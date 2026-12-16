using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

public partial class DevQaDiagnosticsControl : UserControl
{
    private DevQaDiagnosticsViewModel? _vm;

    public DevQaDiagnosticsControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Unsubscribe();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unsubscribe();
        if (e.NewValue is DevQaDiagnosticsViewModel vm)
        {
            _vm = vm;
            _vm.TerminalLines.CollectionChanged += TerminalLines_CollectionChanged;
        }
    }

    private void Unsubscribe()
    {
        if (_vm is not null)
        {
            _vm.TerminalLines.CollectionChanged -= TerminalLines_CollectionChanged;
            _vm = null;
        }
    }

    private void TerminalLines_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && QaTerminalListBox.Items.Count > 0)
        {
            Dispatcher.InvokeAsync(
                () => QaTerminalListBox.ScrollIntoView(QaTerminalListBox.Items[^1]),
                DispatcherPriority.Background);
        }
    }
}
