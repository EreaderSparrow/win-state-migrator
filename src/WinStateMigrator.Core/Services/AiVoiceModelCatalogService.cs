using System.Diagnostics;
using System.Security.Cryptography;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Manages local storage, streaming HuggingFace downloads with SHA-256 verification,
/// and custom ONNX voice imports under %LOCALAPPDATA%\WinStateMigrator\ai_voices\.
/// </summary>
public sealed class AiVoiceModelCatalogService
{
    public const string ContentVec768FileName = "vec-768-layer-12.onnx";
    public const string ContentVec768Url = "https://huggingface.co/ozada/onnx_rvc/resolve/main/vec-768-layer-12.onnx";
    public const long ContentVec768SizeBytes = 377_655_729L;
    public const string ContentVec768Sha256 = "b3886e7dff1495cda514f94f4680a7b1261e05d6929f5c764cdb17934b413c2a";

    public const string ContentVec256FileName = "vec-256-layer-9.onnx";
    public const string ContentVec256Url = "https://huggingface.co/ozada/onnx_rvc/resolve/main/vec-256-layer-9.onnx";
    public const long ContentVec256SizeBytes = 293_348_935L;
    public const string ContentVec256Sha256 = "61d0d0598803f74d5a4bcba65ca367571889accc0e86196f0982e8e455d56393";

    public const string SwiftPitchFileName = "swift3.onnx";
    public const string SwiftPitchUrl = "https://huggingface.co/AnhP/Vietnamese-RVC-Project/resolve/main/predictors/swift3.onnx";
    public const long SwiftPitchSizeBytes = 135_090L;
    public const string SwiftPitchSha256 = "6385e8c2ebc3872e82c9ff5946228de44cd3be77a750ea53698b7dbfe94b0a22";

    private static readonly HttpClient DefaultHttpClient = CreateDefaultHttpClient();
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    private readonly HttpClient _httpClient;

    public AiVoiceModelCatalogService(string? customRootDirectory = null, HttpClient? httpClient = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(customRootDirectory)
            ? GetDefaultRootDirectory()
            : customRootDirectory;
        BaseModelsDirectory = Path.Combine(RootDirectory, "_base");
        BuiltInModelsDirectory = Path.Combine(RootDirectory, "models");
        CustomModelsDirectory = Path.Combine(RootDirectory, "custom");
        _httpClient = httpClient ?? DefaultHttpClient;
    }

    public string RootDirectory { get; }
    public string BaseModelsDirectory { get; }
    public string BuiltInModelsDirectory { get; }
    public string CustomModelsDirectory { get; }

