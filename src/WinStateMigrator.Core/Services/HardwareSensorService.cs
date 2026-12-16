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
    DateTimeOffset CapturedUtc,
    double? CpuPowerWatts = null,
    double? CpuClockGhz = null,
    double? GpuPowerWatts = null,
    double? GpuHotspotTempC = null,
    double? GpuFanRpm = null,
    double? RamUsedGb = null,
    double? RamTotalGb = null,
    double? PumpRpm = null,
    double? FanRpm = null);

/// <summary>
/// Reads live CPU, GPU, RAM, and Motherboard SuperIO (pump/fan) telemetry using LibreHardwareMonitorLib
/// (100% embedded, zero external apps) with deterministic discrete GPU selection and a 500 ms poll cache.
/// </summary>
public sealed class HardwareSensorService : IDisposable
{
    private const int DefaultMinRefreshIntervalMs = 500;
    private const int OpenRetryBackoffMs = 15_000;
    private const int MaxConsecutiveOpenFailures = 6;

    private readonly object _syncLock = new();
    private Computer? _computer;
    private bool _isOpen;
    private long _nextOpenRetryTickMs;
    private int _consecutiveOpenFailures;
    private HardwareTelemetrySnapshot? _cachedSnapshot;
    private long _lastCaptureTickMs;

    public HardwareTelemetrySnapshot Capture() => Capture(DefaultMinRefreshIntervalMs);

