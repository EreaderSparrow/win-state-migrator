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

    [Theory]
    [InlineData(200, 100, 50, 0, 0, 0, 0)]
    [InlineData(200, 100, 50, 50, 100, 50, 25)]
    [InlineData(37, 99, 235, 100, 37, 99, 235)]
    [InlineData(255, 128, 64, -10, 0, 0, 0)]
    [InlineData(255, 128, 64, 150, 255, 128, 64)]
    public void ScaleRgbByBrightness_ScalesAccuratelyAndClampsPercent(
        byte r,
        byte g,
        byte b,
        int brightnessPercent,
        byte expectedR,
        byte expectedG,
        byte expectedB)
    {
        var (sr, sg, sb) = RgbLightingService.ScaleRgbByBrightness(r, g, b, brightnessPercent);

        Assert.Equal(expectedR, sr);
        Assert.Equal(expectedG, sg);
        Assert.Equal(expectedB, sb);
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
                new("p1", "Cyberpunk Cyan", RgbEffectKind.Static, 0, 240, 255, 50, DateTimeOffset.UtcNow, BrightnessPercent: 65),
                new("p2", "Night Stealth", RgbEffectKind.LightsOut, 0, 0, 0, 20, DateTimeOffset.UtcNow, BrightnessPercent: 0),
                new("p3", "Rainbow Flow", RgbEffectKind.RainbowWave, 255, 0, 128, 75, DateTimeOffset.UtcNow)
            };

            RgbLightingService.SaveProfiles(profiles, path);
            var loaded = RgbLightingService.LoadProfiles(path);

            Assert.Equal(3, loaded.Count);
            Assert.Equal("Cyberpunk Cyan", loaded[0].Name);
            Assert.Equal("#00F0FF", loaded[0].ColorHex);
            Assert.Equal(65, loaded[0].BrightnessPercent);
            Assert.Equal(RgbEffectKind.LightsOut, loaded[1].Effect);
            Assert.Equal(0, loaded[1].BrightnessPercent);
            Assert.Equal(RgbEffectKind.RainbowWave, loaded[2].Effect);
            Assert.Equal(75, loaded[2].EffectSpeedPercent);
            Assert.Equal(100, loaded[2].BrightnessPercent);

            // Legacy JSON without brightnessPercent must default seamlessly to 100
            const string legacyJson = """
            [
              {
                "id": "legacy1",
                "name": "Legacy Blue",
                "effect": "Static",
                "red": 37,
                "green": 99,
                "blue": 235,
                "effectSpeedPercent": 50,
                "savedUtc": "2026-01-01T00:00:00Z"
              }
            ]
            """;
            File.WriteAllText(path, legacyJson);
            var legacyLoaded = RgbLightingService.LoadProfiles(path);
            var legacyProfile = Assert.Single(legacyLoaded);
            Assert.Equal("Legacy Blue", legacyProfile.Name);
            Assert.Equal(100, legacyProfile.BrightnessPercent);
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
        var payload = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var contiguous = AioLcdService.BuildContiguousFrame(payload, 480, 480, cmd: 2u);
        Assert.Equal(68, contiguous.Length);
        Assert.Equal(0xFF, contiguous[64]);
        Assert.Equal(0xD9, contiguous[67]);
    }

    [Theory]
    [InlineData(32, 0, 320, 320, true, true)]
    [InlineData(50, 0, 320, 240, true, true)]
    [InlineData(64, 0, 1600, 720, false, false)]
    [InlineData(9, 0, 854, 480, false, false)]
    [InlineData(5, 0, 320, 240, false, false)]
    [InlineData(2, 0, 480, 480, false, false)]
    public void AioLcdService_MapsUsblcdNewProfileAccurately(byte pm, byte sub, int expectedW, int expectedH, bool expectedRgb565, bool expectedBigEndian)
    {
        var resp = new byte[64];
        resp[24] = pm;
        resp[36] = sub;
        var (parsedPm, parsedSub, w, h, use565, be565, _) = AioLcdService.ParseHandshakeProfile(resp);

        Assert.Equal(pm, parsedPm);
        Assert.Equal(sub, parsedSub);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
        Assert.Equal(expectedRgb565, use565);
        Assert.Equal(expectedBigEndian, be565);
    }

    // ─── OpenRGB Zone, Hardware Config & Mode Selection ──────────────────────

    [Fact]
    public void BuildStableDeviceKey_PrioritizesSerialThenLocationThenVendorAndName()
    {
        var withSerial = RgbLightingService.BuildStableDeviceKey(
            "  Gigabyte  ",
            "B650   AORUS ELITE AX",
            "SN-98765",
            "PCI-00:01");
        Assert.Equal("gigabyte|b650 aorus elite ax|sn-98765", withSerial);

        var withLocationFallback = RgbLightingService.BuildStableDeviceKey(
            "Gigabyte",
            "B650 AORUS ELITE AX",
            serial: "   ",
            location: "HID: \\\\?\\usb#vid_048d");
        Assert.Equal("gigabyte|b650 aorus elite ax|hid: \\\\?\\usb#vid_048d", withLocationFallback);

        var withVendorNameFallback = RgbLightingService.BuildStableDeviceKey(
            vendor: null,
            name: "Nitro+ RX 7900 XTX",
            serial: null,
            location: null);
        Assert.Equal("generic|nitro+ rx 7900 xtx", withVendorNameFallback);
    }

    [Theory]
    [InlineData(-10, 0, 1024, 0)]
    [InlineData(24, 0, 120, 24)]
    [InlineData(5000, 0, 2000, 1024)]
    [InlineData(24, 113, 113, 113)]
    [InlineData(500, 113, 113, 113)]
    public void ClampZoneLedCount_EnforcesBoundsAndFixedZones(int requested, int min, int max, int expected)
    {
        Assert.Equal(expected, RgbLightingService.ClampZoneLedCount(requested, min, max));
    }

    [Fact]
    public void HardwareConfig_SaveLoadAndUpsertDeviceZoneConfig_PreservesSiblingZones()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinStateMigrator_HwCfgTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "rgb_config.json");

        try
        {
            var stableKey = RgbLightingService.BuildStableDeviceKey("Gigabyte", "B650 AORUS", location: "I2C-0");
            var liveZones = new List<RgbZoneInfo>
            {
                new(0, 0, "D_LED1", "Linear", 0, 0, 1024),
                new(1, 0, "D_LED2", "Linear", 36, 0, 1024),
                new(2, 0, "Motherboard", "Matrix", 8, 8, 8)
            };

            // Upsert D_LED1 = 24; D_LED2 (36) from live resizable sibling zones should also be preserved
            var cfg = new RgbHardwareConfig([]);
            cfg = RgbLightingService.UpsertDeviceZoneConfig(
                cfg,
                stableKey,
                "B650 AORUS",
                "Gigabyte",
                new RgbZoneSizeSetting(0, "D_LED1", 24),
                liveZones);

            // Explicit upsert for D_LED2 = 36 then update D_LED1 = 48 without clobbering D_LED2
            cfg = RgbLightingService.UpsertDeviceZoneConfig(
                cfg,
                stableKey,
                "B650 AORUS",
                "Gigabyte",
                new RgbZoneSizeSetting(1, "D_LED2", 36));

            cfg = RgbLightingService.UpsertDeviceZoneConfig(
                cfg,
                stableKey,
                "B650 AORUS",
                "Gigabyte",
                new RgbZoneSizeSetting(0, "D_LED1", 48));

            RgbLightingService.SaveHardwareConfig(cfg, path);
            var reloaded = RgbLightingService.LoadHardwareConfig(path);

            Assert.True(reloaded.AutoApplyZoneSizesOnConnect);
            var devCfg = Assert.Single(reloaded.DeviceConfigs);
            Assert.Equal(stableKey, devCfg.StableKey);
            Assert.Equal(2, devCfg.Zones.Count);
            Assert.Equal(48, Assert.Single(devCfg.Zones, z => z.ZoneName == "D_LED1").LedCount);
            Assert.Equal(36, Assert.Single(devCfg.Zones, z => z.ZoneName == "D_LED2").LedCount);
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
    public void SelectBestSoftwareModeIndex_PrefersPerLedDirectAndFallsBackToModeSpecificStatic()
    {
        var modesWithDirect = new List<RgbModeInfo>
        {
            new(0, "Off", "None"),
            new(1, "Static", "ModeSpecific"),
            new(2, "Breathing", "PerLed"),
            new(3, "Direct", "PerLed")
        };
        Assert.Equal(3, RgbLightingService.SelectBestSoftwareModeIndex(modesWithDirect));

        var modesWithoutPerLed = new List<RgbModeInfo>
        {
            new(0, "Off", "None"),
            new(1, "Rainbow", "ModeSpecific"),
            new(2, "Static", "ModeSpecific")
        };
        Assert.Equal(2, RgbLightingService.SelectBestSoftwareModeIndex(modesWithoutPerLed));

        Assert.Equal(-1, RgbLightingService.SelectBestSoftwareModeIndex([]));
    }

    // ─── AioLcdPixelPipeline: Exact Byte-Level RGB565/BGR565 & Round-Trip ───

    [Theory]
    [InlineData(255, 0, 0, AioLcdWirePixelFormat.Rgb565BigEndian, 0xF8, 0x00)]
    [InlineData(255, 0, 0, AioLcdWirePixelFormat.Rgb565LittleEndian, 0x00, 0xF8)]
    [InlineData(255, 0, 0, AioLcdWirePixelFormat.Bgr565BigEndian, 0x00, 0x1F)]
    [InlineData(255, 0, 0, AioLcdWirePixelFormat.Bgr565LittleEndian, 0x1F, 0x00)]
    [InlineData(0, 255, 0, AioLcdWirePixelFormat.Rgb565BigEndian, 0x07, 0xE0)]
    [InlineData(0, 255, 0, AioLcdWirePixelFormat.Rgb565LittleEndian, 0xE0, 0x07)]
    [InlineData(0, 255, 0, AioLcdWirePixelFormat.Bgr565BigEndian, 0x07, 0xE0)]
    [InlineData(0, 255, 0, AioLcdWirePixelFormat.Bgr565LittleEndian, 0xE0, 0x07)]
    [InlineData(0, 0, 255, AioLcdWirePixelFormat.Rgb565BigEndian, 0x00, 0x1F)]
    [InlineData(0, 0, 255, AioLcdWirePixelFormat.Rgb565LittleEndian, 0x1F, 0x00)]
    [InlineData(0, 0, 255, AioLcdWirePixelFormat.Bgr565BigEndian, 0xF8, 0x00)]
    [InlineData(0, 0, 255, AioLcdWirePixelFormat.Bgr565LittleEndian, 0x00, 0xF8)]
    public void EncodeAndDecodeRgb565_ProducesExactWireBytesAndRoundTrips(
        byte r,
        byte g,
        byte b,
        AioLcdWirePixelFormat format,
        byte expectedByte0,
        byte expectedByte1)
    {
        // BGRA pixel layout: [B, G, R, A]
        var srcBgra = new byte[] { b, g, r, 255 };

        var encoded = AioLcdPixelPipeline.EncodeRgb565(srcBgra, 1, 1, format, AioLcdDitherMode.None);
        Assert.Equal(2, encoded.Length);
        Assert.Equal(expectedByte0, encoded[0]);
        Assert.Equal(expectedByte1, encoded[1]);

        var decoded = AioLcdPixelPipeline.DecodeRgb565ToBgra(encoded, 1, 1, format);
        Assert.Equal(4, decoded.Length);
        Assert.Equal(b, decoded[0]);
        Assert.Equal(g, decoded[1]);
        Assert.Equal(r, decoded[2]);
        Assert.Equal(255, decoded[3]);
    }

    [Fact]
    public void ResolveEffectiveWireFormat_HonorsBigEndianFlagAndExplicitOverride()
    {
        Assert.Equal(
            AioLcdWirePixelFormat.Rgb565BigEndian,
            AioLcdPixelPipeline.ResolveEffectiveWireFormat(bigEndianRgb565: true, AioLcdWirePixelFormat.Auto));
        Assert.Equal(
            AioLcdWirePixelFormat.Rgb565LittleEndian,
            AioLcdPixelPipeline.ResolveEffectiveWireFormat(bigEndianRgb565: false, AioLcdWirePixelFormat.Auto));
        Assert.Equal(
            AioLcdWirePixelFormat.Bgr565LittleEndian,
            AioLcdPixelPipeline.ResolveEffectiveWireFormat(bigEndianRgb565: true, AioLcdWirePixelFormat.Bgr565LittleEndian));
    }

    // ─── AioLcdPixelPipeline: GIF89a Full-Canvas Disposal Compositor ─────────

    [Fact]
    public void CompositeGifFrames_MaintainsFullCanvasAndHonorsDisposalMethods()
    {
        const int W = 64;
        const int H = 64;
        // Background: solid blue (A=255, R=10, G=40, B=200 -> 0xFF0A28C8)
        const uint bgPacked = 0xFF0A28C8;

        var frame0Pixels = MakeSolidBgra(W, H, b: 200, g: 40, r: 10, a: 255);
        var redSubRect = MakeSolidBgra(16, 16, b: 0, g: 0, r: 255, a: 255);
        var greenSubRect = MakeSolidBgra(16, 16, b: 0, g: 255, r: 0, a: 255);
        var transparentProbe = MakeSolidBgra(4, 4, b: 0, g: 0, r: 0, a: 0);

        var rawFrames = new List<GifRawFrameInput>
        {
            new(frame0Pixels, W, H, Left: 0, Top: 0, DelayMs: 0, DisposalMethod: 1),
            new(redSubRect, 16, 16, Left: 20, Top: 20, DelayMs: 40, DisposalMethod: 1),
            new(greenSubRect, 16, 16, Left: 20, Top: 20, DelayMs: 40, DisposalMethod: 2),
            new(transparentProbe, 4, 4, Left: 0, Top: 0, DelayMs: 50, DisposalMethod: 1)
        };

        var composited = AioLcdPixelPipeline.CompositeGifFrames(W, H, rawFrames, bgPacked);

        Assert.Equal(4, composited.Count);
        foreach (var frame in composited)
        {
            Assert.Equal(W, frame.Width);
            Assert.Equal(H, frame.Height);
            Assert.Equal(W * H * 4, frame.BgraPixels.Length);
        }

        // GIF delay <= 10 ms normalizes to 100 ms
        Assert.Equal(100, composited[0].DelayMs);
        Assert.Equal(40, composited[1].DelayMs);

        // Frame 1: (20,20)..(35,35) is Red, outside (19,19) and (36,36) remains Blue
        AssertPixelBgra(composited[1].BgraPixels, W, 20, 20, 0, 0, 255, 255);
        AssertPixelBgra(composited[1].BgraPixels, W, 35, 35, 0, 0, 255, 255);
        AssertPixelBgra(composited[1].BgraPixels, W, 19, 19, 200, 40, 10, 255);
        AssertPixelBgra(composited[1].BgraPixels, W, 36, 36, 200, 40, 10, 255);

        // Frame 2: displays Green inside (20,20), then DisposalMethod=2 clears (20..36, 20..36) to background
        AssertPixelBgra(composited[2].BgraPixels, W, 20, 20, 0, 255, 0, 255);

        // Frame 3 (transparent probe): observes the cleared background inside (20,20)
        AssertPixelBgra(composited[3].BgraPixels, W, 20, 20, 200, 40, 10, 255);
        AssertPixelBgra(composited[3].BgraPixels, W, 35, 35, 200, 40, 10, 255);
        AssertPixelBgra(composited[3].BgraPixels, W, 0, 0, 200, 40, 10, 255);
    }

    // ─── AioLcdPixelPipeline: Lanczos-3 Resampler & Calibration ──────────────

    [Fact]
    public void ResampleLanczos3_DownscalesAndRespectsCoverVsContainLetterboxing()
    {
        // 1. 640x640 -> 320x320 solid color fidelity
        var solid640 = MakeSolidBgra(640, 640, b: 180, g: 120, r: 60, a: 255);
        var downSolid = AioLcdPixelPipeline.ResampleLanczos3(solid640, 640, 640, 320, 320);
        Assert.Equal(320 * 320 * 4, downSolid.Length);
        AssertPixelBgra(downSolid, 320, 0, 0, 180, 120, 60, 255);
        AssertPixelBgra(downSolid, 320, 160, 160, 180, 120, 60, 255);
        AssertPixelBgra(downSolid, 320, 319, 319, 180, 120, 60, 255);

        // 2. 640x640 smooth horizontal gradient -> 320x320 preserves monotonic gradient without NaN/zero/overflow
        var grad640 = new byte[640 * 640 * 4];
        for (int y = 0; y < 640; y++)
        {
            for (int x = 0; x < 640; x++)
            {
                int idx = (y * 640 + x) * 4;
                byte val = (byte)((x * 255) / 639);
                grad640[idx] = val;
                grad640[idx + 1] = val;
                grad640[idx + 2] = 200;
                grad640[idx + 3] = 255;
            }
        }

        var downGrad = AioLcdPixelPipeline.ResampleLanczos3(grad640, 640, 640, 320, 320);
        Assert.Equal(320 * 320 * 4, downGrad.Length);
        byte prevB = 0;
        for (int x = 10; x < 310; x += 10)
        {
            int idx = (160 * 320 + x) * 4;
            Assert.True(downGrad[idx] >= prevB);
            Assert.InRange(downGrad[idx + 2], 198, 202);
            Assert.Equal(255, downGrad[idx + 3]);
            prevB = downGrad[idx];
        }

        // 3. Cover vs Contain letterboxing on wide 400x200 image -> 320x320 canvas
        var wide = MakeSolidBgra(400, 200, b: 250, g: 240, r: 230, a: 255);
        var contain = AioLcdPixelPipeline.ResampleLanczos3(
            wide, 400, 200, 320, 320,
            new AioLcdMediaTransform { FitMode = AioLcdImageFitMode.Contain, BackgroundFillHex = "#112233" });

        // Top/bottom letterbox bars use #112233 (R=0x11, G=0x22, B=0x33)
        AssertPixelBgra(contain, 320, 160, 0, 0x33, 0x22, 0x11, 255);
        AssertPixelBgra(contain, 320, 160, 319, 0x33, 0x22, 0x11, 255);
        AssertPixelBgra(contain, 320, 160, 160, 250, 240, 230, 255);

        var cover = AioLcdPixelPipeline.ResampleLanczos3(
            wide, 400, 200, 320, 320,
            new AioLcdMediaTransform { FitMode = AioLcdImageFitMode.Cover, BackgroundFillHex = "#112233" });

        AssertPixelBgra(cover, 320, 160, 0, 250, 240, 230, 255);
        AssertPixelBgra(cover, 320, 160, 319, 250, 240, 230, 255);
    }

    [Fact]
    public void ApplyCalibrationInPlace_AppliesBrightnessContrastGammaAndSaturation()
    {
        // Identity calibration does not mutate pixels
        var identityBuf = new byte[] { 100, 150, 200, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(identityBuf, new AioLcdCalibrationSettings());
        Assert.Equal(new byte[] { 100, 150, 200, 255 }, identityBuf);

        // Positive brightness increases mid-gray; negative decreases
        var brightBuf = new byte[] { 128, 128, 128, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(brightBuf, new AioLcdCalibrationSettings { Brightness = 25 });
        Assert.True(brightBuf[0] > 128 && brightBuf[1] > 128 && brightBuf[2] > 128);

        var darkBuf = new byte[] { 128, 128, 128, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(darkBuf, new AioLcdCalibrationSettings { Brightness = -25 });
        Assert.True(darkBuf[0] < 128 && darkBuf[1] < 128 && darkBuf[2] < 128);

        // Contrast expands separation around midpoint 128
        var contrastBuf = new byte[] { 64, 192, 128, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(contrastBuf, new AioLcdCalibrationSettings { Contrast = 50 });
        Assert.True(contrastBuf[0] < 64);
        Assert.True(contrastBuf[1] > 192);

        // Gamma > 1.0 lifts midtones (invGamma < 1.0); Gamma < 1.0 darkens midtones
        var gammaUp = new byte[] { 128, 128, 128, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(gammaUp, new AioLcdCalibrationSettings { Gamma = 2.0 });
        Assert.True(gammaUp[0] > 128);

        var gammaDown = new byte[] { 128, 128, 128, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(gammaDown, new AioLcdCalibrationSettings { Gamma = 0.5 });
        Assert.True(gammaDown[0] < 128);

        // Saturation = 0.0 yields Rec.709 grayscale (B == G == R)
        var grayBuf = new byte[] { 30, 150, 220, 255 };
        AioLcdPixelPipeline.ApplyCalibrationInPlace(grayBuf, new AioLcdCalibrationSettings { Saturation = 0.0 });
        Assert.Equal(grayBuf[0], grayBuf[1]);
        Assert.Equal(grayBuf[1], grayBuf[2]);
        Assert.Equal(255, grayBuf[3]);
    }

    // ─── AioLcdPresetStore & AioLcdLayoutPreset ──────────────────────────────

    [Fact]
    public void AioLcdLayoutPreset_BuiltInPresetsAndTelemetryFormattingAreAccurate()
    {
        var presets = AioLcdLayoutPreset.CreateBuiltInPresets();
        Assert.Equal(4, presets.Count);
        Assert.All(presets, p =>
        {
            Assert.False(string.IsNullOrWhiteSpace(p.Id));
            Assert.False(string.IsNullOrWhiteSpace(p.Name));
            Assert.InRange(p.CanvasWidth, 128, 3840);
            Assert.InRange(p.CanvasHeight, 128, 3840);
            Assert.NotEmpty(p.Widgets);
        });

        var telemetry = new HardwareTelemetrySnapshot(
            CpuName: "Ryzen 7 9800X3D",
            CpuTempC: 65f,
            CpuLoadPercent: 42f,
            GpuName: "RX 7900 XTX",
            GpuTempC: 58f,
            GpuLoadPercent: 85f,
            RamUsedPercent: 51f,
            CapturedUtc: DateTimeOffset.UtcNow,
            CpuPowerWatts: 125.4,
            CpuClockGhz: 5.25,
            GpuPowerWatts: 310.0,
            RamUsedGb: 16.5,
            PumpRpm: 2450,
            FanRpm: 1180);

        var now = new DateTime(2026, 12, 13, 14, 5, 9);

        var cpuTempC = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.CpuTemp, LabelPrefix = "CPU " },
            telemetry, useFahrenheit: false, now);
        Assert.Equal(("CPU", "65°C", "CPU 65°C"), cpuTempC);

        var cpuTempF = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.CpuTemp, LabelPrefix = "CPU " },
            telemetry, useFahrenheit: true, now);
        Assert.Equal(("CPU", "149°F", "CPU 149°F"), cpuTempF);

        var watts = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.CpuPowerWatts, LabelPrefix = "PKG " },
            telemetry, useFahrenheit: false, now);
        Assert.Equal(("PKG", "125W", "PKG 125W"), watts);

        var pump = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.PumpRpm, LabelPrefix = "PUMP " },
            telemetry, useFahrenheit: false, now);
        Assert.Equal(("PUMP", "2450 RPM", "PUMP 2450 RPM"), pump);

        var cpuLoad = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.CpuLoad, ShowLabel = false },
            telemetry, useFahrenheit: false, now);
        Assert.Equal((string.Empty, "42%", "42%"), cpuLoad);

        var ramGb = AioLcdLayoutPreset.FormatWidgetTelemetry(
            new AioLcdWidgetConfig { SensorKind = AioLcdSensorKind.RamUsedGb, LabelPrefix = "RAM " },
            telemetry, useFahrenheit: false, now);
        Assert.Equal(("RAM", "16.5 GB", "RAM 16.5 GB"), ramGb);
    }

    [Fact]
    public void AioLcdPresetStore_SaveLoadExportImport_RoundTripsWidgetsOutlineShadowAndBoxedCards()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinStateMigrator_LcdPresetTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var storePath = Path.Combine(tempDir, "aio_lcd_presets.json");
        var exportPath = Path.Combine(tempDir, "custom_export.json");

        try
        {
            var customPreset = new AioLcdLayoutPreset
            {
                Id = "custom-test-layout",
                Name = "Custom Precision HUD",
                CanvasWidth = 320,
                CanvasHeight = 320,
                RotationDegrees = 90,
                UseFahrenheit = true,
                MediaTransform = new AioLcdMediaTransform
                {
                    FitMode = AioLcdImageFitMode.Contain,
                    Zoom = 1.25,
                    PanX = -0.15,
                    PanY = 0.2,
                    BackgroundFillHex = "#101827"
                },
                Calibration = new AioLcdCalibrationSettings
                {
                    Brightness = 12,
                    Contrast = 8,
                    Gamma = 1.15,
                    Saturation = 1.1,
                    BackgroundDimOpacity = 0.2,
                    DitherMode = AioLcdDitherMode.FloydSteinberg,
                    WireFormatOverride = AioLcdWirePixelFormat.Rgb565BigEndian
                },
                Widgets =
                [
                    new AioLcdWidgetConfig
                    {
                        Id = "w-bare",
                        Title = "Bare CPU",
                        SensorKind = AioLcdSensorKind.CpuTemp,
                        X = 18.5,
                        Y = 212.25,
                        Width = 132,
                        Height = 64,
                        DisplayMode = AioLcdWidgetDisplayMode.TextOnly,
                        EnableTextOutline = true,
                        OutlineColorHex = "#111111",
                        OutlineThickness = 2.5,
                        EnableTextShadow = true,
                        ShadowColorHex = "#AA000000",
                        ShadowBlur = 6.0
                    },
                    new AioLcdWidgetConfig
                    {
                        Id = "w-card",
                        Title = "Boxed GPU",
                        SensorKind = AioLcdSensorKind.GpuTemp,
                        X = 168.0,
                        Y = 204.5,
                        Width = 138,
                        Height = 72,
                        DisplayMode = AioLcdWidgetDisplayMode.BoxedCard,
                        BackgroundColorHex = "#0B1120",
                        BackgroundOpacity = 0.78,
                        BorderWidth = 2.0,
                        BorderColorHex = "#34D399",
                        CornerRadius = 14.0,
                        Padding = 8.0,
                        EnableTextOutline = false,
                        EnableTextShadow = false
                    }
                ]
            };

            AioLcdPresetStore.SavePresets([customPreset], customPreset.Id, storePath);
            var (loadedPresets, activeId) = AioLcdPresetStore.LoadPresets(storePath);

            Assert.Equal("custom-test-layout", activeId);
            var reloaded = Assert.Single(loadedPresets);
            Assert.Equal(90, reloaded.RotationDegrees);
            Assert.True(reloaded.UseFahrenheit);
            Assert.Equal(AioLcdImageFitMode.Contain, reloaded.MediaTransform.FitMode);
            Assert.Equal(AioLcdDitherMode.FloydSteinberg, reloaded.Calibration.DitherMode);
            Assert.Equal(AioLcdWirePixelFormat.Rgb565BigEndian, reloaded.Calibration.WireFormatOverride);

            AioLcdPresetStore.ExportPresetToFile(reloaded, exportPath);
            var imported = AioLcdPresetStore.ImportPresetFromFile(exportPath);
            Assert.NotNull(imported);
            Assert.Equal(2, imported!.Widgets.Count);

            var bare = imported.Widgets[0];
            Assert.Equal(AioLcdWidgetDisplayMode.TextOnly, bare.DisplayMode);
            Assert.Equal(18.5, bare.X);
            Assert.Equal(212.25, bare.Y);
            Assert.True(bare.EnableTextOutline);
            Assert.Equal("#111111", bare.OutlineColorHex);
            Assert.Equal(2.5, bare.OutlineThickness);
            Assert.True(bare.EnableTextShadow);
            Assert.Equal("#AA000000", bare.ShadowColorHex);
            Assert.Equal(6.0, bare.ShadowBlur);

            var card = imported.Widgets[1];
            Assert.Equal(AioLcdWidgetDisplayMode.BoxedCard, card.DisplayMode);
            Assert.Equal(168.0, card.X);
            Assert.Equal(204.5, card.Y);
            Assert.Equal("#0B1120", card.BackgroundColorHex);
            Assert.Equal(0.78, card.BackgroundOpacity);
            Assert.Equal(2.0, card.BorderWidth);
            Assert.Equal("#34D399", card.BorderColorHex);
            Assert.Equal(14.0, card.CornerRadius);
            Assert.Equal(8.0, card.Padding);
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
    public void HardwareConfig_SaveAndLoadDisabledDeviceKeys_RoundTripsAndDefaultsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinStateMigrator_DisabledKeysTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "rgb_config.json");

        try
        {
            var cfg = new RgbHardwareConfig(
                DeviceConfigs: [],
                AutoApplyZoneSizesOnConnect: true,
                DisabledDeviceKeys: ["razer|huntsman v3|usb-1", "gigabyte|b650 aorus|i2c-0"]);

            RgbLightingService.SaveHardwareConfig(cfg, path);
            var loaded = RgbLightingService.LoadHardwareConfig(path);

            Assert.Equal(2, loaded.DisabledDeviceKeys.Count);
            Assert.Contains("razer|huntsman v3|usb-1", loaded.DisabledDeviceKeys);
            Assert.Contains("gigabyte|b650 aorus|i2c-0", loaded.DisabledDeviceKeys);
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
    public void ResampleBatchLanczos3_ResamplesMultiFrameBatchConsistentlyAndMatchesSingleFrame()
    {
        var frame0 = new CompositedBgraFrame(MakeSolidBgra(200, 100, b: 220, g: 120, r: 40, a: 255), 200, 100, 40);
        var frame1 = new CompositedBgraFrame(MakeSolidBgra(200, 100, b: 30, g: 210, r: 190, a: 255), 200, 100, 60);

        // Gradient frame to verify multi-tap Lanczos fidelity matches single-frame ResampleLanczos3 byte-for-byte
        var gradPixels = new byte[200 * 100 * 4];
        for (int y = 0; y < 100; y++)
        {
            for (int x = 0; x < 200; x++)
            {
                int idx = (y * 200 + x) * 4;
                gradPixels[idx] = (byte)((x * 255) / 199);
                gradPixels[idx + 1] = (byte)((y * 255) / 99);
                gradPixels[idx + 2] = 180;
                gradPixels[idx + 3] = 255;
            }
        }
        var frame2 = new CompositedBgraFrame(gradPixels, 200, 100, 80);

        var transform = new AioLcdMediaTransform
        {
            FitMode = AioLcdImageFitMode.Contain,
            BackgroundFillHex = "#102030"
        };

        var batch = AioLcdPixelPipeline.ResampleBatchLanczos3([frame0, frame1, frame2], 120, 120, transform);

        Assert.Equal(3, batch.Count);
        Assert.Equal(40, batch[0].DelayMs);
        Assert.Equal(60, batch[1].DelayMs);
        Assert.Equal(80, batch[2].DelayMs);

        Assert.All(batch, f =>
        {
            Assert.Equal(120, f.Width);
            Assert.Equal(120, f.Height);
            Assert.Equal(120 * 120 * 4, f.BgraPixels.Length);
        });

        // Verify Contain letterbox bars use #102030 (R=0x10, G=0x20, B=0x30) and interior matches frame color
        AssertPixelBgra(batch[0].BgraPixels, 120, 60, 0, 0x30, 0x20, 0x10, 255);
        AssertPixelBgra(batch[0].BgraPixels, 120, 60, 60, 220, 120, 40, 255);
        AssertPixelBgra(batch[1].BgraPixels, 120, 60, 60, 30, 210, 190, 255);

        // Exact byte-for-byte parity with ResampleLanczos3
        var expectedGrad = AioLcdPixelPipeline.ResampleLanczos3(gradPixels, 200, 100, 120, 120, transform);
        Assert.Equal(expectedGrad, batch[2].BgraPixels);
    }

    [Fact]
    public void ResolveStartupProfile_FallsBackToPrimarySavedProfileWhenStartupNameIsBlank()
    {
        var profiles = new List<RgbLightingProfile>
        {
            new("p1", "Cyber Blue Setup 20% brightness", RgbEffectKind.Static, 6, 182, 212, 50, DateTimeOffset.UtcNow, 20),
            new("p2", "Sunset Amber", RgbEffectKind.Breathing, 249, 115, 22, 65, DateTimeOffset.UtcNow, 80)
        };

        // Case 1: StartupRgbProfileName is blank ("") while ApplyStartupRgbProfile is true -> resolves profiles[0]
        var blankNameSettings = new AppSettings { ApplyStartupRgbProfile = true, StartupRgbProfileName = "" };
        var fallbackResolved = RgbLightingService.ResolveStartupProfile(blankNameSettings, profiles, persistResolvedFallbackToSettings: false);
        Assert.NotNull(fallbackResolved);
        Assert.Equal("Cyber Blue Setup 20% brightness", fallbackResolved!.Name);

        // Case 2: Explicit StartupRgbProfileName matches "Sunset Amber"
        var explicitSettings = new AppSettings { ApplyStartupRgbProfile = true, StartupRgbProfileName = "Sunset Amber" };
        var explicitResolved = RgbLightingService.ResolveStartupProfile(explicitSettings, profiles, persistResolvedFallbackToSettings: false);
        Assert.NotNull(explicitResolved);
        Assert.Equal("Sunset Amber", explicitResolved!.Name);

        // Case 3: ApplyStartupRgbProfile is false -> returns null
        var disabledSettings = new AppSettings { ApplyStartupRgbProfile = false, StartupRgbProfileName = "Sunset Amber" };
        Assert.Null(RgbLightingService.ResolveStartupProfile(disabledSettings, profiles, persistResolvedFallbackToSettings: false));
    }

    private static byte[] MakeSolidBgra(int width, int height, byte b, byte g, byte r, byte a)
    {
        var buf = new byte[width * height * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = a;
        }
        return buf;
    }

    private static void AssertPixelBgra(byte[] bgra, int width, int x, int y, byte expectedB, byte expectedG, byte expectedR, byte expectedA)
    {
        int idx = (y * width + x) * 4;
        Assert.Equal(expectedB, bgra[idx]);
        Assert.Equal(expectedG, bgra[idx + 1]);
        Assert.Equal(expectedR, bgra[idx + 2]);
        Assert.Equal(expectedA, bgra[idx + 3]);
    }
}
