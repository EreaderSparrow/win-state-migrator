using System.Collections.ObjectModel;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class JunkCategoryItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected;

    public JunkCategoryItemViewModel(JunkCategoryScanResult model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = model.SelectedByDefault && model.TotalBytes > 0;
    }

    public JunkCategoryScanResult Model { get; }
    public string Name => Model.Name;
    public string Description => Model.Description;
    public string FileCountText => $"{Model.FileCount:N0} items";
    public string SizeText => ByteSizeFormatter.Format(Model.TotalBytes);
    public string AdminBadge => Model.RequiresAdmin ? "Admin" : "User";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }
}

public sealed class StartupAppItemViewModel : ObservableObject
{
    private readonly Action<StartupAppItemViewModel, bool> _onToggleRequested;
    private bool _isEnabled;

    public StartupAppItemViewModel(StartupAppEntry model, Action<StartupAppItemViewModel, bool> onToggleRequested)
    {
        Model = model;
        _isEnabled = model.IsEnabled;
        _onToggleRequested = onToggleRequested;
    }

    public StartupAppEntry Model { get; }
    public string Name => Model.Name;
    public string Command => Model.Command;
    public string Scope => Model.Scope;
    public string StatusLabel => IsEnabled ? "Enabled" : "Disabled";

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled != value)
            {
                _onToggleRequested(this, value);
            }
        }
    }

    public void SetEnabledConfirmed(bool enabled)
    {
        _isEnabled = enabled;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(StatusLabel));
    }
}

public sealed class PerformanceTweakItemViewModel : ObservableObject
{
    private bool _isSelected;

    public PerformanceTweakItemViewModel(PerformanceTweakInfo model)
    {
        Model = model;
        _isSelected = model.IsRecommendedDefault;
    }