    public HardwareTelemetrySnapshot Capture(int minRefreshIntervalMs)
    {
        lock (_syncLock)
        {
            long nowTick = Environment.TickCount64;
            if (minRefreshIntervalMs > 0 &&
                _cachedSnapshot is not null &&
                (nowTick - _lastCaptureTickMs) < minRefreshIntervalMs)
            {
                return _cachedSnapshot;
            }

            EnsureOpen();

            string cpuName = "CPU";
            float? cpuTemp = null;
            int cpuTempPriority = 0;
            float? cpuLoad = null;
            int cpuLoadPriority = 0;
            double? cpuPowerWatts = null;
            int cpuPowerPriority = 0;
            double? cpuClockGhz = null;

            string gpuName = "GPU";
            float? gpuTemp = null;
            float? gpuLoad = null;
            double? gpuPowerWatts = null;
            double? gpuHotspotTempC = null;
            double? gpuFanRpm = null;
            int bestGpuScore = int.MinValue;

            float? ramLoad = null;
            double? ramUsedGb = null;
            double? ramAvailableGb = null;

            double? pumpRpm = null;
            int bestPumpScore = int.MinValue;
            double? fanRpm = null;
            int bestFanScore = int.MinValue;

            if (_computer is not null)
            {
                foreach (var hw in _computer.Hardware)
                {
                    try
                    {
                        UpdateHardwareTree(hw);

                        switch (hw.HardwareType)
                        {
                            case HardwareType.Cpu:
                                cpuName = ShortenHardwareName(hw.Name, "CPU");
                                double clockSumMhz = 0;
                                int clockCount = 0;
                                double fallbackClockSumMhz = 0;
                                int fallbackClockCount = 0;

                                foreach (var sensor in EnumerateAllSensors(hw))
                                {
                                    if (!sensor.Value.HasValue || !float.IsFinite(sensor.Value.Value))
                                    {
                                        continue;
                                    }

                                    float val = sensor.Value.Value;

                                    switch (sensor.SensorType)
                                    {
                                        case SensorType.Temperature:
                                            int tPrio = GetCpuTempPriority(sensor.Name);
                                            if (tPrio > cpuTempPriority)
                                            {
                                                cpuTemp = val;
                                                cpuTempPriority = tPrio;
                                            }
                                            break;

                                        case SensorType.Load:
                                            int lPrio = sensor.Name.Equals("CPU Total", StringComparison.OrdinalIgnoreCase)
                                                ? 2
                                                : (sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
                                            if (lPrio > cpuLoadPriority)
                                            {
                                                cpuLoad = val;
                                                cpuLoadPriority = lPrio;
                                            }
                                            break;

                                        case SensorType.Power when val >= 0f:
                                            int pPrio = GetCpuPowerPriority(sensor.Name);
                                            if (pPrio > cpuPowerPriority)
                                            {
                                                cpuPowerWatts = val;
                                                cpuPowerPriority = pPrio;
                                            }
                                            break;

                                        case SensorType.Clock:
                                            if (sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                                                !sensor.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase) &&
                                                val > 100f)
                                            {
                                                clockSumMhz += val;
                                                clockCount++;
                                            }
                                            else if (!sensor.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase) &&
                                                     !sensor.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase) &&
                                                     val > 200f)
                                            {
                                                fallbackClockSumMhz += val;
                                                fallbackClockCount++;
                                            }
                                            break;
                                    }
                                }

                                if (clockCount > 0)
                                {
                                    cpuClockGhz = (clockSumMhz / clockCount) / 1000.0;
                                }
                                else if (fallbackClockCount > 0)
                                {
                                    cpuClockGhz = (fallbackClockSumMhz / fallbackClockCount) / 1000.0;
                                }
                                break;

                            case HardwareType.GpuNvidia:
                            case HardwareType.GpuAmd:
                            case HardwareType.GpuIntel:
                                int gpuScore = ScoreGpuHardware(hw);
                                if (gpuScore > bestGpuScore)
                                {
                                    bestGpuScore = gpuScore;
                                    gpuName = ShortenHardwareName(hw.Name, "GPU");
                                    ExtractGpuSensors(
                                        hw,
                                        out gpuTemp,
                                        out gpuLoad,
                                        out gpuPowerWatts,
                                        out gpuHotspotTempC,
                                        out gpuFanRpm);
                                }
                                break;

                            case HardwareType.Memory:
                                foreach (var sensor in EnumerateAllSensors(hw))
                                {
                                    if (!sensor.Value.HasValue || !float.IsFinite(sensor.Value.Value))
                                    {
                                        continue;
                                    }

                                    float val = sensor.Value.Value;
                                    if (sensor.SensorType == SensorType.Load &&
                                        sensor.Name.Equals("Memory", StringComparison.OrdinalIgnoreCase))
                                    {
                                        ramLoad = val;
                                    }
                                    else if (sensor.SensorType == SensorType.Data && val >= 0f)
                                    {
                                        if (sensor.Name.Equals("Memory Used", StringComparison.OrdinalIgnoreCase))
                                        {
                                            ramUsedGb = val;
                                        }
                                        else if (sensor.Name.Equals("Memory Available", StringComparison.OrdinalIgnoreCase))
                                        {
                                            ramAvailableGb = val;
                                        }
                                    }
                                }
                                break;

                            case HardwareType.Motherboard:
                            case HardwareType.SuperIO:
                            case HardwareType.Cooler:
                            case HardwareType.EmbeddedController:
                                foreach (var sensor in EnumerateAllSensors(hw))
                                {
                                    if (sensor.SensorType != SensorType.Fan ||
                                        !sensor.Value.HasValue ||
                                        !float.IsFinite(sensor.Value.Value))
                                    {
                                        continue;
                                    }

                                    float rpm = sensor.Value.Value;
                                    if (rpm < 0f || rpm >= 25000f)
                                    {
                                        continue;
                                    }

                                    var name = sensor.Name ?? string.Empty;
                                    if (IsPumpHeaderName(name))
                                    {
                                        int score = (rpm > 0f ? 10 : 0) +
                                                    (name.Contains("Pump", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("AIO", StringComparison.OrdinalIgnoreCase)
                                                        ? 3
                                                        : 1);
                                        if (score > bestPumpScore)
                                        {
                                            bestPumpScore = score;
                                            pumpRpm = rpm;
                                        }
                                    }

                                    if (!IsStrictPumpHeaderName(name))
                                    {
                                        int score = (rpm > 0f ? 10 : 0) + GetMotherboardFanPriority(name);
                                        if (score > bestFanScore)
                                        {
                                            bestFanScore = score;
                                            fanRpm = rpm;
                                        }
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

            double? ramTotalGb = ramUsedGb.HasValue && ramAvailableGb.HasValue
                ? ramUsedGb.Value + ramAvailableGb.Value
                : null;

            if (!ramLoad.HasValue && ramUsedGb.HasValue && ramTotalGb.HasValue && ramTotalGb.Value > 0)
            {
                ramLoad = (float)(ramUsedGb.Value / ramTotalGb.Value * 100.0);
            }

            var snapshot = new HardwareTelemetrySnapshot(
                cpuName,
                cpuTemp,
                cpuLoad,
                gpuName,
                gpuTemp,
                gpuLoad,
                ramLoad,
                DateTimeOffset.UtcNow,
                cpuPowerWatts,
                cpuClockGhz,
                gpuPowerWatts,
                gpuHotspotTempC,
                gpuFanRpm,
                ramUsedGb,
                ramTotalGb,
                pumpRpm,
                fanRpm);

            _cachedSnapshot = snapshot;
            _lastCaptureTickMs = Environment.TickCount64;
            return snapshot;
        }
    }

    private void EnsureOpen()
    {
        if (_isOpen && _computer is not null) return;
        if (_consecutiveOpenFailures >= MaxConsecutiveOpenFailures) return;
        if (Environment.TickCount64 < _nextOpenRetryTickMs) return;

        try
        {
            var comp = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = true,
                IsMotherboardEnabled = true,
                IsControllerEnabled = false,
                IsNetworkEnabled = false,
                IsStorageEnabled = false
            };
            comp.Open();
            _computer = comp;
            _isOpen = true;
            _consecutiveOpenFailures = 0;
            _nextOpenRetryTickMs = 0;
        }
        catch (Exception ex)
        {
            _computer = null;
            _isOpen = false;
            _consecutiveOpenFailures++;
            _nextOpenRetryTickMs = Environment.TickCount64 + OpenRetryBackoffMs;
            LiveTerminalBus.Warn($"Hardware sensor init attempt {_consecutiveOpenFailures}/{MaxConsecutiveOpenFailures} failed (will retry in {OpenRetryBackoffMs / 1000}s): {ex.Message}");
        }
    }

    private static void UpdateHardwareTree(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware)
        {
            try
            {
                UpdateHardwareTree(sub);
            }
            catch
            {
                // Ignore failing sub-hardware nodes
            }
        }
    }

    private static IEnumerable<ISensor> EnumerateAllSensors(IHardware hw)
    {
        foreach (var s in hw.Sensors) yield return s;
        foreach (var sub in hw.SubHardware)
        {
            foreach (var s in EnumerateAllSensors(sub)) yield return s;
        }
    }

    private static int GetCpuTempPriority(string name)
    {
        if (name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Core Average", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (name.Contains("Core Max", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("CCD", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 1;
    }

    private static int GetCpuPowerPriority(string name)
    {
        if (name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Package", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PPT", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (name.Contains("Package", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (name.Contains("Cores", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 1;
    }

    private static int ScoreGpuHardware(IHardware hw)
    {
        bool isDiscrete = IsDiscreteGpu(hw.HardwareType, hw.Name);
        int score = isDiscrete ? 100 : 10;

        bool hasTemp = false;
        bool hasFan = false;
        bool hasPower = false;
        bool hasLoad = false;

        foreach (var sensor in EnumerateAllSensors(hw))
        {
            if (!sensor.Value.HasValue || !float.IsFinite(sensor.Value.Value))
            {
                continue;
            }

            switch (sensor.SensorType)
            {
                case SensorType.Temperature: hasTemp = true; break;
                case SensorType.Fan: hasFan = true; break;
                case SensorType.Power: hasPower = true; break;
                case SensorType.Load: hasLoad = true; break;
            }
        }

        if (hasTemp) score += 4;
        if (hasFan) score += 3;
        if (hasPower) score += 2;
        if (hasLoad) score += 1;
        return score;
    }

    internal static bool IsDiscreteGpu(HardwareType hardwareType, string? name)
    {
        var n = name ?? string.Empty;
        switch (hardwareType)
        {
            case HardwareType.GpuNvidia:
                return true;

            case HardwareType.GpuIntel:
                return n.Contains("Arc", StringComparison.OrdinalIgnoreCase);

            case HardwareType.GpuAmd:
                bool looksLikeDiscreteModel =
                    n.Contains("RX", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("XT", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Pro", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("VII", StringComparison.OrdinalIgnoreCase);
                if (looksLikeDiscreteModel)
                {
                    return true;
                }

                bool looksLikeIntegrated =
                    n.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("760M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("660M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("890M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("880M", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("APU", StringComparison.OrdinalIgnoreCase);
                return !looksLikeIntegrated;

            default:
                return false;
        }
    }

    private static void ExtractGpuSensors(
        IHardware hw,
        out float? gpuTemp,
        out float? gpuLoad,
        out double? gpuPowerWatts,
        out double? gpuHotspotTempC,
        out double? gpuFanRpm)
    {
        gpuTemp = null;
        int tempPrio = 0;
        gpuLoad = null;
        int loadPrio = 0;
        gpuPowerWatts = null;
        int powerPrio = 0;
        gpuHotspotTempC = null;
        int hotspotPrio = 0;
        gpuFanRpm = null;
        int fanScore = int.MinValue;

        foreach (var sensor in EnumerateAllSensors(hw))
        {
            if (!sensor.Value.HasValue || !float.IsFinite(sensor.Value.Value))
            {
                continue;
            }

            float val = sensor.Value.Value;
            var sName = sensor.Name ?? string.Empty;

            switch (sensor.SensorType)
            {
                case SensorType.Temperature:
                    if (sName.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) ||
                        sName.Contains("Hotspot", StringComparison.OrdinalIgnoreCase) ||
                        sName.Contains("Junction", StringComparison.OrdinalIgnoreCase))
                    {
                        int hPrio = sName.Contains("Hot", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                        if (hPrio > hotspotPrio)
                        {
                            gpuHotspotTempC = val;
                            hotspotPrio = hPrio;
                        }
                    }

                    int tPrio = sName.Contains("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("Edge", StringComparison.OrdinalIgnoreCase)
                        ? 3
                        : (!sName.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) &&
                           !sName.Contains("Hotspot", StringComparison.OrdinalIgnoreCase) &&
                           !sName.Contains("Memory", StringComparison.OrdinalIgnoreCase)
                            ? 2
                            : 1);
                    if (tPrio > tempPrio)
                    {
                        gpuTemp = val;
                        tempPrio = tPrio;
                    }
                    break;

                case SensorType.Load:
                    int lPrio = sName.Contains("GPU Core", StringComparison.OrdinalIgnoreCase)
                        ? 2
                        : (sName.Contains("D3D 3D", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
                    if (lPrio > loadPrio)
                    {
                        gpuLoad = val;
                        loadPrio = lPrio;
                    }
                    break;

                case SensorType.Power when val >= 0f:
                    int pPrio = sName.Contains("GPU Package", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("GPU Power", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("Total Board Power", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("GPU Total", StringComparison.OrdinalIgnoreCase) ||
                                sName.Equals("Package", StringComparison.OrdinalIgnoreCase)
                        ? 3
                        : (sName.Contains("Board", StringComparison.OrdinalIgnoreCase) ||
                           sName.Contains("Core", StringComparison.OrdinalIgnoreCase)
                            ? 2
                            : 1);
                    if (pPrio > powerPrio)
                    {
                        gpuPowerWatts = val;
                        powerPrio = pPrio;
                    }
                    break;

                case SensorType.Fan when val >= 0f && val < 25000f:
                    int score = (val > 0f ? 10 : 0) +
                                (sName.Contains("GPU Fan", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
                    if (score > fanScore)
                    {
                        gpuFanRpm = val;
                        fanScore = score;
                    }
                    break;
            }
        }
    }

    private static bool IsPumpHeaderName(string name) =>
        name.Contains("Pump", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AIO", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("W_PUMP", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Water", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("OPT", StringComparison.OrdinalIgnoreCase);

    private static bool IsStrictPumpHeaderName(string name) =>
        name.Contains("Pump", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AIO", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("W_PUMP", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Water", StringComparison.OrdinalIgnoreCase);

    private static int GetMotherboardFanPriority(string name)
    {
        if (name.Contains("CPU", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("OPT", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (name.Contains("CHA", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("SYS", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Case", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("System", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 1;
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
            _cachedSnapshot = null;
            _lastCaptureTickMs = 0;
        }
    }
}
