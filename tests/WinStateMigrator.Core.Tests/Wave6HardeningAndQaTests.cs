using System.Security.Cryptography;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave6HardeningAndQaTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave6HardeningAndQaTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"waom_w6_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task UnencryptedLargeEntryPreview_NeverTriggersFalsePasswordPrompt()
    {
        var binFile = Path.Combine(_tempRoot, "large_unencrypted.bin");
        var data = new byte[1024 * 1024]; // 1 MB > 256 KB preview limit
        RandomNumberGenerator.Fill(data);
        await File.WriteAllBytesAsync(binFile, data);

        var arc7z = Path.Combine(_tempRoot, "unencrypted_big.7z");
        var createRes = await ArchiveEngineService.CreateArchiveAsync(
            [binFile],
            new ArchiveCreateOptions(arc7z, ArchiveOutputFormat.SevenZip, ArchiveCompressionLevel.Fast));
        Assert.Equal(0, createRes.FailedCount);

        var entries = ArchiveEngineService.ListEntries(arc7z, null, out var listPwReq, out var listErr);
        Assert.False(listPwReq);
        Assert.Null(listErr);
        Assert.Single(entries);

        var (bytes, truncated, prevPwReq, prevErr) = ArchiveEngineService.ExtractSingleEntryToBytes(
            arc7z, entries[0].Index, maxBytes: 256 * 1024, password: null);

        Assert.False(prevPwReq, "Unencrypted >256KB entry MUST NOT report PasswordRequired=true!");
        Assert.Null(prevErr);
        Assert.True(truncated);
        Assert.NotNull(bytes);
        Assert.Equal(256 * 1024, bytes!.Length);
        Assert.Equal(data.Take(256 * 1024), bytes);
    }

    [Fact]
    public void ArchivePasswordStore_DpapiSaveLoadAndForgetRoundtrip()
    {
        var fakeArchivePath = Path.Combine(_tempRoot, "dpapi_vault_test.7z");
        try
        {
            ArchivePasswordStore.SavePassword(fakeArchivePath, "S3cur3#Wave6!");
            var loaded = ArchivePasswordStore.TryGetSavedPassword(fakeArchivePath);
            Assert.Equal("S3cur3#Wave6!", loaded);

            ArchivePasswordStore.ForgetPassword(fakeArchivePath);
            Assert.Null(ArchivePasswordStore.TryGetSavedPassword(fakeArchivePath));
        }
        finally
        {
            ArchivePasswordStore.ForgetPassword(fakeArchivePath);
        }
    }

    [Fact]
    public async Task AdvancedArchiveOptions_TarXzAndVerifyAfterCreateWork()
    {
        var src = Path.Combine(_tempRoot, "doc.txt");
        await File.WriteAllTextAsync(src, "Wave 6 advanced compression check");

        var tarXzPath = Path.Combine(_tempRoot, "bundle.tar.xz");
        var res = await ArchiveEngineService.CreateArchiveAsync(
            [src],
            new ArchiveCreateOptions(
                OutputPath: tarXzPath,
                Format: ArchiveOutputFormat.TarXz,
                Level: ArchiveCompressionLevel.Fast,
                VerifyAfterCreate: true));

        Assert.Equal(0, res.FailedCount);
        Assert.True(res.VerifiedIntact);
        Assert.True(File.Exists(tarXzPath));
    }

    [Fact]
    public void AppSettings_Wave6RgbLightsOutAndAioKeepAliveDefaultTrueAndPersist()
    {
        var cfgPath = Path.Combine(_tempRoot, "w6_settings.json");
        var defaults = new AppSettings();
        Assert.True(defaults.RgbLightsOutOnShutdown);
        Assert.True(defaults.KeepAioVideoAliveInBackground);

        var custom = defaults with
        {
            RgbLightsOutOnShutdown = false,
            KeepAioVideoAliveInBackground = false
        };
        AppSettingsService.Save(custom, cfgPath);

        var reloaded = AppSettingsService.Load(cfgPath);
        Assert.False(reloaded.RgbLightsOutOnShutdown);
        Assert.False(reloaded.KeepAioVideoAliveInBackground);
    }

    [Fact]
    public async Task DevQaDiagnosticsEngine_Has10GbHardCapAndRunsAndCleansSandbox()
    {
        Assert.Equal(10L * 1024 * 1024 * 1024, DevQaDiagnosticsEngine.MaxWriteQuotaBytes);

        var customSandbox = Path.Combine(_tempRoot, "qa_sandbox");
        var engine = new DevQaDiagnosticsEngine(customSandbox);
        var res = await engine.RunSuiteAsync("wave6_rgb_aio_power");

        Assert.Equal(QaSuiteStatus.Passed, res.Status);
        Assert.Equal(0, res.AssertionsFailed);
        Assert.True(res.AssertionsPassed >= 3);

        // Verify suite directory was automatically cleaned up
        var remainingFiles = Directory.Exists(customSandbox)
            ? Directory.EnumerateFiles(customSandbox, "*", SearchOption.AllDirectories).Count()
            : 0;
        Assert.Equal(0, remainingFiles);
    }

    [Fact]
    public void ArchiveNativeHost_ResolvesFromSingleFileNativeDllSearchDirectories()
    {
        var fakeBundleDir = Path.Combine(_tempRoot, "dotnet_singlefile_bundle");
        Directory.CreateDirectory(fakeBundleDir);
        var fake7z = Path.Combine(fakeBundleDir, "7z.dll");
        File.WriteAllText(fake7z, "stub");

        // When BaseDirectory has no 7z.dll (as in single-file publish), NATIVE_DLL_SEARCH_DIRECTORIES must win before C:\Program Files\7-Zip
        var resolved = ArchiveNativeHost.ResolveSevenZipDllPath(nativeSearchDirsOverride: fakeBundleDir);
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
    }
}
