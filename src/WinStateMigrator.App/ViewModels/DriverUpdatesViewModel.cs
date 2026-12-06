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
    private bool _isSelected = true;

    public SelectablePendingDriverUpdate(PendingDriverUpdateInfo info)
    {
        Info = info;
    }

    public PendingDriverUpdateInfo Info { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class DriverUpdatesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DriverUpdateService _service = new();
    private readonly List<InstalledHardwareDriverInfo> _allDrivers = [];
    private bool _hasAutoScanned;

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
        InstallSelectedUpdatesCommand = new AsyncRelayCommand(InstallSelectedUpdatesAsync, () => !_main.IsBusy && PendingUpdates.Any(u => u.IsSelected), _main.HandleUnhandledError);
        BackupAllDriversCommand = new AsyncRelayCommand(BackupAllDriversAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        InstallInfFolderCommand = new AsyncRelayCommand(InstallInfFolderAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        RescanHardwareBusCommand = new AsyncRelayCommand(RescanHardwareBusAsync, () => !_main.IsBusy, _main.HandleUnhandledError);
        SelectCategoryFilterCommand = new RelayCommand(p =>
        {
            if (p is DriverCategoryFilterOption opt)
            {
                SelectedCategoryFilter = opt;
            }
        });
        LaunchOrInstallVendorToolCommand = new AsyncRelayCommand(async () => { }, () => false);
        RunVendorToolParamCommand = new RelayCommand(p =>
        {
            if (p is VendorDriverToolInfo tool && !_main.IsBusy)
            {
                _ = RunVendorToolAsync(tool);
            }
        });
    }

    public ObservableCollection<InstalledHardwareDriverInfo> FilteredDrivers { get; }
    public ObservableCollection<SelectablePendingDriverUpdate> PendingUpdates { get; }
    public ObservableCollection<VendorDriverToolInfo> VendorTools { get; }

    public AsyncRelayCommand ScanAndCheckUpdatesCommand { get; }
    public AsyncRelayCommand InstallSelectedUpdatesCommand { get; }
    public AsyncRelayCommand BackupAllDriversCommand { get; }
    public AsyncRelayCommand InstallInfFolderCommand { get; }
    public AsyncRelayCommand RescanHardwareBusCommand { get; }
    public RelayCommand SelectCategoryFilterCommand { get; }
    public AsyncRelayCommand LaunchOrInstallVendorToolCommand { get; }
    public RelayCommand RunVendorToolParamCommand { get; }

    public bool IsElevated => _main.IsElevated;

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
            List<PendingDriverUpdateInfo> pending = [];
            try
            {
                pending = await _service.SearchWhqlDriverUpdatesAsync(ct);
            }
            catch (Exception ex)
            {
                _main.AppendLog(new AuditLogEntry(DateTimeOffset.UtcNow, AuditSeverity.Warning, "Drivers", $"Windows Update catalog search warning: {ex.Message}"));
            }

            PendingUpdates.Clear();
            foreach (var p in pending)
            {
                var item = new SelectablePendingDriverUpdate(p);
                item.PropertyChanged += (_, _) => InstallSelectedUpdatesCommand.RaiseCanExecuteChanged();
                PendingUpdates.Add(item);
            }
            OnPropertyChanged(nameof(HasPendingUpdates));

            var installed = await Task.Run(() => DriverUpdateService.ScanInstalledHardwareDrivers(pending), ct);
            _allDrivers.Clear();
            _allDrivers.AddRange(installed);
            RebuildFilteredDrivers();

            var problemCount = installed.Count(d => d.HealthStatus == DriverHealthStatus.ProblemOrMissing);
            StatusMessage = pending.Count > 0 || problemCount > 0
                ? $"Found {pending.Count} available WHQL driver update(s) and {problemCount} device(s) needing attention across {installed.Count} physical hardware components."
                : $"Scanned {installed.Count} physical hardware components — all WHQL catalog drivers are up to date! Use Vendor Suites on the right for latest Game-Ready GPU/Chipset releases.";

            // Update sidebar badge with count of pending driver updates
            var navItem = _main.ToolSections.FirstOrDefault(s => s.Kind == NavSectionKind.DriverUpdates);
            if (navItem is not null)
            {
                navItem.BadgeText = pending.Count > 0 ? pending.Count.ToString() : string.Empty;
            }

            _main.AppendLog(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Success,
                "Drivers",
                $"Scanned {installed.Count} hardware devices; {pending.Count} WHQL driver update(s) available."));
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
            var progress = new Progress<string>(msg => StatusMessage = msg);
            var result = await _service.InstallWhqlDriverUpdatesAsync(ids, createRp, progress, ct);

            StatusMessage = $"Installed {result.SucceededCount} driver update(s)" +
                            (result.FailedCount > 0 ? $" ({result.FailedCount} failed)" : "") +
                            (result.RebootRequired ? " — Reboot recommended to complete driver activation." : ".");

            foreach (var line in result.Details)
            {
                _main.AppendLog(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    result.FailedCount == 0 ? AuditSeverity.Success : AuditSeverity.Info,
                    "Drivers",
                    line));
            }
        });

        // Refresh list after installing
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

            // Refresh detected vendor paths if newly installed
            var summary = await Task.Run(DriverUpdateService.QuerySystemSummary, ct);
            var refreshed = await Task.Run(() => DriverUpdateService.DetectVendorDriverTools(summary), ct);
            VendorTools.Clear();
            foreach (var t in refreshed) VendorTools.Add(t);
        });
    }

    private async Task BackupAllDriversAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose Destination Folder to Backup All Installed Hardware Drivers"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        var targetDir = Path.Combine(dialog.FolderName, $"WinState_DriversBackup_{DateTime.Now:yyyyMMdd_HHmm}");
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
        var dialog = new OpenFolderDialog
        {
            Title = "Select Extracted Driver Folder Containing .INF Files (Motherboard, Audio, GPU, etc.)"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        var folder = dialog.FolderName;
        await _main.ExecuteManagedOperationAsync("Installing .INF Hardware Drivers", async ct =>
        {
            StatusMessage = $"Installing all .INF driver packages from '{folder}'...";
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

        var query = _allDrivers.AsEnumerable();
        if (cat != DriverHardwareCategory.All)
        {
            query = query.Where(d => d.Category == cat);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            query = query.Where(d =>
                d.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.DriverProvider.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.Manufacturer.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.DriverVersion.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.CategoryLabel.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        FilteredDrivers.Clear();
        foreach (var item in query)
        {
            FilteredDrivers.Add(item);
        }
    }
}
