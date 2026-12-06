using LibreHardwareMonitor.Hardware;

namespace WinStateMigrator.Core.Services;

public sealed record HardwareTelemetrySnapshot(
    string CpuName,
    float? CpuTempC,
    float? CpuLoadPercent,
    string GpuName,
    float? GpuTempC,
    float? GpuLoadPercent,
    float? RamUsedPercent,
    DateTimeOffset CapturedUtc);

/// <summary>
/// Reads live CPU, GPU, and RAM telemetry using LibreHardwareMonitorLib (100% embedded, zero external apps).
/// </summary>
public sealed class HardwareSensorService : IDisposable
{
    private readonly object _syncLock = new();
    private Computer? _computer;
    private bool _isOpen;

    public HardwareTelemetrySnapshot Capture()
    {
        lock (_syncLock)
        {
            EnsureOpen();

            string cpuName = "CPU";
            float? cpuTemp = null;
            float? cpuLoad = null;

            string gpuName = "GPU";
            float? gpuTemp = null;
            float? gpuLoad = null;

            float? ramLoad = null;

            if (_computer is not null)
            {
                foreach (var hw in _computer.Hardware)
                {
                    try
                    {
                        hw.Update();
                        foreach (var sub in hw.SubHardware)
                        {
                            sub.Update();
                        }

                        switch (hw.HardwareType)
                        {
                            case HardwareType.Cpu:
                                cpuName = ShortenHardwareName(hw.Name, "CPU");
                                foreach (var sensor in EnumerateAllSensors(hw))
                                {
                                    if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue)
                                    {
                                        if (cpuTemp is null ||
                                            sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("Core Average", StringComparison.OrdinalIgnoreCase))
                                        {
                                            cpuTemp = sensor.Value.Value;
                                        }
                                    }
                                    else if (sensor.SensorType == SensorType.Load && sensor.Value.HasValue &&
                                             sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                                    {
                                        cpuLoad = sensor.Value.Value;
                                    }
                                }
                                break;

                            case HardwareType.GpuAmd:
                            case HardwareType.GpuNvidia:
                            case HardwareType.GpuIntel:
                                // Prefer discrete AMD/Nvidia over integrated if multiple GPUs exist
                                if (gpuTemp is null || hw.HardwareType != HardwareType.GpuIntel)
                                {
                                    gpuName = ShortenHardwareName(hw.Name, "GPU");
                                    foreach (var sensor in EnumerateAllSensors(hw))
                                    {
                                        if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue)
                                        {
                                            if (gpuTemp is null ||
                                                sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                                                sensor.Name.Contains("Edge", StringComparison.OrdinalIgnoreCase))
                                            {
                                                gpuTemp = sensor.Value.Value;
                                            }
                                        }
                                        else if (sensor.SensorType == SensorType.Load && sensor.Value.HasValue &&
                                                 sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase))
                                        {
                                            gpuLoad = sensor.Value.Value;
                                        }
                                    }
                                }
                                break;

                            case HardwareType.Memory:
                                foreach (var sensor in EnumerateAllSensors(hw))
                                {
                                    if (sensor.SensorType == SensorType.Load && sensor.Value.HasValue &&
                                        sensor.Name.Equals("Memory", StringComparison.OrdinalIgnoreCase))
                                    {
                                        ramLoad = sensor.Value.Value;
                                    }
                                }
                                break;
                        }
                    }
                    catch
                    {
                        // Individual sensor provider may fail without elevation; keep reading others.
                    }
                }
            }

            return new HardwareTelemetrySnapshot(
                cpuName,
                cpuTemp,
                cpuLoad,
                gpuName,
                gpuTemp,
                gpuLoad,
                ramLoad,
                DateTimeOffset.UtcNow);
        }
    }

    private void EnsureOpen()
    {
        if (_isOpen) return;

        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = true,
                IsMotherboardEnabled = false,
                IsControllerEnabled = false,
                IsNetworkEnabled = false,
                IsStorageEnabled = false
            };
            _computer.Open();
            _isOpen = true;
        }
        catch
        {
            _computer = null;
            _isOpen = true;
        }
    }

    private static IEnumerable<ISensor> EnumerateAllSensors(IHardware hw)
    {
        foreach (var s in hw.Sensors) yield return s;
        foreach (var sub in hw.SubHardware)
        {
            foreach (var s in sub.Sensors) yield return s;
        }
    }

    private static string ShortenHardwareName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var s = name
            .Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel(R) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Core(TM) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Radeon(TM) ", "Radeon ", StringComparison.OrdinalIgnoreCase)
            .Replace(" Processor", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        return s.Length > 24 ? s[..24].Trim() : s;
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
            _isOpen = false;
        }
    }
}
