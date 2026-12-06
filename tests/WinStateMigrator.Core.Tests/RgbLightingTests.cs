using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class RgbLightingTests
{
    [Theory]
    [InlineData("#FF00AA", true, 255, 0, 170)]
    [InlineData("00ffcc", true, 0, 255, 204)]
    [InlineData(" #123456 ", true, 0x12, 0x34, 0x56)]
    [InlineData("#FFF", false, 0, 0, 0)]
    [InlineData("nothex", false, 0, 0, 0)]
    [InlineData("", false, 0, 0, 0)]
    public void TryParseHexColor_ParsesValidAndRejectsInvalid(string input, bool expectedOk, byte expectedR, byte expectedG, byte expectedB)
    {
        var ok = RgbLightingService.TryParseHexColor(input, out var r, out var g, out var b);

        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedR, r);
            Assert.Equal(expectedG, g);
            Assert.Equal(expectedB, b);
            Assert.Equal($"#{expectedR:X2}{expectedG:X2}{expectedB:X2}", RgbLightingService.ToHex(r, g, b));
        }
    }

    [Theory]
    [InlineData(0, 1.0, 1.0, 255, 0, 0)]
    [InlineData(120, 1.0, 1.0, 0, 255, 0)]
    [InlineData(240, 1.0, 1.0, 0, 0, 255)]
    [InlineData(360, 1.0, 1.0, 255, 0, 0)]
    [InlineData(0, 0.0, 1.0, 255, 255, 255)]
    [InlineData(180, 1.0, 0.0, 0, 0, 0)]
    public void HsvToRgb_ProducesExpectedPrimaryColors(double hue, double sat, double val, byte expectedR, byte expectedG, byte expectedB)
    {
        var (r, g, b) = RgbLightingService.HsvToRgb(hue, sat, val);

        Assert.Equal(expectedR, r);
        Assert.Equal(expectedG, g);
        Assert.Equal(expectedB, b);
    }

    [Fact]
    public void SaveAndLoadProfiles_RoundTripsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinStateMigrator_RgbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "rgb_profiles.json");

        try
        {
            var profiles = new List<RgbLightingProfile>
            {
                new("p1", "Cyberpunk Cyan", RgbEffectKind.Static, 0, 240, 255, 50, DateTimeOffset.UtcNow),
                new("p2", "Night Stealth", RgbEffectKind.LightsOut, 0, 0, 0, 20, DateTimeOffset.UtcNow),
                new("p3", "Rainbow Flow", RgbEffectKind.RainbowWave, 255, 0, 128, 75, DateTimeOffset.UtcNow)
            };

            RgbLightingService.SaveProfiles(profiles, path);
            var loaded = RgbLightingService.LoadProfiles(path);

            Assert.Equal(3, loaded.Count);
            Assert.Equal("Cyberpunk Cyan", loaded[0].Name);
            Assert.Equal("#00F0FF", loaded[0].ColorHex);
            Assert.Equal(RgbEffectKind.LightsOut, loaded[1].Effect);
            Assert.Equal(RgbEffectKind.RainbowWave, loaded[2].Effect);
            Assert.Equal(75, loaded[2].EffectSpeedPercent);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AioLcdService_BuildsValidChiZhuHandshakeAndJpegHeaders()
    {
        var handshake = AioLcdService.BuildHandshakePacket();
        Assert.Equal(64, handshake.Length);
        Assert.Equal(0x12, handshake[0]);
        Assert.Equal(0x34, handshake[1]);
        Assert.Equal(0x56, handshake[2]);
        Assert.Equal(0x78, handshake[3]);
        Assert.Equal(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(handshake.AsSpan(56, 4)));

        var header = AioLcdService.BuildJpegFrameHeader(480, 480, 12345);
        Assert.Equal(64, header.Length);
        Assert.Equal(2u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)));
        Assert.Equal(480u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4)));
        Assert.Equal(480u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4)));
        Assert.Equal(2u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56, 4)));
        Assert.Equal(12345u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(60, 4)));
    }

    [Theory]
    [InlineData(32, 320, 320)]
    [InlineData(64, 480, 480)]
    [InlineData(2, 240, 240)]
    [InlineData(6, 320, 240)]
    public void AioLcdService_MapsPanelModeBytesToResolution(byte pm, int expectedW, int expectedH)
    {
        var resp = new byte[64];
        resp[24] = pm;
        var (parsedPm, w, h) = AioLcdService.ParseHandshakeResponse(resp);

        Assert.Equal(pm, parsedPm);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }
}