    public PerformanceTweakInfo Model { get; }
    public string Id => Model.Id;
    public string Title => Model.Title;
    public string Category => Model.Category;
    public string Description => Model.Description;
    public string AdminBadge => Model.RequiresAdmin ? "Admin" : "User";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SystemSpeedViewModel : ObservableObject
{
    private readonly MainViewModel _shell;
    private string _junkStatusText = "Click 'Analyze Junk' to scan Temp files, GPU shader caches, browser caches, crash dumps, and Recycle Bin.";
    private string _selectedJunkSizeText = "0 B selected";
    private string _startupStatusText = "Click 'Refresh Startup Apps' to inspect and safely toggle apps that launch when Windows starts.";
    private string _tweakStatusText = "Click 'Apply Recommended Boosts' for 1-click speed & gaming optimizations, or pick individual tweaks below.";

    public SystemSpeedViewModel(MainViewModel shell)
    {
        _shell = shell;
        JunkCategories = [];
        StartupApps = [];
        PerformanceTweaks = new ObservableCollection<PerformanceTweakItemViewModel>(
            SystemSpeedService.AllPerformanceTweaks.Select(t => new PerformanceTweakItemViewModel(t)));
        TweakResults = [];

        AnalyzeJunkCommand = new AsyncRelayCommand(AnalyzeJunkAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        CleanSelectedJunkCommand = new AsyncRelayCommand(CleanSelectedJunkAsync, CanCleanJunk, _shell.HandleUnhandledError);
        RefreshStartupAppsCommand = new AsyncRelayCommand(RefreshStartupAppsAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        ApplySelectedTweaksCommand = new AsyncRelayCommand(ApplySelectedTweaksAsync, () => !_shell.IsBusy && PerformanceTweaks.Any(t => t.IsSelected), _shell.HandleUnhandledError);
        ApplyRecommendedTweaksCommand = new AsyncRelayCommand(ApplyRecommendedTweaksAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        RestorePerformanceDefaultsCommand = new AsyncRelayCommand(RestorePerformanceDefaultsAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
    }

    public ObservableCollection<JunkCategoryItemViewModel> JunkCategories { get; }
    public ObservableCollection<StartupAppItemViewModel> StartupApps { get; }
    public ObservableCollection<PerformanceTweakItemViewModel> PerformanceTweaks { get; }
    public ObservableCollection<PerformanceTweakResult> TweakResults { get; }

    public AsyncRelayCommand AnalyzeJunkCommand { get; }
    public AsyncRelayCommand CleanSelectedJunkCommand { get; }
    public AsyncRelayCommand RefreshStartupAppsCommand { get; }
    public AsyncRelayCommand ApplySelectedTweaksCommand { get; }
    public AsyncRelayCommand ApplyRecommendedTweaksCommand { get; }
    public AsyncRelayCommand RestorePerformanceDefaultsCommand { get; }

    public string JunkStatusText { get => _junkStatusText; private set => SetProperty(ref _junkStatusText, value); }
    public string SelectedJunkSizeText { get => _selectedJunkSizeText; private set => SetProperty(ref _selectedJunkSizeText, value); }
    public string StartupStatusText { get => _startupStatusText; private set => SetProperty(ref _startupStatusText, value); }
    public string TweakStatusText { get => _tweakStatusText; private set => SetProperty(ref _tweakStatusText, value); }

    public void RefreshCommandStates()
    {
        AnalyzeJunkCommand.RaiseCanExecuteChanged();
        CleanSelectedJunkCommand.RaiseCanExecuteChanged();
        RefreshStartupAppsCommand.RaiseCanExecuteChanged();
        ApplySelectedTweaksCommand.RaiseCanExecuteChanged();
        ApplyRecommendedTweaksCommand.RaiseCanExecuteChanged();
        RestorePerformanceDefaultsCommand.RaiseCanExecuteChanged();
    }

    private bool CanCleanJunk() =>
        !_shell.IsBusy && JunkCategories.Any(c => c.IsSelected);

    private void UpdateSelectedJunkSummary()
    {
        var bytes = JunkCategories.Where(c => c.IsSelected).Sum(c => c.Model.TotalBytes);
        SelectedJunkSizeText = $"{ByteSizeFormatter.Format(bytes)} selected to clean";
        CleanSelectedJunkCommand.RaiseCanExecuteChanged();
    }

    public async Task AnalyzeJunkAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Analyzing Junk & Cache Files", async token =>
        {
            var found = await Task.Run(() => SystemSpeedService.ScanJunkCategories(token), token);
            _shell.RunOnUiThread(() =>
            {
                JunkCategories.Clear();
                foreach (var c in found)
                {
                    JunkCategories.Add(new JunkCategoryItemViewModel(c, UpdateSelectedJunkSummary));
                }

                var totalBytes = found.Sum(f => f.TotalBytes);
                var totalFiles = found.Sum(f => f.FileCount);
                JunkStatusText = $"Found {ByteSizeFormatter.Format(totalBytes)} across {totalFiles:N0} safe cache/temp items.";
                UpdateSelectedJunkSummary();
            });
        });
    }

    private async Task CleanSelectedJunkAsync()
    {
        var selected = JunkCategories.Where(c => c.IsSelected).Select(c => c.Model).ToList();
        if (selected.Count == 0) return;

        var totalBytes = ByteSizeFormatter.Format(selected.Sum(s => s.TotalBytes));
        var confirm = MessageBox.Show(
            $"Clean {selected.Count} selected junk/cache category(ies) (~{totalBytes})?\n\n" +
            "Locked files currently in use by Windows or apps will be skipped safely. Browser passwords, history, and bookmarks are NEVER touched.",
            "Confirm Safe Junk Clean",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        await _shell.ExecuteManagedOperationAsync("Cleaning Junk & Caches", async token =>
        {
            var progress = new Progress<string>(msg => _shell.SetStatusPhase("Junk Cleaner", msg));
            var summary = await Task.Run(() => SystemSpeedService.CleanJunkCategories(selected, progress, token), token);
            _shell.RunOnUiThread(() =>
            {
                var msg = $"Freed {ByteSizeFormatter.Format(summary.BytesFreed)} ({summary.FilesDeleted:N0} files deleted, {summary.FilesSkippedLocked:N0} in-use skipped" +
                          (summary.RecycleBinEmptied ? ", Recycle Bin emptied)." : ").");
                JunkStatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Cleaner", msg));
            });
        });

        await AnalyzeJunkAsync();
    }

    public async Task RefreshStartupAppsAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Reading Startup Apps", async _ =>
        {
            var apps = await Task.Run(SystemSpeedService.ListStartupApps);
            _shell.RunOnUiThread(() =>
            {
                StartupApps.Clear();
                foreach (var a in apps)
                {
                    StartupApps.Add(new StartupAppItemViewModel(a, HandleStartupToggle));
                }

                var enabledCount = apps.Count(a => a.IsEnabled);
                StartupStatusText = $"Found {apps.Count} startup app(s) ({enabledCount} currently enabled). Toggle any app off to speed up boot without deleting it.";
            });
        });
    }

    private void HandleStartupToggle(StartupAppItemViewModel item, bool desiredState)
    {
        if (SystemSpeedService.SetStartupAppEnabled(item.Model, desiredState, out var error))
        {
            item.SetEnabledConfirmed(desiredState);
            var msg = $"{(desiredState ? "Enabled" : "Disabled")} startup app '{item.Name}' ({item.Scope}).";
            StartupStatusText = msg;
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Startup", msg));
        }
        else
        {
            item.SetEnabledConfirmed(!desiredState);
            MessageBox.Show(
                $"Could not update '{item.Name}': {error}\n\n(Machine-wide startup apps require running as Administrator — click 'Admin' in the sidebar.)",
                "Startup App Toggle",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async Task ApplyRecommendedTweaksAsync()
    {
        var ids = SystemSpeedService.AllPerformanceTweaks
            .Where(t => t.IsRecommendedDefault)
            .Select(t => t.Id)
            .ToList();
        await ApplyTweaksInternalAsync(ids, "Applying Recommended Speed Boosts");
    }

    private async Task ApplySelectedTweaksAsync()
    {
        var ids = PerformanceTweaks.Where(t => t.IsSelected).Select(t => t.Id).ToList();
        if (ids.Count == 0) return;
        await ApplyTweaksInternalAsync(ids, "Applying Selected Speed Boosts");
    }

    private async Task ApplyTweaksInternalAsync(List<string> ids, string opTitle)
    {
        var confirm = MessageBox.Show(
            $"Apply {ids.Count} Windows performance optimization(s)?\n\n" +
            (_shell.IsElevated
                ? "Running as Administrator — all system & user tweaks will be applied."
                : "Note: Some machine-wide tweaks (Ultimate Performance, HAGS, MMCSS, Power Throttling, NTFS) require Administrator — click 'Admin' in the sidebar first for full effect."),
            "Confirm Performance Boosts",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        TweakResults.Clear();
        await _shell.ExecuteManagedOperationAsync(opTitle, async token =>
        {
            var progress = new Progress<PerformanceTweakResult>(r =>
            {
                _shell.RunOnUiThread(() =>
                {
                    TweakResults.Add(r);
                    _shell.AppendLog(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        r.Succeeded ? AuditSeverity.Success : AuditSeverity.Warning,
                        "SpeedBoost",
                        $"{r.Title}: {r.Detail}"));
                });
            });

            var results = await SystemSpeedService.ApplyPerformanceTweaksAsync(ids, progress, token);
            var ok = results.Count(r => r.Succeeded);
            var warn = results.Count - ok;
            _shell.RunOnUiThread(() =>
            {
                TweakStatusText = warn == 0
                    ? $"Applied {ok} performance boost(s) cleanly! Reboot Windows for HAGS & kernel scheduler tweaks to take full effect."
                    : $"Applied {ok} boost(s), {warn} required Administrator privileges (click 'Admin' in sidebar and retry).";
            });
        });
    }

    private async Task RestorePerformanceDefaultsAsync()
    {
        var confirm = MessageBox.Show(
            "Revert power plan to Balanced and restore Windows performance/scheduler/mouse settings to defaults?",
            "Restore Performance Defaults",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        TweakResults.Clear();
        await _shell.ExecuteManagedOperationAsync("Restoring Performance Defaults", async token =>
        {
            var res = await SystemSpeedService.RestorePerformanceDefaultsAsync(token);
            _shell.RunOnUiThread(() =>
            {
                TweakResults.Add(res);
                TweakStatusText = res.Detail;
            });
        });
    }
}
