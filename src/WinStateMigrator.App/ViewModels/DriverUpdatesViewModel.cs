using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record DriverCategoryFilterOption(string Label, DriverHardwareCategory Category);

public sealed class SelectablePendingDriverUpdate : ObservableObject
{
    private bool _isSelected;

    public SelectablePendingDriverUpdate(PendingDriverUpdateInfo info, bool initialSelected = true)
    {
        Info = info;
        _isSelected = initialSelected;
    }

    public PendingDriverUpdateInfo Info { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class HardwareDriverRowViewModel : ObservableObject
{
    private readonly Action<string, bool>? _onSelectionChanged;
    private bool _isSelectedForUpdate;

    public HardwareDriverRowViewModel(
        InstalledHardwareDriverInfo info,
        bool initialSelected,
        Action<string, bool>? onSelectionChanged)
    {
        Info = info;
        _isSelectedForUpdate = info.HasAvailableUpdate && initialSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    public InstalledHardwareDriverInfo Info { get; }

    public bool CanSelectForUpdate => Info.HasAvailableUpdate;

    public bool IsSelectedForUpdate
    {
        get => _isSelectedForUpdate;
        set
        {
            if (!CanSelectForUpdate) return;
            if (SetProperty(ref _isSelectedForUpdate, value) && !string.IsNullOrWhiteSpace(Info.MatchedUpdateId))
            {
                _onSelectionChanged?.Invoke(Info.MatchedUpdateId, value);
            }
        }
    }

    public void SetSelectedFromSync(bool selected)
    {
        if (!CanSelectForUpdate) return;
        SetProperty(ref _isSelectedForUpdate, selected, nameof(IsSelectedForUpdate));
    }
}

public sealed class DriverUpdatesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DriverUpdateService _service = new();
    private readonly List<HardwareDriverRowViewModel> _allDriverRows = [];
    private bool _hasAutoScanned;
    private bool _syncingSelection;

    private string _hardwareHeadline = "Click 'Scan & Check Updates' to inspect GPU, CPU, Motherboard, Sound & Network drivers";
    private string _statusMessage = "100% genuine WHQL Windows Update Hardware Catalog + official AMD / NVIDIA / Intel vendor updaters — zero sketchy third-party driver packs.";
    private DriverCategoryFilterOption _selectedCategoryFilter;
    private string _searchQuery = string.Empty;
    private bool _createRestorePointBeforeInstall = true;

    public static IReadOnlyList<DriverCategoryFilterOption> CategoryFilters { get; } =
    [
        new("All Hardware", DriverHardwareCategory.All),
        new("GPU & Display", DriverHardwareCategory.GpuAndDisplay),
        new("Sound & Audio", DriverHardwareCategory.SoundAndAudio),
        new("CPU & Motherboard", DriverHardwareCategory.CpuAndMotherboard),
        new("Network, Wi-Fi & BT", DriverHardwareCategory.NetworkAndWireless),
        new("Storage & USB", DriverHardwareCategory.StorageAndUsb),
        new("Peripherals & Other", DriverHardwareCategory.PeripheralsAndOther)
    ];

    public DriverUpdatesViewModel(MainViewModel main)
    {
        _main = main;
        _selectedCategoryFilter = CategoryFilters[0];

        FilteredDrivers = [];
        PendingUpdates = [];
        VendorTools = [];

        ScanAndCheckUpdatesCommand = new AsyncRelayCommand(ScanAndCheckUpdatesAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        InstallSelectedUpdatesCommand = new AsyncRelayCommand(InstallSelectedUpdatesAsync, () => !_main.IsBusy && SelectedUpdateCount > 0, _main.HandleUnhandledError);
        BackupAllDriversCommand = new AsyncRelayCommand(BackupAllDriversAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        InstallInfFolderCommand = new AsyncRelayCommand(InstallInfFolderAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        RescanHardwareBusCommand = new AsyncRelayCommand(RescanHardwareBusAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        SelectAllUpdatesCommand = new RelayCommand(() => SetAllUpdatesSelected(true), () => !_main.IsBusy && PendingUpdates.Count > 0);
        ClearAllUpdatesCommand = new RelayCommand(() => SetAllUpdatesSelected(false), () => !_main.IsBusy && PendingUpdates.Count > 0);
        SelectCategoryFilterCommand = new RelayCommand(p =>
        {
            if (p is DriverCategoryFilterOption opt)
            {
                SelectedCategoryFilter = opt;
            }
        });
        RunVendorToolParamCommand = new RelayCommand(p =>
        {
            if (p is VendorDriverToolInfo tool && !_main.IsBusy)
            {
                _ = RunVendorToolAsync(tool);
            }
        });
    }

    public ObservableCollection<HardwareDriverRowViewModel> FilteredDrivers { get; }
    public ObservableCollection<SelectablePendingDriverUpdate> PendingUpdates { get; }
    public ObservableCollection<VendorDriverToolInfo> VendorTools { get; }

    public AsyncRelayCommand ScanAndCheckUpdatesCommand { get; }
    public AsyncRelayCommand InstallSelectedUpdatesCommand { get; }
    public AsyncRelayCommand BackupAllDriversCommand { get; }
    public AsyncRelayCommand InstallInfFolderCommand { get; }
    public AsyncRelayCommand RescanHardwareBusCommand { get; }
    public RelayCommand SelectAllUpdatesCommand { get; }
    public RelayCommand ClearAllUpdatesCommand { get; }
    public RelayCommand SelectCategoryFilterCommand { get; }
    public RelayCommand RunVendorToolParamCommand { get; }

    public bool IsElevated => _main.IsElevated;

    public int SelectedUpdateCount => PendingUpdates.Count(u => u.IsSelected);

    public string InstallButtonLabel => SelectedUpdateCount > 0
        ? $"Download & Install Selected ({SelectedUpdateCount})"
        : "Download & Install Selected";

    public string HardwareHeadline
    {
        get => _hardwareHeadline;
        private set => SetProperty(ref _hardwareHeadline, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public DriverCategoryFilterOption SelectedCategoryFilter
    {
        get => _selectedCategoryFilter;
        set
        {
            if (SetProperty(ref _selectedCategoryFilter, value))
            {
                RebuildFilteredDrivers();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                RebuildFilteredDrivers();
            }
        }
    }

    public bool CreateRestorePointBeforeInstall
    {
        get => _createRestorePointBeforeInstall;
        set => SetProperty(ref _createRestorePointBeforeInstall, value);
    }

    public bool HasPendingUpdates => PendingUpdates.Count > 0;

    public void OnSectionActivated()
    {
        if (_hasAutoScanned || _main.IsBusy) return;
        if (!AppSettingsService.Load().AutoScanDriversAndRgbOnTabOpen) return;
        _hasAutoScanned = true;
        _ = ScanAndCheckUpdatesAsync();
    }

    public void RefreshCommandStates()
    {
        ScanAndCheckUpdatesCommand.RaiseCanExecuteChanged();
        InstallSelectedUpdatesCommand.RaiseCanExecuteChanged();
        BackupAllDriversCommand.RaiseCanExecuteChanged();
        InstallInfFolderCommand.RaiseCanExecuteChanged();
        RescanHardwareBusCommand.RaiseCanExecuteChanged();
        SelectAllUpdatesCommand.RaiseCanExecuteChanged();
        ClearAllUpdatesCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedUpdateCount));
        OnPropertyChanged(nameof(InstallButtonLabel));
    }

    private void SyncSelectionByUpdateId(string updateId, bool isSelected)
    {
        if (_syncingSelection) return;
        _syncingSelection = true;
        try
        {
            foreach (var p in PendingUpdates.Where(u => u.Info.UpdateId.Equals(updateId, StringComparison.OrdinalIgnoreCase)))
            {
                p.IsSelected = isSelected;
            }

            foreach (var r in _allDriverRows.Where(r => string.Equals(r.Info.MatchedUpdateId, updateId, StringComparison.OrdinalIgnoreCase)))
            {
                r.SetSelectedFromSync(isSelected);
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        InstallSelectedUpdatesCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedUpdateCount));
        OnPropertyChanged(nameof(InstallButtonLabel));
    }

    private void SetAllUpdatesSelected(bool selected)
    {
        _syncingSelection = true;
        try
        {
            foreach (var p in PendingUpdates)
            {
                p.IsSelected = selected;
            }

            foreach (var r in _allDriverRows.Where(r => r.CanSelectForUpdate))
            {
                r.SetSelectedFromSync(selected);
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        RefreshCommandStates();
    }

    private async Task ScanAndCheckUpdatesAsync()
    {
        await _main.ExecuteManagedOperationAsync("Scanning Hardware & Checking WHQL Driver Catalog", async ct =>
        {
            StatusMessage = "Reading CPU, Motherboard, GPU, Sound & PCI/USB hardware inventory...";
            var summary = await Task.Run(DriverUpdateService.QuerySystemSummary, ct);
            HardwareHeadline = $"{summary.CpuName}  •  {summary.MotherboardVendor} {summary.MotherboardModel} (BIOS {summary.BiosVersion})  •  {summary.PrimaryGpuName} ({summary.PrimaryGpuDriverVersion})";

            var tools = await Task.Run(() => DriverUpdateService.DetectVendorDriverTools(summary), ct);
            VendorTools.Clear();
            foreach (var t in tools)
            {
                VendorTools.Add(t);
            }

            StatusMessage = "Querying Microsoft Windows Update WHQL Hardware Driver Catalog (including Optional Driver Updates)...";
            List<PendingDriverUpdateInfo> rawPending = [];
            try
            {
                rawPending = await _service.SearchWhqlDriverUpdatesAsync(ct);
            }
            catch (Exception ex)
            {
                _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Drivers", $"Windows Update catalog search warning: {ex.Message}"));
            }

            var (enrichedPending, installed) = await Task.Run(
                () => DriverUpdateService.EnrichAndScanHardwareDrivers(rawPending),
                ct);

            var downgradeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PendingUpdates.Clear();
            foreach (var p in enrichedPending)
            {
                var isDowngrade = DriverUpdateService.IsPotentialDowngrade(
                    p.CurrentVersion, p.CurrentDate, p.AvailableVersion, p.DriverVerDate);
                if (isDowngrade)
                {
                    downgradeIds.Add(p.UpdateId);
                }

                var item = new SelectablePendingDriverUpdate(p, initialSelected: !isDowngrade);
                item.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SelectablePendingDriverUpdate.IsSelected))
                    {
                        SyncSelectionByUpdateId(item.Info.UpdateId, item.IsSelected);
                    }
                };
                PendingUpdates.Add(item);
            }
            OnPropertyChanged(nameof(HasPendingUpdates));

            _allDriverRows.Clear();
            foreach (var d in installed)
            {
                var autoSelect = string.IsNullOrWhiteSpace(d.MatchedUpdateId) || !downgradeIds.Contains(d.MatchedUpdateId);
                _allDriverRows.Add(new HardwareDriverRowViewModel(d, initialSelected: autoSelect, SyncSelectionByUpdateId));
            }
            RebuildFilteredDrivers();

            var problemCount = installed.Count(d => d.HealthStatus == DriverHealthStatus.ProblemOrMissing);
            var downgradeNote = downgradeIds.Count > 0
                ? $" ({downgradeIds.Count} older catalog driver(s) auto-unchecked to prevent downgrades)"
                : string.Empty;
            StatusMessage = enrichedPending.Count > 0 || problemCount > 0
                ? $"Found {enrichedPending.Count} available WHQL driver update(s){downgradeNote} and {problemCount} device(s) needing attention across {installed.Count} hardware components."
                : $"Scanned {installed.Count} hardware components — all WHQL catalog drivers are up to date! Use Vendor Suites on the right for latest Game-Ready GPU/Chipset releases.";

            var navItem = _main.ToolSections.FirstOrDefault(s => s.Kind == NavSectionKind.DriverUpdates);
            if (navItem is not null)
            {
                navItem.BadgeText = enrichedPending.Count > 0 ? enrichedPending.Count.ToString() : string.Empty;
            }

            _main.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                "Drivers",
                $"Scanned {installed.Count} hardware devices; {enrichedPending.Count} WHQL driver update(s) available."));
        });

        RefreshCommandStates();
    }

    private async Task InstallSelectedUpdatesAsync()
    {
        if (!_main.IsElevated)
        {
            StatusMessage = "Administrator privileges are required to install Windows hardware drivers — click 'Relaunch as Admin' in the top-right.";
            return;
        }

        var ids = PendingUpdates.Where(u => u.IsSelected).Select(u => u.Info.UpdateId).ToList();
        if (ids.Count == 0) return;

        var createRp = CreateRestorePointBeforeInstall;
        await _main.ExecuteManagedOperationAsync("Installing WHQL Hardware Drivers", async ct =>
        {
            var progress = new Progress<string>(msg =>
            {
                StatusMessage = msg;
                _main.SetStatusPhase("Installing Drivers", msg);
            });
            var result = await _service.InstallWhqlDriverUpdatesAsync(ids, createRp, progress, ct);

            StatusMessage = $"Installed {result.SucceededCount} driver update(s)" +
                            (result.FailedCount > 0 ? $" ({result.FailedCount} skipped/failed)" : "") +
                            (result.RebootRequired ? " — PC restart required to finish activating drivers." : ".");

            foreach (var line in result.Details)
            {
                _main.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    result.FailedCount == 0 ? AuditSeverity.Success : AuditSeverity.Info,
                    "Drivers",
                    line), echoToTerminal: false);
            }
        });

        await ScanAndCheckUpdatesAsync();
    }

    private async Task RunVendorToolAsync(VendorDriverToolInfo tool)
    {
        await _main.ExecuteManagedOperationAsync($"Running {tool.Name}", async ct =>
        {
            var progress = new Progress<string>(msg => StatusMessage = msg);
            var (ok, msg) = await DriverUpdateService.RunOrInstallVendorToolAsync(tool, progress, ct);
            StatusMessage = msg;
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, ok ? AuditSeverity.Success : AuditSeverity.Warning, "Drivers", msg));

            var summary = await Task.Run(DriverUpdateService.QuerySystemSummary, ct);
            var refreshed = await Task.Run(() => DriverUpdateService.DetectVendorDriverTools(summary), ct);
            VendorTools.Clear();
            foreach (var t in refreshed) VendorTools.Add(t);
        });
    }

    private async Task BackupAllDriversAsync()
    {
        if (!_main.IsElevated)
        {
            StatusMessage = "Administrator privileges are required to export installed hardware drivers via pnputil.";
            System.Windows.MessageBox.Show(StatusMessage, "Administrator Required", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        var chosenFolder = Views.WaomFolderPickerDialog.PickFolder(
            System.Windows.Application.Current?.MainWindow,
            title: "WAOM — Choose Destination Folder to Backup All Installed Drivers",
            confirmButtonText: "Backup Drivers Here");

        if (string.IsNullOrWhiteSpace(chosenFolder))
        {
            return;
        }

        var targetDir = Path.Combine(chosenFolder, $"WinState_DriversBackup_{DateTime.Now:yyyyMMdd_HHmm}");
        await _main.ExecuteManagedOperationAsync("Backing Up All Hardware Drivers (pnputil)", async ct =>
        {
            StatusMessage = $"Exporting all installed third-party drivers to '{targetDir}'...";
            var (ok, msg) = await DriverUpdateService.ExportAllInstalledDriversAsync(targetDir, ct);
            StatusMessage = msg;
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, ok ? AuditSeverity.Success : AuditSeverity.Warning, "Drivers", msg, targetDir));
        });
    }

    private async Task InstallInfFolderAsync()
    {
        if (!_main.IsElevated)
        {
            StatusMessage = "Administrator privileges are required to install .INF hardware driver packages.";
            System.Windows.MessageBox.Show(StatusMessage, "Administrator Required", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        var folder = Views.WaomFolderPickerDialog.PickFolder(
            System.Windows.Application.Current?.MainWindow,
            title: "WAOM — Select Extracted Driver Folder Containing .INF Files",
            confirmButtonText: "Inspect & Install .INF");

        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        var infPackages = await Task.Run(() => DriverUpdateService.InspectInfPackagesInFolder(folder));
        if (infPackages.Count == 0)
        {
            StatusMessage = $"No .INF driver packages were found under '{folder}'.";
            System.Windows.MessageBox.Show(StatusMessage, "No .INF Drivers Found", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        var previewLines = infPackages
            .Take(12)
            .Select(p => $"• {p.FileName} — {p.DriverClass} | Provider: {p.Provider} | Ver: {p.DriverVersionDate}")
            .ToList();
        if (infPackages.Count > 12)
        {
            previewLines.Add($"• … and {infPackages.Count - 12} more .INF file(s)");
        }

        var confirm = System.Windows.MessageBox.Show(
            $"Found {infPackages.Count} .INF driver package(s) in:\n{folder}\n\n" +
            string.Join("\n", previewLines) +
            "\n\nProceed to install these driver packages via Windows pnputil?",
            "Preview & Confirm .INF Driver Install",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);

        if (confirm != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        await _main.ExecuteManagedOperationAsync("Installing .INF Hardware Drivers", async ct =>
        {
            if (CreateRestorePointBeforeInstall)
            {
                var rp = await SystemRestorePointService.TryCreateVerifiedRestorePointAsync("WAOM — Pre-.INF Driver Install", ct);
                if (rp.Succeeded) LiveTerminalBus.Success(rp.Message); else LiveTerminalBus.Warn(rp.Message);
            }

            StatusMessage = $"Installing {infPackages.Count} .INF driver package(s) from '{folder}'...";
            var (ok, msg) = await DriverUpdateService.InstallDriverFolderViaPnpUtilAsync(folder, ct);
            StatusMessage = msg;
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, ok ? AuditSeverity.Success : AuditSeverity.Warning, "Drivers", msg, folder));
        });
    }

    private async Task RescanHardwareBusAsync()
    {
        await _main.ExecuteManagedOperationAsync("Re-Scanning Plug & Play Hardware Buses", async ct =>
        {
            var (ok, msg) = await DriverUpdateService.RescanPlugAndPlayHardwareAsync(ct);
            StatusMessage = msg;
            _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, ok ? AuditSeverity.Info : AuditSeverity.Warning, "Drivers", msg));
        });
    }

    private void RebuildFilteredDrivers()
    {
        var cat = SelectedCategoryFilter.Category;
        var q = SearchQuery.Trim();

        var query = _allDriverRows.AsEnumerable();
        if (cat != DriverHardwareCategory.All)
        {
            query = query.Where(r => r.Info.Category == cat);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            query = query.Where(r =>
                r.Info.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Info.DriverProvider.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Info.Manufacturer.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Info.DriverVersion.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Info.AfterVersionDateText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Info.CategoryLabel.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        FilteredDrivers.Clear();
        foreach (var item in query)
        {
            FilteredDrivers.Add(item);
        }
    }
}
