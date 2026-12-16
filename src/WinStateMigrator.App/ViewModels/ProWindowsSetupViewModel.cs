using System.Collections.ObjectModel;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class ProSetupCategoryFilterChip : ObservableObject
{
    private bool _isSelected;

    public ProSetupCategoryFilterChip(string categoryKey, string label, bool isSelected = false)
    {
        CategoryKey = categoryKey;
        Label = label;
        _isSelected = isSelected;
    }

    public string CategoryKey { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class ProSetupTweakItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected;
    private bool _isCurrentlyActive;
    private string _liveStatusBadge = "Checking...";

    public ProSetupTweakItemViewModel(ProSetupTweakSpec spec, Action onSelectionChanged)
    {
        Spec = spec;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = spec.IsRecommendedDefault;
    }

    public ProSetupTweakSpec Spec { get; }
    public string Id => Spec.Id;
    public string Title => Spec.Title;
    public string Category => Spec.Category;
    public string Description => Spec.Description;
    public bool RequiresAdmin => Spec.RequiresAdmin;
    public bool IsRecommendedDefault => Spec.IsRecommendedDefault;
    public bool RequiresExplorerRestart => Spec.RequiresExplorerRestart;
    public string ScopeBadge => Spec.RequiresAdmin ? "Admin" : "User";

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

    public bool IsCurrentlyActive
    {
        get => _isCurrentlyActive;
        private set
        {
            if (SetProperty(ref _isCurrentlyActive, value))
            {
                OnPropertyChanged(nameof(SingleActionButtonLabel));
            }
        }
    }

    public string LiveStatusBadge
    {
        get => _liveStatusBadge;
        private set => SetProperty(ref _liveStatusBadge, value);
    }

    public string SingleActionButtonLabel => IsCurrentlyActive ? "Revert" : "Enable Now";

    public void UpdateLiveState(ProSetupTweakLiveState state)
    {
        IsCurrentlyActive = state.IsActive;
        LiveStatusBadge = state.StatusBadgeText;
    }
}

public sealed class ProWindowsSetupViewModel : ObservableObject
{
    private readonly MainViewModel _shell;
    private readonly List<ProSetupTweakItemViewModel> _allItems;
    private bool _hasLoadedInitialStates;
    private string _activeCategoryKey = "ALL";
    private bool _autoRestartExplorerWhenNeeded = true;
    private string _headerCounterText = "13 Recommended Fresh-OS Tweaks Pre-Selected";
    private string _statusMessage = "Power-user Windows 11 settings every enthusiast enables on a new PC — toggle any option live or click 'Apply Checked Setup' to configure everything in 1 click.";

    public ProWindowsSetupViewModel(MainViewModel shell)
    {
        _shell = shell;

        _allItems = ProWindowsSetupService.AllTweaks
            .Select(spec => new ProSetupTweakItemViewModel(spec, OnItemSelectionChanged))
            .ToList();

        FilteredTweaks = new ObservableCollection<ProSetupTweakItemViewModel>(_allItems);
        ActionResults = [];

        CategoryFilters =
        [
            new ProSetupCategoryFilterChip("ALL", $"All ({_allItems.Count})", isSelected: true),
            new ProSetupCategoryFilterChip("Taskbar & Menus", "Taskbar & Menus"),
            new ProSetupCategoryFilterChip("File Explorer", "File Explorer"),
            new ProSetupCategoryFilterChip("Gaming & Input", "Gaming & Input"),
            new ProSetupCategoryFilterChip("Boot & OS Polish", "Boot & OS Polish")
        ];

        ApplyCheckedTweaksCommand = new AsyncRelayCommand(
            ApplyCheckedTweaksAsync,
            () => !_shell.IsBusy && _allItems.Any(i => i.IsSelected),
            _shell.HandleUnhandledError);

        RestoreStockDefaultsCommand = new AsyncRelayCommand(
            RestoreStockDefaultsAsync,
            () => !_shell.IsBusy,
            _shell.HandleUnhandledError);

        RefreshLiveStatesCommand = new AsyncRelayCommand(
            RefreshLiveStatesAsync,
            () => !_shell.IsBusy,
            _shell.HandleUnhandledError);

        RestartExplorerCommand = new AsyncRelayCommand(
            RestartExplorerNowAsync,
            () => !_shell.IsBusy,
            _shell.HandleUnhandledError);

        ToggleSingleTweakCommand = new AsyncRelayCommand<ProSetupTweakItemViewModel>(
            ToggleSingleTweakAsync,
            item => item is not null && !_shell.IsBusy,
            _shell.HandleUnhandledError);

        SelectCategoryFilterCommand = new RelayCommand(p =>
        {
            if (p is ProSetupCategoryFilterChip chip)
            {
                _activeCategoryKey = chip.CategoryKey;
                foreach (var c in CategoryFilters)
                {
                    c.IsSelected = ReferenceEquals(c, chip);
                }
                RebuildFilteredTweaks();
            }
        });

        SelectRecommendedCommand = new RelayCommand(() =>
        {
            foreach (var item in _allItems)
            {
                item.IsSelected = item.IsRecommendedDefault;
            }
            UpdateHeaderCounter();
        }, () => !_shell.IsBusy);

        SelectAllCommand = new RelayCommand(() =>
        {
            foreach (var item in _allItems)
            {
                item.IsSelected = true;
            }
            UpdateHeaderCounter();
        }, () => !_shell.IsBusy);

        ClearSelectionCommand = new RelayCommand(() =>
        {
            foreach (var item in _allItems)
            {
                item.IsSelected = false;
            }
            UpdateHeaderCounter();
        }, () => !_shell.IsBusy);

        UpdateHeaderCounter();
    }

    public ObservableCollection<ProSetupCategoryFilterChip> CategoryFilters { get; }
    public ObservableCollection<ProSetupTweakItemViewModel> FilteredTweaks { get; }
    public ObservableCollection<ProSetupActionResult> ActionResults { get; }

    public AsyncRelayCommand ApplyCheckedTweaksCommand { get; }
    public AsyncRelayCommand RestoreStockDefaultsCommand { get; }
    public AsyncRelayCommand RefreshLiveStatesCommand { get; }
    public AsyncRelayCommand RestartExplorerCommand { get; }
    public AsyncRelayCommand<ProSetupTweakItemViewModel> ToggleSingleTweakCommand { get; }
    public RelayCommand SelectCategoryFilterCommand { get; }
    public RelayCommand SelectRecommendedCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }

    public bool HasActionResults => ActionResults.Count > 0;

    public bool AutoRestartExplorerWhenNeeded
    {
        get => _autoRestartExplorerWhenNeeded;
        set => SetProperty(ref _autoRestartExplorerWhenNeeded, value);
    }

    public string HeaderCounterText
    {
        get => _headerCounterText;
        private set => SetProperty(ref _headerCounterText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ApplyButtonLabel => $"⚡ Apply Checked Setup ({_allItems.Count(i => i.IsSelected)})";

    public void OnSectionActivated()
    {
        if (!_hasLoadedInitialStates)
        {
            _hasLoadedInitialStates = true;
            _ = RefreshLiveStatesAsync();
        }
    }

    public void RefreshCommandStates()
    {
        ApplyCheckedTweaksCommand?.RaiseCanExecuteChanged();
        RestoreStockDefaultsCommand?.RaiseCanExecuteChanged();
        RefreshLiveStatesCommand?.RaiseCanExecuteChanged();
        RestartExplorerCommand?.RaiseCanExecuteChanged();
        ToggleSingleTweakCommand?.RaiseCanExecuteChanged();
        SelectRecommendedCommand?.RaiseCanExecuteChanged();
        SelectAllCommand?.RaiseCanExecuteChanged();
        ClearSelectionCommand?.RaiseCanExecuteChanged();
    }

    private void OnItemSelectionChanged()
    {
        UpdateHeaderCounter();
        ApplyCheckedTweaksCommand?.RaiseCanExecuteChanged();
    }

    private void RebuildFilteredTweaks()
    {
        FilteredTweaks.Clear();
        foreach (var item in _allItems)
        {
            if (_activeCategoryKey == "ALL" ||
                item.Category.Equals(_activeCategoryKey, StringComparison.OrdinalIgnoreCase))
            {
                FilteredTweaks.Add(item);
            }
        }
    }

    private void UpdateHeaderCounter()
    {
        int selectedCount = _allItems.Count(i => i.IsSelected);
        int activeCount = _allItems.Count(i => i.IsCurrentlyActive);
        HeaderCounterText = _hasLoadedInitialStates
            ? $"{activeCount} of {_allItems.Count} Active on This PC  •  {selectedCount} Checked for 1-Click Apply"
            : $"{selectedCount} Recommended Fresh-OS Tweaks Pre-Selected";
        OnPropertyChanged(nameof(ApplyButtonLabel));
    }

    public async Task RefreshLiveStatesAsync()
    {
        await Task.Run(ProWindowsSetupService.EnsureInitialBaselineCaptured);
        var liveStates = await Task.Run(ProWindowsSetupService.QueryAllLiveStates);
        var map = liveStates.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var item in _allItems)
        {
            if (map.TryGetValue(item.Id, out var st))
            {
                item.UpdateLiveState(st);
            }
        }

        _hasLoadedInitialStates = true;
        UpdateHeaderCounter();
    }

    private async Task ApplyCheckedTweaksAsync()
    {
        var selectedIds = _allItems.Where(i => i.IsSelected).Select(i => i.Id).ToList();
        if (selectedIds.Count == 0) return;

        ActionResults.Clear();
        OnPropertyChanged(nameof(HasActionResults));

        await _shell.ExecuteManagedOperationAsync("Applying Pro Windows Setup Tweaks", async token =>
        {
            var progress = new Progress<ProSetupActionResult>(r =>
            {
                _shell.RunOnUiThread(() =>
                {
                    ActionResults.Add(r);
                    OnPropertyChanged(nameof(HasActionResults));
                    _shell.SetStatusPhase("Pro OS Setup", r.Title);
                });
            });

            var results = await ProWindowsSetupService.ApplyTweaksAsync(
                selectedIds,
                enable: true,
                restartExplorerIfNeeded: AutoRestartExplorerWhenNeeded,
                progress: progress,
                cancellationToken: token);

            var okCount = results.Count(r => r.Succeeded);
            var warnCount = results.Count - okCount;
            var msg = warnCount == 0
                ? $"Applied {okCount} Pro Windows Setup tweak(s) cleanly!"
                : $"Applied {okCount} tweak(s) ({warnCount} skipped/admin required).";

            _shell.RunOnUiThread(() =>
            {
                StatusMessage = msg;
                _shell.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    warnCount == 0 ? AuditSeverity.Success : AuditSeverity.Warning,
                    "Pro OS Setup",
                    msg));
            });
        });

        await RefreshLiveStatesAsync();
    }

    private async Task ToggleSingleTweakAsync(ProSetupTweakItemViewModel? item)
    {
        if (item is null) return;

        bool targetEnable = !item.IsCurrentlyActive;
        bool shouldRestartExplorer = AutoRestartExplorerWhenNeeded && item.RequiresExplorerRestart;

        ProSetupActionResult? singleResult = null;
        await _shell.ExecuteManagedOperationAsync($"{(targetEnable ? "Enabling" : "Reverting")} {item.Title}", async _ =>
        {
            singleResult = await Task.Run(() =>
            {
                var res = ProWindowsSetupService.SetSingleTweakState(item.Id, targetEnable);
                if (res.Succeeded && shouldRestartExplorer)
                {
                    ProWindowsSetupService.RestartWindowsExplorerCleanly();
                }
                return res;
            });
        });

        if (singleResult is not null)
        {
            ActionResults.Insert(0, singleResult);
            while (ActionResults.Count > 25) ActionResults.RemoveAt(ActionResults.Count - 1);
            OnPropertyChanged(nameof(HasActionResults));

            StatusMessage = singleResult.Detail;
            _shell.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                singleResult.Succeeded ? AuditSeverity.Success : AuditSeverity.Warning,
                "Pro OS Setup",
                $"{singleResult.Title}: {singleResult.Detail}"));
        }

        await RefreshLiveStatesAsync();
    }

    private async Task RestoreStockDefaultsAsync()
    {
        var confirm = MessageBox.Show(
            "Revert all Pro OS Setup tweaks (Classic Right-Click Menu, Tray Icon Promotion, File Extensions, Hidden Files, 1:1 Raw Mouse, etc.) back to factory stock Windows 11 defaults?",
            "Restore Stock Windows Defaults",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        ActionResults.Clear();
        OnPropertyChanged(nameof(HasActionResults));

        var allIds = _allItems.Select(i => i.Id).ToList();
        await _shell.ExecuteManagedOperationAsync("Restoring Stock Windows 11 Defaults", async token =>
        {
            var progress = new Progress<ProSetupActionResult>(r =>
            {
                _shell.RunOnUiThread(() =>
                {
                    ActionResults.Add(r);
                    OnPropertyChanged(nameof(HasActionResults));
                });
            });

            var results = await ProWindowsSetupService.ApplyTweaksAsync(
                allIds,
                enable: false,
                restartExplorerIfNeeded: AutoRestartExplorerWhenNeeded,
                progress: progress,
                cancellationToken: token);

            var okCount = results.Count(r => r.Succeeded);
            var msg = $"Reverted {okCount} setting(s) back to stock Windows 11 defaults.";
            _shell.RunOnUiThread(() =>
            {
                StatusMessage = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Info, "Pro OS Setup", msg));
            });
        });

        await RefreshLiveStatesAsync();
    }

    private async Task RestartExplorerNowAsync()
    {
        await _shell.ExecuteManagedOperationAsync("Restarting Windows Explorer", async _ =>
        {
            await Task.Run(ProWindowsSetupService.RestartWindowsExplorerCleanly);
            _shell.RunOnUiThread(() =>
            {
                StatusMessage = "Restarted Windows Explorer cleanly — taskbar and right-click context menu refreshed.";
            });
        });

        await RefreshLiveStatesAsync();
    }
}
