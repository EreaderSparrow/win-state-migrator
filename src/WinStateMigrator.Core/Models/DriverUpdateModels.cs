namespace WinStateMigrator.Core.Models;

public enum DriverHardwareCategory
{
    All,
    GpuAndDisplay,
    SoundAndAudio,
    CpuAndMotherboard,
    NetworkAndWireless,
    StorageAndUsb,
    PeripheralsAndOther
}

public enum DriverHealthStatus
{
    Healthy,
    UpdateAvailable,
    ProblemOrMissing
}

public sealed record HardwareSystemSummary(
    string CpuName,
    string MotherboardVendor,
    string MotherboardModel,
    string BiosVersion,
    string PrimaryGpuName,
    string PrimaryGpuDriverVersion);

public sealed record InstalledHardwareDriverInfo(
    string DeviceId,
    string DeviceName,
    DriverHardwareCategory Category,
    string CategoryLabel,
    string DeviceClass,
    string Manufacturer,
    string DriverProvider,
    string DriverVersion,
    DateTime? DriverDate,
    bool IsSigned,
    bool IsMicrosoftInbox,
    uint ConfigErrorCode,
    DriverHealthStatus HealthStatus,
    string StatusText)
{
    public string DriverDateText => DriverDate.HasValue ? DriverDate.Value.ToString("yyyy-MM-dd") : "Unknown";
}

public sealed record PendingDriverUpdateInfo(
    string UpdateId,
    string Title,
    string Manufacturer,
    string DriverModel,
    string DriverClass,
    DriverHardwareCategory Category,
    string CategoryLabel,
    DateTime? DriverVerDate,
    bool IsMandatory,
    bool RebootRequired)
{
    public string DriverVerDateText => DriverVerDate.HasValue ? DriverVerDate.Value.ToString("yyyy-MM-dd") : "Latest WHQL";
}

public sealed record VendorDriverToolInfo(
    string Id,
    string Name,
    string TargetHardware,
    string Description,
    string? InstalledExePath,
    string? WingetPackageId)
{
    public bool IsInstalled => !string.IsNullOrWhiteSpace(InstalledExePath);
    public string ActionLabel => IsInstalled ? "Launch Official Updater" : "Install & Run Official Updater";
}

public sealed record DriverInstallBatchResult(
    int SucceededCount,
    int FailedCount,
    bool RebootRequired,
    IReadOnlyList<string> Details);
