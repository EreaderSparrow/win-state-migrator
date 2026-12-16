using System.Text;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class Wave4HardwareResilienceTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave4HardwareResilienceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_wave4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void FileManagement_TryParseRecycleBinInfoFile_ParsesWin10Win11Version2Header()
    {
        var origPath = @"C:\Users\Tarik\Desktop\New Text Document.txt";
        var metaFile = Path.Combine(_tempRoot, "$IABCDEF.txt");

        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.Unicode))
        {
            bw.Write(2L); // Version 2 (Win10/11)
            bw.Write(128L); // Size
            bw.Write(DateTime.UtcNow.ToFileTimeUtc());
            var pathChars = origPath + "\0";
            bw.Write(pathChars.Length);
            bw.Write(Encoding.Unicode.GetBytes(pathChars));
            File.WriteAllBytes(metaFile, ms.ToArray());
        }

        Assert.True(FileManagementService.TryParseRecycleBinInfoFile(metaFile, out var parsedPath, out var delTicks));
        Assert.Equal(origPath, parsedPath);
        Assert.True(delTicks > 0);
    }

    [Fact]
    public void DisplayLayout_ClampWindowRectToMonitors_BringsOffscreenWindowBackIntoVisibleWorkArea()
    {
        var monitors = new[]
        {
            new DisplayMonitorInfo(
                Index: 1,
                DeviceName: @"\\.\DISPLAY1",
                IsPrimary: true,
                Left: 0, Top: 0, Width: 1920, Height: 1080,
                WorkLeft: 0, WorkTop: 0, WorkWidth: 1920, WorkHeight: 1040)
        };

        // Window saved on a disconnected 2nd monitor at x=2500..3500
        var (l, t, r, b) = DisplayLayoutService.ClampWindowRectToMonitors(2500, 100, 3500, 800, monitors);
        Assert.InRange(l, 0, 1920);
        Assert.InRange(r, l + 200, 1920);
        Assert.InRange(t, 0, 1040);
        Assert.InRange(b, t + 150, 1040);
    }

    [Fact]
    public void SoundCustomizer_AntiClippingPreampAndConfigTxtPreservation()
    {
        // +6 dB boost with 0 dB user preamp -> automatic -6 dB anti-clipping attenuation
        Assert.Equal(-6.0, SoundCustomizerService.ComputeAntiClippingPreampDb(0.0, 6.0), precision: 2);
        // Already attenuated -8 dB with +6 dB boost -> peak is -2 dB (safe), preserve -8 dB
        Assert.Equal(-8.0, SoundCustomizerService.ComputeAntiClippingPreampDb(-8.0, 6.0), precision: 2);
        // No boost -> keep user preamp untouched
        Assert.Equal(2.0, SoundCustomizerService.ComputeAntiClippingPreampDb(2.0, 0.0), precision: 2);

        // Existing Equalizer APO config.txt with Peace include must be preserved!
        var cfgPath = Path.Combine(_tempRoot, "config.txt");
        File.WriteAllText(cfgPath, "Include: peace.txt\r\nPreamp: -2 dB\r\n");

        SoundCustomizerService.EnsureCleanWaomMainConfig(cfgPath);
        var updated = File.ReadAllText(cfgPath);
        Assert.Contains("Include: peace.txt", updated);
        Assert.Contains("Preamp: -2 dB", updated);
        Assert.Contains($"Include: {SoundCustomizerService.WinStateIncludeFileName}", updated);
        Assert.True(File.Exists(cfgPath + ".before_winstate.bak"));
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
}
