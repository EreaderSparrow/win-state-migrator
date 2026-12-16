using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.App.Views;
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
    private bool _isToggling;

    public StartupAppItemViewModel(StartupAppEntry entry, Action<StartupAppItemViewModel, bool> onToggleRequested)
    {
        Entry = entry;
        _isEnabled = entry.IsEnabled;
        _onToggleRequested = onToggleRequested;
    }

    public StartupAppEntry Entry { get; private set; }
    public StartupAppEntry Model => Entry;
    public string Name => Entry.Name;
    public string Publisher => Entry.Publisher;
    public string SourceBadge => Entry.SourceBadge;
    public StartupSourceType SourceType => Entry.SourceType;
    public string Scope => Entry.Scope;
    public string Command => Entry.Command;
    public string? TargetFilePath => Entry.TargetFilePath;
    public string RawEntryName => Entry.RawEntryName;
    public string RegistryKeyPath => Entry.RegistryKeyPath;
    public string? ShortcutFilePath => Entry.ShortcutFilePath;
    public bool RequiresAdmin => Entry.RequiresAdmin;
    public bool IsPolicyLocked => Entry.IsPolicyLocked;
    public bool CanToggle => !IsPolicyLocked;
    public bool CanDelete => !IsPolicyLocked && SourceType != StartupSourceType.UwpStore;

    public string SourceBadgeBgHex => SourceType switch
    {
        StartupSourceType.Registry => "#1E3A5F",
        StartupSourceType.UwpStore => "#312352",
        StartupSourceType.StartupFolder => "#163A2C",
        StartupSourceType.ScheduledTask => "#3E2E14",
        _ => "#1E3A5F"
    };

    public string SourceBadgeFgHex => SourceType switch
    {
        StartupSourceType.Registry => "#93C5FD",
        StartupSourceType.UwpStore => "#C4B5FD",
        StartupSourceType.StartupFolder => "#6EE7B7",
        StartupSourceType.ScheduledTask => "#FCD34D",
        _ => "#93C5FD"
    };

    public string StatusLabel => IsPolicyLocked
        ? "Policy Locked"
        : (IsEnabled ? "Enabled" : "Disabled");

    public string ToggleMenuHeader => IsEnabled ? "Disable Startup Entry" : "Enable Startup Entry";

    public string LocationTooltip
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine(Name);
            if (!string.IsNullOrWhiteSpace(RawEntryName))
            {
                sb.AppendLine($"Entry: {RawEntryName}");
            }

            if (!string.IsNullOrWhiteSpace(ShortcutFilePath))
            {
                sb.AppendLine($"Shortcut: {ShortcutFilePath}");
            }
            else if (!string.IsNullOrWhiteSpace(RegistryKeyPath))
            {
                sb.AppendLine($"Location: {RegistryKeyPath}");
            }

            if (!string.IsNullOrWhiteSpace(TargetFilePath))
            {
                sb.AppendLine($"Target: {TargetFilePath}");
            }

            if (IsPolicyLocked)
            {
                sb.Append("Managed by Group Policy (locked).");
            }

            return sb.ToString().TrimEnd();
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!CanToggle || _isToggling)
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    OnPropertyChanged(nameof(IsEnabled));
                    OnPropertyChanged(nameof(StatusLabel));
                    OnPropertyChanged(nameof(ToggleMenuHeader));
                });
                return;
            }

            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            _isToggling = true;
            OnPropertyChanged(nameof(IsEnabled));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(ToggleMenuHeader));
            _onToggleRequested(this, value);
        }
    }

    public void ConfirmToggleSuccess(bool enabled)
    {
        _isToggling = false;
        _isEnabled = enabled;
        Entry = Entry with { IsEnabled = enabled };
        OnPropertyChanged(nameof(Entry));
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(ToggleMenuHeader));
    }

    public void RevertToggle(bool previousEnabled)
    {
        _isToggling = false;
        _isEnabled = previousEnabled;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(ToggleMenuHeader));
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
    public static IReadOnlyList<string> StartupSourceFilters { get; } =
    [
        "All Sources",
        "Registry",
        "UWP / Store",
        "Startup Folder",
        "Scheduled Task",
        "Enabled Only",
        "Disabled Only"
    ];

    private readonly MainViewModel _shell;
    private readonly List<StartupAppItemViewModel> _allStartupApps = [];
    private bool _hasAutoLoadedStartup;

    private string _junkStatusText = "Click 'Analyze Junk' to scan Temp files, GPU shader caches, browser caches, crash dumps, and Recycle Bin.";
    private string _selectedJunkSizeText = "0 B selected";
    private string _startupStatusText = "Inspect and toggle Windows startup items across Registry, Microsoft Store / UWP, Startup Folders, and Logon Scheduled Tasks.";
    private string _startupSummaryText = "Click 'Scan / Refresh' to load startup items from Registry, UWP / Store, Startup Folders & Logon Tasks.";
    private string _startupSearchText = string.Empty;
    private string _selectedStartupSourceFilter = "All Sources";
    private StartupAppItemViewModel? _selectedStartupApp;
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
        AddStartupEntryCommand = new AsyncRelayCommand(AddStartupEntryAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);

        ToggleStartupItemCommand = new RelayCommand(
            p => ToggleStartupItem(p),
            p => ResolveTargetStartupItem(p) is { CanToggle: true });
        OpenFileLocationCommand = new RelayCommand(
            p => OpenFileLocation(p),
            p => ResolveTargetStartupItem(p) is not null);
        OpenFilePropertiesCommand = new RelayCommand(
            p => OpenFileProperties(p),
            p => ResolveTargetStartupItem(p) is not null);
        CopyStartupCommandPathCommand = new RelayCommand(
            p => CopyStartupCommandPath(p),
            p => ResolveTargetStartupItem(p) is not null);
        DeleteStartupEntryCommand = new RelayCommand(
            p => TriggerDeleteStartupEntry(p),
            p => !_shell.IsBusy && ResolveTargetStartupItem(p) is { CanDelete: true });
        ClearStartupSearchCommand = new RelayCommand(
            ClearStartupSearch,
            () => !string.IsNullOrEmpty(StartupSearchText) ||
                  !string.Equals(SelectedStartupSourceFilter, "All Sources", StringComparison.Ordinal));

        ApplySelectedTweaksCommand = new AsyncRelayCommand(ApplySelectedTweaksAsync, () => !_shell.IsBusy && PerformanceTweaks.Any(t => t.IsSelected), _shell.HandleUnhandledError);
        ApplyRecommendedTweaksCommand = new AsyncRelayCommand(ApplyRecommendedTweaksAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        RestorePerformanceDefaultsCommand = new AsyncRelayCommand(RestorePerformanceDefaultsAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
    }

    public ObservableCollection<JunkCategoryItemViewModel> JunkCategories { get; }
    public ObservableCollection<StartupAppItemViewModel> StartupApps { get; }
    public IReadOnlyList<StartupAppItemViewModel> AllStartupApps => _allStartupApps;
    public ObservableCollection<PerformanceTweakItemViewModel> PerformanceTweaks { get; }
    public ObservableCollection<PerformanceTweakResult> TweakResults { get; }

    public AsyncRelayCommand AnalyzeJunkCommand { get; }
    public AsyncRelayCommand CleanSelectedJunkCommand { get; }
    public AsyncRelayCommand RefreshStartupAppsCommand { get; }
    public AsyncRelayCommand AddStartupEntryCommand { get; }
    public RelayCommand ToggleStartupItemCommand { get; }
    public RelayCommand OpenFileLocationCommand { get; }
    public RelayCommand OpenFilePropertiesCommand { get; }
    public RelayCommand CopyStartupCommandPathCommand { get; }
    public RelayCommand DeleteStartupEntryCommand { get; }
    public RelayCommand ClearStartupSearchCommand { get; }
    public AsyncRelayCommand ApplySelectedTweaksCommand { get; }
    public AsyncRelayCommand ApplyRecommendedTweaksCommand { get; }
    public AsyncRelayCommand RestorePerformanceDefaultsCommand { get; }

    public string JunkStatusText { get => _junkStatusText; private set => SetProperty(ref _junkStatusText, value); }
    public string SelectedJunkSizeText { get => _selectedJunkSizeText; private set => SetProperty(ref _selectedJunkSizeText, value); }
    public string StartupStatusText { get => _startupStatusText; private set => SetProperty(ref _startupStatusText, value); }
    public string StartupSummaryText { get => _startupSummaryText; private set => SetProperty(ref _startupSummaryText, value); }
    public string TweakStatusText { get => _tweakStatusText; private set => SetProperty(ref _tweakStatusText, value); }

    public string StartupSearchText
    {
        get => _startupSearchText;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _startupSearchText, next))
            {
                ApplyStartupFilter();
                ClearStartupSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedStartupSourceFilter
    {
        get => _selectedStartupSourceFilter;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "All Sources" : value;
            if (SetProperty(ref _selectedStartupSourceFilter, next))
            {
                ApplyStartupFilter();
                ClearStartupSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public StartupAppItemViewModel? SelectedStartupApp
    {
        get => _selectedStartupApp;
        set
        {
            if (SetProperty(ref _selectedStartupApp, value))
            {
                RaiseStartupSelectionCommandStates();
            }
        }
    }

    public void OnSectionActivated()
    {
        if (_allStartupApps.Count == 0 && !_hasAutoLoadedStartup && !_shell.IsBusy)
        {
            _hasAutoLoadedStartup = true;
            _ = LoadStartupAppsAsync();
        }
    }

    public void RefreshCommandStates()
    {
        AnalyzeJunkCommand.RaiseCanExecuteChanged();
        CleanSelectedJunkCommand.RaiseCanExecuteChanged();
        RefreshStartupAppsCommand.RaiseCanExecuteChanged();
        AddStartupEntryCommand.RaiseCanExecuteChanged();
        ClearStartupSearchCommand.RaiseCanExecuteChanged();
        RaiseStartupSelectionCommandStates();
        ApplySelectedTweaksCommand.RaiseCanExecuteChanged();
        ApplyRecommendedTweaksCommand.RaiseCanExecuteChanged();
        RestorePerformanceDefaultsCommand.RaiseCanExecuteChanged();
    }

    private void RaiseStartupSelectionCommandStates()
    {
        ToggleStartupItemCommand.RaiseCanExecuteChanged();
        OpenFileLocationCommand.RaiseCanExecuteChanged();
        OpenFilePropertiesCommand.RaiseCanExecuteChanged();
        CopyStartupCommandPathCommand.RaiseCanExecuteChanged();
        DeleteStartupEntryCommand.RaiseCanExecuteChanged();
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
        var browserNote = string.Empty;
        if (selected.Any(c => c.Id.Equals("browser-cache", StringComparison.OrdinalIgnoreCase)))
        {
            var openBrowsers = SystemSpeedService.DetectRunningBrowsers();
            if (openBrowsers.Count > 0)
            {
                browserNote = $"\n\n⚠ Currently running browser(s): {string.Join(", ", openBrowsers)}.\nClose them first if you want all locked browser cache files cleaned.";
            }
        }

        var confirm = MessageBox.Show(
            $"Clean {selected.Count} selected junk/cache category(ies) (~{totalBytes})?\n\n" +
            "• User/Windows Temp files modified in the last 24 hours are automatically preserved.\n" +
            "• Locked files in use by Windows or apps will be skipped safely.\n" +
            "• Browser passwords, history, and bookmarks are NEVER touched." + browserNote,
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

    public Task RefreshStartupAppsAsync() => LoadStartupAppsAsync();

    public async Task LoadStartupAppsAsync()
    {
        _hasAutoLoadedStartup = true;
        await _shell.ExecuteManagedOperationAsync("Reading Startup Apps", async _ =>
        {
            var apps = await Task.Run(SystemSpeedService.ListStartupApps);
            _shell.RunOnUiThread(() =>
            {
                var previousId = SelectedStartupApp?.Entry.Id;

                _allStartupApps.Clear();
                foreach (var a in apps)
                {
                    _allStartupApps.Add(new StartupAppItemViewModel(a, HandleStartupToggle));
                }

                ApplyStartupFilter(previousId);

                var enabledCount = apps.Count(a => a.IsEnabled);
                StartupStatusText = $"Loaded {apps.Count} startup item(s) ({enabledCount} enabled). Toggle checkboxes, right-click for actions, or add a custom startup entry.";
            });
        });
    }

    private void ApplyStartupFilter(string? preferredSelectedId = null)
    {
        var activeId = preferredSelectedId ?? SelectedStartupApp?.Entry.Id;
        var query = StartupSearchText.Trim();
        var filter = SelectedStartupSourceFilter;

        var filtered = _allStartupApps.Where(item => MatchesSourceFilter(item, filter) && MatchesSearch(item, query)).ToList();

        StartupApps.Clear();
        foreach (var item in filtered)
        {
            StartupApps.Add(item);
        }

        if (!string.IsNullOrEmpty(activeId))
        {
            SelectedStartupApp = StartupApps.FirstOrDefault(i => string.Equals(i.Entry.Id, activeId, StringComparison.OrdinalIgnoreCase));
        }

        UpdateStartupSummaryText();
        RaiseStartupSelectionCommandStates();
    }

    private static bool MatchesSourceFilter(StartupAppItemViewModel item, string filter) => filter switch
    {
        "Registry" => item.SourceType == StartupSourceType.Registry,
        "UWP / Store" => item.SourceType == StartupSourceType.UwpStore,
        "Startup Folder" => item.SourceType == StartupSourceType.StartupFolder,
        "Scheduled Task" => item.SourceType == StartupSourceType.ScheduledTask,
        "Enabled Only" => item.IsEnabled,
        "Disabled Only" => !item.IsEnabled,
        _ => true
    };

    private static bool MatchesSearch(StartupAppItemViewModel item, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.Command.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.SourceBadge.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.Scope.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.RawEntryName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateStartupSummaryText()
    {
        if (_allStartupApps.Count == 0)
        {
            StartupSummaryText = _hasAutoLoadedStartup
                ? "Showing 0 of 0 startup items."
                : "Click 'Scan / Refresh' to load startup items from Registry, UWP / Store, Startup Folders & Logon Tasks.";
            return;
        }

        var enabledCount = _allStartupApps.Count(a => a.IsEnabled);
        StartupSummaryText = $"Showing {StartupApps.Count} of {_allStartupApps.Count} startup items • {enabledCount} enabled (Registry, UWP / Store, Startup Folders & Logon Tasks)";
    }

    private void ClearStartupSearch()
    {
        _startupSearchText = string.Empty;
        _selectedStartupSourceFilter = "All Sources";
        OnPropertyChanged(nameof(StartupSearchText));
        OnPropertyChanged(nameof(SelectedStartupSourceFilter));
        ApplyStartupFilter();
        ClearStartupSearchCommand.RaiseCanExecuteChanged();
    }

    private StartupAppItemViewModel? ResolveTargetStartupItem(object? parameter) =>
        parameter as StartupAppItemViewModel ?? SelectedStartupApp;

    private void ToggleStartupItem(object? parameter)
    {
        var item = ResolveTargetStartupItem(parameter);
        if (item is null || !item.CanToggle)
        {
            return;
        }

        item.IsEnabled = !item.IsEnabled;
    }

    private void HandleStartupToggle(StartupAppItemViewModel item, bool desiredState)
    {
        _ = HandleStartupToggleAsync(item, desiredState);
    }

    private async Task HandleStartupToggleAsync(StartupAppItemViewModel item, bool desiredState)
    {
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                var success = SystemSpeedService.SetStartupAppEnabled(item.Entry, desiredState, out var err);
                return (success, err);
            });

            if (ok)
            {
                item.ConfirmToggleSuccess(desiredState);
                var msg = $"{(desiredState ? "Enabled" : "Disabled")} startup item '{item.Name}' ({item.SourceBadge} • {item.Scope}).";
                StartupStatusText = msg;
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Startup", msg));

                if (SelectedStartupSourceFilter is "Enabled Only" or "Disabled Only")
                {
                    ApplyStartupFilter();
                }
                else
                {
                    UpdateStartupSummaryText();
                }
            }
            else
            {
                var reason = string.IsNullOrWhiteSpace(error) ? "Operation failed." : error;
                Application.Current?.Dispatcher.BeginInvoke(() => item.RevertToggle(!desiredState));
                StartupStatusText = $"Could not update '{item.Name}': {reason}";
                _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", StartupStatusText));

                MessageBox.Show(
                    $"Could not update '{item.Name}':\n{reason}\n\n(Machine-wide or protected startup items require Administrator privileges — click 'Admin' in the sidebar.)",
                    "Startup App Toggle",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => item.RevertToggle(!desiredState));
            _shell.HandleUnhandledError(ex);
        }
    }

    private void OpenFileLocation(object? parameter)
    {
        var item = ResolveTargetStartupItem(parameter);
        if (item is null)
        {
            return;
        }

        var resolvedPath = ResolveBestExistingPath(item.Entry);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            StartupStatusText = $"No local file or folder path exists on disk for '{item.Name}'.";
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", StartupStatusText));
            return;
        }

        try
        {
            var args = Directory.Exists(resolvedPath)
                ? $"\"{resolvedPath}\""
                : $"/select,\"{resolvedPath}\"";

            Process.Start(new ProcessStartInfo("explorer.exe", args)
            {
                UseShellExecute = true
            });

            StartupStatusText = $"Opened Explorer location for '{item.Name}'.";
        }
        catch (Exception ex)
        {
            StartupStatusText = $"Could not open File Explorer for '{item.Name}': {ex.Message}";
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", StartupStatusText));
        }
    }

    private void OpenFileProperties(object? parameter)
    {
        var item = ResolveTargetStartupItem(parameter);
        if (item is null)
        {
            return;
        }

        var resolvedPath = ResolveBestExistingPath(item.Entry);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            StartupStatusText = $"No local file or folder exists on disk for '{item.Name}' to show Properties.";
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", StartupStatusText));
            return;
        }

        if (!SystemSpeedService.ShowNativeFilePropertiesDialog(resolvedPath, out var error))
        {
            StartupStatusText = string.IsNullOrWhiteSpace(error)
                ? $"Could not open Properties for '{item.Name}'."
                : error;
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", StartupStatusText));
        }
        else
        {
            StartupStatusText = $"Opened Windows Properties for '{item.Name}'.";
        }
    }

    private void CopyStartupCommandPath(object? parameter)
    {
        var item = ResolveTargetStartupItem(parameter);
        if (item is null)
        {
            return;
        }

        try
        {
            Clipboard.SetDataObject(item.Entry.Command ?? string.Empty, copy: true);
            StartupStatusText = $"Copied command for '{item.Name}' to clipboard.";
        }
        catch (Exception ex)
        {
            StartupStatusText = $"Clipboard is busy: {ex.Message}";
        }
    }

    private async Task AddStartupEntryAsync()
    {
        var dialog = new AddStartupEntryWindow
        {
            Owner = Application.Current?.MainWindow
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var name = dialog.EntryName;
        var target = dialog.TargetPath;
        var args = dialog.Arguments;
        var location = dialog.SelectedLocation;

        var (ok, message) = await Task.Run(() =>
            SystemSpeedService.AddStartupAppEntry(name, target, args, location));

        if (ok)
        {
            StartupStatusText = message;
            LiveTerminalBus.Success(message);
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Success, "Startup", message), echoToTerminal: false);
            await LoadStartupAppsAsync();
        }
        else
        {
            StartupStatusText = message;
            LiveTerminalBus.Warn(message);
            _shell.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Startup", message), echoToTerminal: false);
            MessageBox.Show(message, "Add Startup Entry", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void TriggerDeleteStartupEntry(object? parameter)
    {
        var item = ResolveTargetStartupItem(parameter);
        if (item is null || _shell.IsBusy || !item.CanDelete)
        {
            return;
        }

        _ = DeleteStartupEntryAsync(item);
    }

    private async Task DeleteStartupEntryAsync(StartupAppItemViewModel item)
    {
        try
        {
            var confirm = MessageBox.Show(
                $"Permanently remove startup entry '{item.Name}'?\n\n" +
                $"Source: {item.SourceBadge} ({item.Scope})\n" +
                $"Command: {item.Command}\n\n" +
                "Tip: To keep it disabled non-destructively instead, uncheck its Enabled box.",
                "Remove Startup Entry",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            var ok = false;
            var message = string.Empty;

            await _shell.ExecuteManagedOperationAsync("Removing Startup Entry", async _ =>
            {
                (ok, message) = await Task.Run(() => SystemSpeedService.DeleteStartupAppEntry(item.Entry));
                _shell.RunOnUiThread(() =>
                {
                    StartupStatusText = message;
                    _shell.AppendLog(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        ok ? AuditSeverity.Success : AuditSeverity.Warning,
                        "Startup",
                        message));
                });
            });

            if (ok)
            {
                await LoadStartupAppsAsync();
            }
            else if (!string.IsNullOrWhiteSpace(message))
            {
                MessageBox.Show(message, "Remove Startup Entry", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _shell.HandleUnhandledError(ex);
        }
    }

    private static string? ResolveBestExistingPath(StartupAppEntry entry)
    {
        if (TryNormalizeExistingPath(entry.TargetFilePath, out var targetPath))
        {
            return targetPath;
        }

        if (!string.IsNullOrWhiteSpace(entry.ShortcutFilePath))
        {
            var expandedShortcut = Environment.ExpandEnvironmentVariables(entry.ShortcutFilePath.Trim().Trim('"'));
            if (File.Exists(expandedShortcut))
            {
                return expandedShortcut;
            }
        }

        var extracted = SystemSpeedService.ExtractExecutablePathFromCommand(entry.Command);
        if (TryNormalizeExistingPath(extracted, out var commandPath))
        {
            return commandPath;
        }

        if (entry.SourceType == StartupSourceType.UwpStore && !string.IsNullOrWhiteSpace(entry.PackageFamilyName))
        {
            var rootFolder = TryResolveUwpPackageRootFolder(entry.PackageFamilyName);
            if (!string.IsNullOrWhiteSpace(rootFolder) && Directory.Exists(rootFolder))
            {
                return rootFolder;
            }
        }

        return null;
    }

    private static bool TryNormalizeExistingPath(string? candidate, out string? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var expanded = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
        if (File.Exists(expanded) || Directory.Exists(expanded))
        {
            resolved = expanded;
            return true;
        }

        return false;
    }

    private static string? TryResolveUwpPackageRootFolder(string packageFamilyName)
    {
        const string repoPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        var sep = packageFamilyName.LastIndexOf('_');
        if (sep <= 0 || sep >= packageFamilyName.Length - 1)
        {
            return null;
        }

        var pkgName = packageFamilyName[..sep];
        var pubId = packageFamilyName[(sep + 1)..];

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var repo = root.OpenSubKey(repoPath, writable: false);
                if (repo is null) continue;

                foreach (var fullName in repo.GetSubKeyNames())
                {
                    if (!fullName.StartsWith(pkgName + "_", StringComparison.OrdinalIgnoreCase) ||
                        !fullName.EndsWith("_" + pubId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    using var pkgKey = repo.OpenSubKey(fullName, writable: false);
                    var folder = pkgKey?.GetValue("PackageRootFolder")?.ToString();
                    if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    {
                        return folder;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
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
