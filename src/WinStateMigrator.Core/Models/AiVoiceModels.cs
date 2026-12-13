namespace WinStateMigrator.Core.Models;

public enum AiComputeBackend
{
    AutoGpu,
    DirectMlDiscreteGpu,
    CpuOnly
}

public enum AiVoiceStreamingMethod
{
    MethodA_LowLatencySola = 0,
    MethodB_LookaheadContextHd = 1,
    MethodC_HybridConsonantExpander = 2
}

public sealed record DxgiGpuAdapterInfo(
    int DeviceId,
    string Name,
    uint VendorId,
    long DedicatedVideoMemoryBytes,
    bool IsSoftware)
{
    public long SharedSystemMemoryBytes { get; init; }

    public string VendorName => VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => "GPU"
    };

    public long VramMb => DedicatedVideoMemoryBytes / (1024L * 1024L);

    public bool IsDiscreteVendor => VendorId is 0x10DE or 0x1002;
}

public sealed record AiVoiceModelInfo(
    string Id,
    string DisplayName,
    string CategorySubtitle,
    double RecommendedPitchSemitones,
    int NativeSampleRateHz,
    long ExpectedSizeBytes,
    string? DownloadUrl,
    string? ExpectedSha256,
    bool IsBuiltIn,
    string LocalFilePath)
{
    public bool IsDownloaded =>
        !string.IsNullOrWhiteSpace(LocalFilePath) &&
        File.Exists(LocalFilePath) &&
        new FileInfo(LocalFilePath).Length > 1_000_000;

    public string SizeDisplayMb => $"{ExpectedSizeBytes / (1024.0 * 1024.0):0} MB";
}

public sealed record AiVoiceDownloadProgress(
    string StageLabel,
    double Percent,
    long BytesReceived,
    long TotalBytes);

public sealed record AiVoiceEngineDiagnostics(
    string ActiveExecutionProvider,
    string ActiveDeviceName,
    double LastInferenceMs,
    double HopBudgetMs,
    int OutputSampleRateHz)
{
    public AiVoiceStreamingMethod StreamingMethod { get; init; } = AiVoiceStreamingMethod.MethodA_LowLatencySola;
}

public sealed record AiVoiceModelValidationResult(
    bool IsValid,
    int PhoneEmbeddingDim,
    int FixedRvcFrames,
    string Message);
