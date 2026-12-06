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
    string HardwareId,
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
    string StatusText,
    string? MatchedUpdateId = null,
    string? AvailableVersion = null,
    DateTime? AvailableDate = null)
{
    public bool HasAvailableUpdate => !string.IsNullOrWhiteSpace(MatchedUpdateId);

    public string DriverDateText => DriverDate.HasValue ? DriverDate.Value.ToString("yyyy-MM-dd") : "Unknown";

    public string BeforeVersionDateText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DriverVersion) || DriverVersion.Equals("None", StringComparison.OrdinalIgnoreCase) || DriverVersion.Equals("Not Installed", StringComparison.OrdinalIgnoreCase))
            {
                return "Not Installed";
            }

            return DriverDate.HasValue
                ? $"{DriverVersion}  ({DriverDate.Value:yyyy-MM-dd})"
                : DriverVersion;
        }
    }

    public string AfterVersionDateText
    {
        get
        {
            if (!HasAvailableUpdate)
            {
                return "Up to date";
            }

            var ver = string.IsNullOrWhiteSpace(AvailableVersion) ? "New WHQL" : AvailableVersion;
            return AvailableDate.HasValue
                ? $"{ver}  ({AvailableDate.Value:yyyy-MM-dd})"
                : ver;
        }
    }
}

public sealed record PendingDriverUpdateInfo(
    string UpdateId,
    string Title,
    string Manufacturer,
    string DriverModel,
    string DriverClass,
    string DriverHardwareId,
    DriverHardwareCategory Category,
    string CategoryLabel,
    string AvailableVersion,
    DateTime? DriverVerDate,
    bool IsMandatory,
    bool RebootRequired,
    string? CurrentVersion = null,
    DateTime? CurrentDate = null)
{
    public string DriverVerDateText => DriverVerDate.HasValue ? DriverVerDate.Value.ToString("yyyy-MM-dd") : "Latest WHQL";

    public string BeforeSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CurrentVersion))
            {
                return "Not Installed";
            }

            return CurrentDate.HasValue
                ? $"{CurrentVersion} ({CurrentDate.Value:yyyy-MM-dd})"
                : CurrentVersion;
        }
    }

    public string AfterSummary
    {
        get
        {
            var ver = string.IsNullOrWhiteSpace(AvailableVersion) ? "Latest WHQL" : AvailableVersion;
            return DriverVerDate.HasValue
                ? $"{ver} ({DriverVerDate.Value:yyyy-MM-dd})"
                : ver;
        }
    }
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