    public static string GetDefaultRootDirectory() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "ai_voices");

    public string GetContentVec768Path() => Path.Combine(BaseModelsDirectory, ContentVec768FileName);
    public string GetContentVec256Path() => Path.Combine(BaseModelsDirectory, ContentVec256FileName);
    public string GetSwiftPitchPath() => Path.Combine(BaseModelsDirectory, SwiftPitchFileName);

    public IReadOnlyList<AiVoiceModelInfo> GetAllVoiceModels()
    {
        var list = new List<AiVoiceModelInfo>(8);
        list.AddRange(BuildCuratedCatalog(BuiltInModelsDirectory));

        if (Directory.Exists(CustomModelsDirectory))
        {
            var customFiles = Directory.EnumerateFiles(CustomModelsDirectory, "*.onnx", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);

            foreach (var file in customFiles)
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length <= 0) continue;

                    var stem = Path.GetFileNameWithoutExtension(file);
                    var displayTitle = FormatCustomDisplayName(stem);
                    list.Add(new AiVoiceModelInfo(
                        Id: $"custom:{stem}",
                        DisplayName: displayTitle,
                        CategorySubtitle: "Custom imported RVC ONNX voice",
                        RecommendedPitchSemitones: 0.0,
                        NativeSampleRateHz: 40000,
                        ExpectedSizeBytes: fi.Length,
                        DownloadUrl: null,
                        ExpectedSha256: null,
                        IsBuiltIn: false,
                        LocalFilePath: file));
                }
                catch
                {
                    // Ignore inaccessible stray files in custom folder.
                }
            }
        }

        return list;
    }

    public AiVoiceModelInfo? FindVoiceModelById(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            return null;
        }

        var all = GetAllVoiceModels();
        return all.FirstOrDefault(m => m.Id.Equals(voiceId, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(m => !m.IsBuiltIn &&
                                          Path.GetFileNameWithoutExtension(m.LocalFilePath)
                                              .Equals(voiceId, StringComparison.OrdinalIgnoreCase));
    }

    public bool TryResolveReadyModelPaths(
        string? voiceId,
        out AiVoiceModelInfo? voiceModel,
        out string contentVecPath,
        out string? swiftPitchPath,
        out string errorMessage)
    {
        contentVecPath = string.Empty;
        swiftPitchPath = null;

        voiceModel = FindVoiceModelById(voiceId);
        if (voiceModel is null)
        {
            errorMessage = $"AI voice '{voiceId}' was not found in the catalog.";
            return false;
        }

        if (!File.Exists(voiceModel.LocalFilePath) || new FileInfo(voiceModel.LocalFilePath).Length <= 1_000_000)
        {
            errorMessage = $"AI voice '{voiceModel.DisplayName}' is not downloaded yet.";
            return false;
        }

        int embedDim = 768;
        if (!voiceModel.IsBuiltIn)
        {
            var validation = RvcOnnxPipeline.ValidateVoiceModelFile(voiceModel.LocalFilePath);
            if (!validation.IsValid)
            {
                errorMessage = validation.Message;
                return false;
            }
            embedDim = validation.PhoneEmbeddingDim;
        }

        string requiredVecPath = embedDim == 256 ? GetContentVec256Path() : GetContentVec768Path();
        long minExpectedVecSize = embedDim == 256 ? ContentVec256SizeBytes : ContentVec768SizeBytes;
        if (!File.Exists(requiredVecPath) || new FileInfo(requiredVecPath).Length < minExpectedVecSize)
        {
            errorMessage = $"Shared ContentVec ({embedDim}-dim) base model is not downloaded yet.";
            return false;
        }

        contentVecPath = requiredVecPath;
        var swiftPath = GetSwiftPitchPath();
        if (File.Exists(swiftPath) && new FileInfo(swiftPath).Length == SwiftPitchSizeBytes)
        {
            swiftPitchPath = swiftPath;
        }

        errorMessage = string.Empty;
        return true;
    }

    public async Task<AiVoiceModelInfo> EnsureModelAndBaseReadyAsync(
        string voiceId,
        IProgress<AiVoiceDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var model = FindVoiceModelById(voiceId)
                    ?? throw new InvalidOperationException($"Unknown AI voice model ID: '{voiceId}'.");

        EnsureDirectoriesExist();

        await DownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-resolve inside lock in case another caller just finished downloading.
            model = FindVoiceModelById(voiceId)
                    ?? throw new InvalidOperationException($"Unknown AI voice model ID: '{voiceId}'.");

            int requiredEmbedDim = 768;
            if (!model.IsBuiltIn)
            {
                if (!File.Exists(model.LocalFilePath))
                {
                    throw new FileNotFoundException($"Custom ONNX voice file is missing: {model.LocalFilePath}");
                }

                var validation = RvcOnnxPipeline.ValidateVoiceModelFile(model.LocalFilePath);
                if (!validation.IsValid)
                {
                    throw new InvalidDataException(validation.Message);
                }

                requiredEmbedDim = validation.PhoneEmbeddingDim;
            }

            var downloads = new List<DownloadSpec>(3);

            var swiftPath = GetSwiftPitchPath();
            if (!IsExistingFileValid(swiftPath, SwiftPitchSizeBytes))
            {
                downloads.Add(new DownloadSpec(
                    "Downloading Swift F0 Pitch Predictor",
                    SwiftPitchUrl,
                    swiftPath,
                    SwiftPitchSizeBytes,
                    SwiftPitchSha256));
            }

            if (requiredEmbedDim == 256)
            {
                var vec256Path = GetContentVec256Path();
                if (!IsExistingFileValid(vec256Path, ContentVec256SizeBytes))
                {
                    downloads.Add(new DownloadSpec(
                        "Downloading Shared ContentVec v1 Base (256-dim)",
                        ContentVec256Url,
                        vec256Path,
                        ContentVec256SizeBytes,
                        ContentVec256Sha256));
                }
            }
            else
            {
                var vec768Path = GetContentVec768Path();
                if (!IsExistingFileValid(vec768Path, ContentVec768SizeBytes))
                {
                    downloads.Add(new DownloadSpec(
                        "Downloading Shared ContentVec v2 Base (768-dim, one-time)",
                        ContentVec768Url,
                        vec768Path,
                        ContentVec768SizeBytes,
                        ContentVec768Sha256));
                }
            }

            if (model.IsBuiltIn && !IsExistingFileValid(model.LocalFilePath, model.ExpectedSizeBytes))
            {
                if (string.IsNullOrWhiteSpace(model.DownloadUrl) || string.IsNullOrWhiteSpace(model.ExpectedSha256))
                {
                    throw new InvalidOperationException($"Built-in model '{model.Id}' is missing download metadata.");
                }

                downloads.Add(new DownloadSpec(
                    $"Downloading {model.DisplayName}",
                    model.DownloadUrl,
                    model.LocalFilePath,
                    model.ExpectedSizeBytes,
                    model.ExpectedSha256));
            }

            if (downloads.Count == 0)
            {
                progress?.Report(new AiVoiceDownloadProgress(
                    $"{model.DisplayName} Ready",
                    100.0,
                    model.ExpectedSizeBytes,
                    model.ExpectedSizeBytes));
                return FindVoiceModelById(model.Id) ?? model;
            }

            long grandTotalBytes = downloads.Sum(d => d.ExpectedBytes);
            long completedPriorBytes = 0;

            foreach (var item in downloads)
            {
                LiveTerminalBus.Info($"{item.StageLabel} ({item.ExpectedBytes / (1024.0 * 1024.0):0.0} MB) → {Path.GetFileName(item.DestinationPath)}");
                await DownloadAndVerifySingleFileAsync(
                    item,
                    completedPriorBytes,
                    grandTotalBytes,
                    progress,
                    ct).ConfigureAwait(false);
                completedPriorBytes += item.ExpectedBytes;
                LiveTerminalBus.Success($"Verified SHA-256 for {Path.GetFileName(item.DestinationPath)}.");
            }

            progress?.Report(new AiVoiceDownloadProgress(
                $"{model.DisplayName} Ready",
                100.0,
                grandTotalBytes,
                grandTotalBytes));

            return FindVoiceModelById(model.Id) ?? model;
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    public AiVoiceModelInfo ImportCustomOnnxModel(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Selected ONNX voice model file does not exist.", sourceFilePath);
        }

        var validation = RvcOnnxPipeline.ValidateVoiceModelFile(sourceFilePath);
        if (!validation.IsValid)
        {
            throw new InvalidDataException(validation.Message);
        }

        EnsureDirectoriesExist();

        string rawStem = Path.GetFileNameWithoutExtension(sourceFilePath);
        string safeStem = SanitizeFileStem(rawStem);
        string destPath = Path.Combine(CustomModelsDirectory, $"{safeStem}.onnx");

        if (!Path.GetFullPath(sourceFilePath).Equals(Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceFilePath, destPath, overwrite: true);
        }

        var fi = new FileInfo(destPath);
        LiveTerminalBus.Success($"Imported custom RVC ONNX voice '{safeStem}.onnx' ({validation.PhoneEmbeddingDim}-dim).");

        return new AiVoiceModelInfo(
            Id: $"custom:{safeStem}",
            DisplayName: FormatCustomDisplayName(safeStem),
            CategorySubtitle: $"Custom imported RVC {(validation.PhoneEmbeddingDim == 768 ? "v2" : "v1")} ONNX voice",
            RecommendedPitchSemitones: 0.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: fi.Length,
            DownloadUrl: null,
            ExpectedSha256: null,
            IsBuiltIn: false,
            LocalFilePath: destPath);
    }

    public bool DeleteVoiceModel(string voiceId)
    {
        var model = FindVoiceModelById(voiceId);
        if (model is null || !File.Exists(model.LocalFilePath))
        {
            return false;
        }

        File.Delete(model.LocalFilePath);
        LiveTerminalBus.Info($"Removed local AI voice model file '{Path.GetFileName(model.LocalFilePath)}'.");
        return true;
    }

    private async Task DownloadAndVerifySingleFileAsync(
        DownloadSpec spec,
        long completedPriorBytes,
        long grandTotalBytes,
        IProgress<AiVoiceDownloadProgress>? progress,
        CancellationToken ct)
    {
        var parentDir = Path.GetDirectoryName(spec.DestinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string partPath = $"{spec.DestinationPath}.{Guid.NewGuid():N}.part";

        try
        {
            using var response = await _httpClient.GetAsync(
                spec.Url,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 131_072,
                useAsync: true))
            {
                var buffer = new byte[131_072];
                long receivedForFile = 0;
                long lastReportTick = 0;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    receivedForFile += read;

                    long nowTick = Stopwatch.GetTimestamp();
                    if (progress is not null &&
                        (Stopwatch.GetElapsedTime(lastReportTick, nowTick).TotalMilliseconds >= 50 ||
                         receivedForFile >= spec.ExpectedBytes))
                    {
                        lastReportTick = nowTick;
                        long overallReceived = completedPriorBytes + receivedForFile;
                        double pct = grandTotalBytes > 0
                            ? Math.Clamp(overallReceived * 100.0 / grandTotalBytes, 0.0, 99.9)
                            : 0.0;
                        progress.Report(new AiVoiceDownloadProgress(
                            spec.StageLabel,
                            pct,
                            overallReceived,
                            grandTotalBytes));
                    }
                }
            }

            string actualHex = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!actualHex.Equals(spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"SHA-256 verification failed for '{Path.GetFileName(spec.DestinationPath)}'. " +
                    $"Expected {spec.ExpectedSha256}, got {actualHex}.");
            }

            File.Move(partPath, spec.DestinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(partPath))
            {
                try { File.Delete(partPath); } catch { }
            }
        }
    }

    private void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(BaseModelsDirectory);
        Directory.CreateDirectory(BuiltInModelsDirectory);
        Directory.CreateDirectory(CustomModelsDirectory);
    }

    private static bool IsExistingFileValid(string path, long expectedSizeBytes)
    {
        if (!File.Exists(path)) return false;
        try
        {
            return new FileInfo(path).Length == expectedSizeBytes;
        }
        catch
        {
            return false;
        }
    }

    private static List<AiVoiceModelInfo> BuildCuratedCatalog(string modelsDir) =>
    [
        new(
            Id: "rick_grimes",
            DisplayName: "AI Rick Grimes (TWD)",
            CategorySubtitle: "Gritty Walking Dead sheriff • 48 kHz HD",
            RecommendedPitchSemitones: 0.0,
            NativeSampleRateHz: 48000,
            ExpectedSizeBytes: 115_228_463L,
            DownloadUrl: "https://github.com/EreaderSparrow/win-state-migrator/releases/download/v1.7.1/rick_grimes.onnx",
            ExpectedSha256: "aa6897588f6e101bf2661b08a6da2e80352e67dd7d4abedc46c417e26bef48e0",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "rick_grimes.onnx")),
        new(
            Id: "lana",
            DisplayName: "AI Sultry Feminine",
            CategorySubtitle: "Velvety realistic female voice",
            RecommendedPitchSemitones: 10.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: 110_925_800L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/lana.onnx",
            ExpectedSha256: "e457328e346e7cad5fcceb2e030a8045aafc0aff7905375ffb916bfdbdceccb2",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "lana.onnx")),
        new(
            Id: "woman_2",
            DisplayName: "AI Anime / Bright Girl",
            CategorySubtitle: "Sweet expressive anime & VTuber voice",
            RecommendedPitchSemitones: 12.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: 110_925_800L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/woman_2.onnx",
            ExpectedSha256: "fad68092dfaf6c19dad0c4974a2b052269cf41afeb19833243c6b3048c859613",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "woman_2.onnx")),
        new(
            Id: "woman_3",
            DisplayName: "AI Studio HD Woman",
            CategorySubtitle: "48 kHz crystal-clear realistic woman",
            RecommendedPitchSemitones: 12.0,
            NativeSampleRateHz: 48000,
            ExpectedSizeBytes: 115_644_712L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/woman_3.onnx",
            ExpectedSha256: "c6c9910893c15cf5bdf9a23ac1428e6973ba9f775028f31ce0241133b32fb5f6",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "woman_3.onnx")),
        new(
            Id: "woman_1",
            DisplayName: "AI Natural Girl",
            CategorySubtitle: "Warm conversational feminine voice",
            RecommendedPitchSemitones: 12.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: 110_925_800L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/woman_1.onnx",
            ExpectedSha256: "dade8e8c5b1e637fc934fbfa706262ac855c267c2b3c826dd71f0df6d9317db1",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "woman_1.onnx")),
        new(
            Id: "travisscottv2",
            DisplayName: "AI Afro Melodic Baritone",
            CategorySubtitle: "Deep resonant male vocal timbre",
            RecommendedPitchSemitones: -2.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: 110_925_800L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/travisscottv2.onnx",
            ExpectedSha256: "b10c1c4d56c068fc35bbde50489da86f1766c5112acaccf294dd93e952f81740",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "travisscottv2.onnx")),
        new(
            Id: "donaldtrump",
            DisplayName: "AI Deep Narrator / Speaker",
            CategorySubtitle: "Bold recognizable deep male voice",
            RecommendedPitchSemitones: -2.0,
            NativeSampleRateHz: 40000,
            ExpectedSizeBytes: 110_925_800L,
            DownloadUrl: "https://huggingface.co/ozada/onnx_rvc/resolve/main/donaldtrump.onnx",
            ExpectedSha256: "7ff2a49c3f0ffff9e7101593d83f0f029eaa71d61c0e37ec81cb451d7a269ba0",
            IsBuiltIn: true,
            LocalFilePath: Path.Combine(modelsDir, "donaldtrump.onnx"))
    ];

    private static string SanitizeFileStem(string rawStem)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(rawStem.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "custom_voice" : cleaned;
    }

    private static string FormatCustomDisplayName(string stem)
    {
        var readable = stem.Replace('_', ' ').Replace('-', ' ').Trim();
        return string.IsNullOrWhiteSpace(readable) ? "Custom AI Voice" : $"Custom: {readable}";
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.7");
        return client;
    }

    private sealed record DownloadSpec(
        string StageLabel,
        string Url,
        string DestinationPath,
        long ExpectedBytes,
        string ExpectedSha256);
}
