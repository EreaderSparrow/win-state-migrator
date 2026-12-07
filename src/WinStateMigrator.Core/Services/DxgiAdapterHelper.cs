using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Enumerates physical DXGI 1.1 hardware adapters via dxgi.dll COM vtables and builds
/// DirectML GPU (or multi-threaded CPU fallback) ONNX Runtime SessionOptions.
/// </summary>
public static class DxgiAdapterHelper
{
    private static readonly Guid IidIdxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiAdapterFlagSoftware = 0x2;
    private const uint MicrosoftBasicRenderVendorId = 0x1414;

    public static unsafe IReadOnlyList<DxgiGpuAdapterInfo> EnumerateAdapters(bool includeSoftware = false)
    {
        var results = new List<DxgiGpuAdapterInfo>();

        int hr = CreateDXGIFactory1(in IidIdxgiFactory1, out nint factoryPtr);
        if (hr < 0 || factoryPtr == nint.Zero)
        {
            return results;
        }

        try
        {
            void** factoryVtable = *(void***)factoryPtr;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryVtable[12];

            for (uint index = 0; index < 64; index++)
            {
                nint adapterPtr = nint.Zero;
                int enumHr = enumAdapters1(factoryPtr, index, &adapterPtr);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapterPtr == nint.Zero)
                {
                    break;
                }

                try
                {
                    void** adapterVtable = *(void***)adapterPtr;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)adapterVtable[10];

                    DxgiAdapterDesc1 desc = default;
                    if (getDesc1(adapterPtr, &desc) >= 0)
                    {
                        int nameLen = 0;
                        while (nameLen < 128 && desc.Description[nameLen] != '\0')
                        {
                            nameLen++;
                        }

                        string name = nameLen > 0
                            ? new string(desc.Description, 0, nameLen).Trim()
                            : $"GPU Adapter {index}";

                        bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0 ||
                                          desc.VendorId == MicrosoftBasicRenderVendorId;

                        if (!includeSoftware && isSoftware)
                        {
                            continue;
                        }

                        long dedicatedVram = (long)Math.Min((ulong)desc.DedicatedVideoMemory, long.MaxValue);
                        long sharedMem = (long)Math.Min((ulong)desc.SharedSystemMemory, long.MaxValue);

                        results.Add(new DxgiGpuAdapterInfo(
                            DeviceId: (int)index,
                            Name: name,
                            VendorId: desc.VendorId,
                            DedicatedVideoMemoryBytes: dedicatedVram,
                            IsSoftware: isSoftware)
                        {
                            SharedSystemMemoryBytes = sharedMem
                        });
                    }
                }
                finally
                {
                    ReleaseComPointer(adapterPtr);
                }
            }
        }
        catch
        {
            // Return whatever adapters were enumerated cleanly if an exotic driver hook misbehaves.
        }
        finally
        {
            ReleaseComPointer(factoryPtr);
        }

        return results;
    }

    public static IReadOnlyList<DxgiGpuAdapterInfo> EnumerateHardwareAdapters() =>
        EnumerateAdapters(includeSoftware: false);

    public static DxgiGpuAdapterInfo? SelectBestHardwareAdapter(IReadOnlyList<DxgiGpuAdapterInfo>? adapters = null)
    {
        var list = adapters ?? EnumerateHardwareAdapters();
        if (list.Count == 0)
        {
            return null;
        }

        return list
            .Where(a => !a.IsSoftware)
            .OrderByDescending(a => a.IsDiscreteVendor ? 1 : 0)
            .ThenByDescending(a => a.IsDiscreteVendor
                ? a.DedicatedVideoMemoryBytes
                : a.DedicatedVideoMemoryBytes + a.SharedSystemMemoryBytes)
            .ThenBy(a => a.DeviceId)
            .FirstOrDefault();
    }

    public static SessionOptions CreateSessionOptions(
        AiComputeBackend preference,
        out string providerLabel,
        out string deviceName)
    {
        if (preference != AiComputeBackend.CpuOnly)
        {
            var bestAdapter = SelectBestHardwareAdapter();
            if (bestAdapter is not null)
            {
                SessionOptions? dmlOpts = null;
                try
                {
                    dmlOpts = new SessionOptions
                    {
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, // Mandatory for DirectML
                        EnableMemoryPattern = false,                  // Mandatory for DirectML
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                    };
                    dmlOpts.AppendExecutionProvider_DML(bestAdapter.DeviceId);

                    providerLabel = "DirectML";
                    deviceName = bestAdapter.Name;
                    return dmlOpts;
                }
                catch (Exception ex)
                {
                    dmlOpts?.Dispose();
                    LiveTerminalBus.Warn($"DirectML init fell back to CPU on '{bestAdapter.Name}': {ex.Message}");
                }
            }
        }

        int cpuThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        providerLabel = "CPU";
        deviceName = $"CPU ({cpuThreads}-Thread ONNX)";

        return new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_PARALLEL,
            IntraOpNumThreads = cpuThreads,
            InterOpNumThreads = 1,
            EnableMemoryPattern = true,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    public static SessionOptions CreateLightweightCpuSessionOptions(int intraOpThreads = 2)
    {
        return new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(intraOpThreads, 1, 4),
            InterOpNumThreads = 1,
            EnableMemoryPattern = true,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    public static string GetHardwareSummaryBadge()
    {
        var best = SelectBestHardwareAdapter();
        if (best is null)
        {
            return "CPU Mode (Multi-Thread ONNX)";
        }

        int vramGb = (int)Math.Round(best.DedicatedVideoMemoryBytes / (1024.0 * 1024.0 * 1024.0));
        return vramGb >= 1
            ? $"GPU Ready: {best.Name} ({vramGb} GB DirectML)"
            : $"GPU Ready: {best.Name} (DirectML)";
    }

    private static unsafe void ReleaseComPointer(nint ptr)
    {
        if (ptr == nint.Zero) return;
        void** vtable = *(void***)ptr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
        release(ptr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiLuid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public DxgiLuid AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint ppFactory);
}
