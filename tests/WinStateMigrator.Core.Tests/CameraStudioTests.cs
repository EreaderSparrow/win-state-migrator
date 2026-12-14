using System.Buffers.Binary;
using System.Text;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class CameraStudioTests
{
    private static CameraDeviceInfo CreateMockAnkerC200() => new(
        DeviceId: "ANKER_291A_3369_SN_ACNV9P1E36601147",
        FriendlyName: "Anker PowerConf C200",
        DirectShowDevicePath: @"\\?\usb#vid_291a&pid_3369&mi_00#7&229c5767&0&0000#{65e8773d-8f56-11d0-a3b9-00a0c9223196}\global",
        MediaFoundationSymbolicLink: @"\\?\usb#vid_291a&pid_3369&mi_00#7&229c5767&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\global",
        UsbVid: "291A",
        UsbPid: "3369",
        SerialNumber: "ACNV9P1E36601147",
        FirmwareVersion: "7.5",
        IsAnkerWebcam: true,
        AnkerProductCode: "A3369 (PowerConf C200 2K)",
        IsVirtualCamera: false);

    [Fact]
    public void CameraIspPipeline_AppliesColorGradingCircleMaskPrivacyCensorSplitAndDigitalZoomCleanly()
    {
        const int w = 64;
        const int h = 64;
        byte[] src = new byte[w * h * 4];
        byte[] dst = new byte[w * h * 4];

        // Fill synthetic frame with distinct non-gray BGR values (B=60, G=120, R=200, A=255)
        // and place a bright white marker block in the exact center (28..35, 28..35) for digital zoom testing.
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                bool centerMarker = x >= 28 && x < 36 && y >= 28 && y < 36;
                src[idx + 0] = centerMarker ? (byte)250 : (byte)60;
                src[idx + 1] = centerMarker ? (byte)250 : (byte)120;
                src[idx + 2] = centerMarker ? (byte)250 : (byte)200;
                src[idx + 3] = 255;
            }
        }

        var pipeline = new CameraIspPipeline();

        // 1. Identity bypass copies exact pixels untouched
        pipeline.ProcessFrameBgra32(src, dst, w, h, CameraIspSettings.Default);
        Assert.Equal(src, dst);

        // 2. Moody Noir Mono produces grayscale pixels (B == G == R)
        var noirSettings = CameraIspSettings.Default with
        {
            ColorLook = CameraColorLookPreset.MoodyNoirMono,
            VignetteStrength = 0
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, noirSettings);
        int sampleOffset = ((16 * w) + 16) * 4;
        Assert.Equal(dst[sampleOffset + 0], dst[sampleOffset + 1]);
        Assert.Equal(dst[sampleOffset + 1], dst[sampleOffset + 2]);
        Assert.Equal(255, dst[sampleOffset + 3]);

        // 3. Circle Facecam with Transparent Cutout zeroes Alpha at outer corners while keeping center opaque
        var circleCutout = CameraIspSettings.Default with
        {
            MaskShape = CameraMaskShape.CircleFacecam,
            MaskOutsideMode = CameraMaskOutsideMode.TransparentCutout,
            MaskSizePercent = 75,
            MaskFeatherPercent = 8,
            ShowMaskAccentBorder = false
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, circleCutout);
        Assert.Equal(0, dst[3]); // Top-left corner (0,0) alpha == 0
        int centerIdx = (((h / 2) * w) + (w / 2)) * 4;
        Assert.Equal(255, dst[centerIdx + 3]); // Center alpha == 255

        // 4. Rectangular Privacy Censorship Solid Blackout blacks out target zone while leaving outside untouched
        var privacySettings = CameraIspSettings.Default with
        {
            EnablePrivacyCensorZone = true,
            PrivacyZoneSolidBlackout = true,
            PrivacyZoneLeftPercent = 0,
            PrivacyZoneTopPercent = 0,
            PrivacyZoneWidthPercent = 25,
            PrivacyZoneHeightPercent = 25
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, privacySettings);
        int insideCensor = ((4 * w) + 4) * 4;
        Assert.Equal(14, dst[insideCensor + 0]);
        Assert.Equal(17, dst[insideCensor + 1]);
        Assert.Equal(24, dst[insideCensor + 2]);
        Assert.Equal(255, dst[insideCensor + 3]);

        int outsideCensor = ((48 * w) + 48) * 4;
        Assert.Equal(60, dst[outsideCensor + 0]);
        Assert.Equal(120, dst[outsideCensor + 1]);
        Assert.Equal(200, dst[outsideCensor + 2]);

        // 5. Split Before/After Compare preserves raw BGR on left half and applies grading on right half
        var splitSettings = CameraIspSettings.Default with
        {
            ColorLook = CameraColorLookPreset.MoodyNoirMono,
            SplitBeforeAfterCompare = true
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, splitSettings);
        int leftPx = ((10 * w) + 6) * 4;
        int rightPx = ((10 * w) + 54) * 4;
        Assert.Equal(60, dst[leftPx + 0]);
        Assert.Equal(200, dst[leftPx + 2]);
        Assert.Equal(dst[rightPx + 0], dst[rightPx + 2]); // Monochrome on right side

        // 6. 4.0x Digital Zoom expands the 8x8 center white marker block out toward quarter-frame coordinates
        var zoomSettings = CameraIspSettings.Default with
        {
            DigitalZoomFactor = 4.0
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, zoomSettings);
        int zoomedSample = ((20 * w) + 20) * 4; // Was outside 28..35 before zoom, now inside zoomed 8x8 center marker!
        Assert.Equal(250, dst[zoomedSample + 0]);
        Assert.Equal(250, dst[zoomedSample + 1]);
        Assert.Equal(250, dst[zoomedSample + 2]);
    }

    [Fact]
    public void AnkerCdcProtocol_BuildsExactEnterUpdate_DataChunks_AndParsesBootloaderResponses()
    {
        // 1. Verify 26-byte EnterUpdate packet (08 EE 00 00 00 07 01)
        uint fileSize = 131_072;
        uint totalFrames = 264;
        byte[] enterPkt = CameraFirmwareAndGuardianService.BuildAnkerCdcEnterUpdatePacket(fileSize, totalFrames);

        Assert.Equal(26, enterPkt.Length);
        Assert.Equal(0x08, enterPkt[0]);
        Assert.Equal(0xEE, enterPkt[1]);
        Assert.Equal(0x07, enterPkt[5]);
        Assert.Equal(0x01, enterPkt[6]);
        Assert.Equal(26, enterPkt[7]);
        Assert.Equal(498, BinaryPrimitives.ReadUInt16LittleEndian(enterPkt.AsSpan(11, 2)));
        Assert.Equal(fileSize, BinaryPrimitives.ReadUInt32LittleEndian(enterPkt.AsSpan(13, 4)));
        Assert.Equal(totalFrames, BinaryPrimitives.ReadUInt32LittleEndian(enterPkt.AsSpan(17, 4)));
        Assert.Equal(2000, BinaryPrimitives.ReadUInt16LittleEndian(enterPkt.AsSpan(23, 2)));
        Assert.Equal(CameraFirmwareAndGuardianService.ComputeSum8Checksum(enterPkt.AsSpan(0, 25)), enterPkt[25]);

        // 2. Verify 498-byte Data Chunk packet (512 wire bytes: 08 EE 00 00 00 07 03)
        byte[] slice = new byte[CameraFirmwareAndGuardianService.AnkerCdcChunkPayloadBytes];
        for (int i = 0; i < slice.Length; i++) slice[i] = (byte)(i & 0xFF);

        byte[] dataPkt = CameraFirmwareAndGuardianService.BuildAnkerCdcDataChunkPacket(42, slice);
        Assert.Equal(512, dataPkt.Length);
        Assert.Equal(0x08, dataPkt[0]);
        Assert.Equal(0xEE, dataPkt[1]);
        Assert.Equal(0x03, dataPkt[6]);
        Assert.Equal(512, BinaryPrimitives.ReadUInt16LittleEndian(dataPkt.AsSpan(7, 2)));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(dataPkt.AsSpan(9, 4)));
        Assert.Equal(slice, dataPkt.AsSpan(13, 498).ToArray());
        Assert.Equal(CameraFirmwareAndGuardianService.ComputeSum8Checksum(dataPkt.AsSpan(0, 511)), dataPkt[511]);

        // 3. Verify 09 FF 00 response parser (with leading noise bytes) for 0x00010704 Package Verify OK (payload = 0x01)
        byte[] rxFrame = new byte[11];
        rxFrame[0] = 0x09;
        rxFrame[1] = 0xFF;
        rxFrame[2] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(rxFrame.AsSpan(3, 4), 0x00010704u);
        BinaryPrimitives.WriteUInt16LittleEndian(rxFrame.AsSpan(7, 2), 11);
        rxFrame[9] = 0x01; // Verified OK
        rxFrame[10] = CameraFirmwareAndGuardianService.ComputeSum8Checksum(rxFrame.AsSpan(0, 10));

        byte[] noisyWire = [0xAA, 0x55, .. rxFrame, 0x99];
        bool parsed = CameraFirmwareAndGuardianService.TryParseAnkerCdcResponseFrame(
            noisyWire,
            out uint cmdBe,
            out byte[] body,
            out int consumed);

        Assert.True(parsed);
        Assert.Equal(0x00010704u, cmdBe);
        Assert.Single(body);
        Assert.Equal(0x01, body[0]);
        Assert.Equal(2 + rxFrame.Length, consumed);

        // Corrupt checksum must be rejected
        rxFrame[10] ^= 0xFF;
        Assert.False(CameraFirmwareAndGuardianService.TryParseAnkerCdcResponseFrame(rxFrame, out _, out _, out _));
    }

    [Fact]
    public void FirmwareForensics_AndVirtualOverrideTemplate_RoundTripAndValidateSafetyGates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WaomCamFwTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var c200 = CreateMockAnkerC200();

            // 1. Valid 64 KB firmware binary with embedded Anker C200 tag
            var validBinPath = Path.Combine(tempDir, "A3369_Custom_V7.6.bin");
            var fwBytes = new byte[65_536];
            var rng = new Random(1337);
            rng.NextBytes(fwBytes);
            var tagBytes = Encoding.ASCII.GetBytes("\0Anker PowerConf C200 A3369 FW Ver7.6\0");
            tagBytes.CopyTo(fwBytes.AsSpan(256));
            File.WriteAllBytes(validBinPath, fwBytes);

            var validReport = CameraFirmwareAndGuardianService.AnalyzeFirmwareBinary(validBinPath, c200);
            Assert.True(validReport.PassedPreFlashSanityChecks);
            Assert.True(validReport.MatchesAnkerCdcProtocol);
            Assert.Equal(132, validReport.AnkerCdcFrameCount498); // ceil(65536 / 498) == 132
            Assert.Contains(validReport.DetectedStringsAndTags, s => s.Contains("A3369", StringComparison.OrdinalIgnoreCase));

            var (dryOk, drySummary) = CameraFirmwareAndGuardianService.SimulateDryRunCdcPacketPlan(validBinPath);
            Assert.True(dryOk);
            Assert.Contains("132", drySummary);

            // 2. Undersized < 32 KB file is blocked by pre-flash sanity gate
            var tinyBinPath = Path.Combine(tempDir, "too_small.bin");
            File.WriteAllBytes(tinyBinPath, new byte[4096]);
            var tinyReport = CameraFirmwareAndGuardianService.AnalyzeFirmwareBinary(tinyBinPath, c200);
            Assert.False(tinyReport.PassedPreFlashSanityChecks);
            Assert.False(tinyReport.MatchesAnkerCdcProtocol);

            // 3. BR300 .pkg format is blocked for Anker C200 (PID 3369)
            var wrongExtPath = Path.Combine(tempDir, "wrong_format.pkg");
            File.WriteAllBytes(wrongExtPath, fwBytes);
            var pkgReport = CameraFirmwareAndGuardianService.AnalyzeFirmwareBinary(wrongExtPath, c200);
            Assert.False(pkgReport.PassedPreFlashSanityChecks);
            Assert.False(pkgReport.MatchesAnkerCdcProtocol);

            // 4. Virtual Firmware Override (.waom-camfw.json) round-trips and matches target VID/PID
            var profile = new SavedCameraProfile(
                Id: "p1",
                ProfileName: "Locked Studio",
                DeviceMatchKey: c200.DeviceId,
                DeviceName: c200.FriendlyName,
                SerialNumber: c200.SerialNumber,
                AutoFocus: false,
                ManualFocusValue: 395,
                FovDegrees: 78,
                AntiFlicker: CameraAntiFlickerMode.Hz60,
                HardwareHorizontalFlip: true);

            var template = CameraFirmwareAndGuardianService.CreateAiReadyOverrideTemplate(c200, profile);
            var ovPath = Path.Combine(tempDir, "c200_override.waom-camfw.json");
            CameraFirmwareAndGuardianService.SaveVirtualOverrideToFile(template, ovPath);

            var loadedOv = CameraFirmwareAndGuardianService.LoadVirtualOverrideFromFile(ovPath);
            Assert.True(loadedOv.ForceManualFocusLock);
            Assert.Equal(395, loadedOv.LockedFocusValue);
            Assert.Equal(78, loadedOv.AnkerFovDegrees);
            Assert.True(CameraFirmwareAndGuardianService.VirtualOverrideMatchesCamera(loadedOv, c200));

            var otherWebcam = c200 with { UsbVid = "046D", UsbPid = "085E", FriendlyName = "Logitech BRIO" };
            Assert.False(CameraFirmwareAndGuardianService.VirtualOverrideMatchesCamera(loadedOv, otherWebcam));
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
    public async Task AnkerWorkIniImporter_StatePersistence_AndBootStartupResolution_WorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WaomCamStateTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var c200 = CreateMockAnkerC200();
            var iniPath = Path.Combine(tempDir, "datainfo_A3369.ini");
            File.WriteAllText(iniPath, """
                [ACNV9P1E36601147_config]
                resolutionW=2560
                resolutionH=1440
                fovValue=78
                brightness=56
                sharpness=52
                saturation=54
                contrast=48
                brighteningMode=1
                autoWhiteBalance=0
                whiteBalance=5200
                autoFocus=0
                focusValue=415
                horiFilp=1
                zoom=110
                pan=-3
                tilt=2
                """, Encoding.UTF8);

            var imported = CameraStudioService.TryParseAnkerWorkIni(iniPath, c200);
            Assert.NotNull(imported);
            Assert.Equal(CameraResolutionTier.P1440_2K, imported!.PreferredResolution);
            Assert.Equal(78, imported.FovDegrees);
            Assert.Equal(56, imported.Brightness);
            Assert.Equal(52, imported.Sharpness);
            Assert.Equal(54, imported.Saturation);
            Assert.Equal(48, imported.Contrast);
            Assert.True(imported.OptimizeBrightnessHdr);
            Assert.False(imported.AutoWhiteBalance);
            Assert.Equal(5200, imported.ManualWhiteBalanceKelvin);
            Assert.False(imported.AutoFocus);
            Assert.Equal(415, imported.ManualFocusValue);
            Assert.True(imported.LockFocusGuardian);
            Assert.True(imported.HardwareHorizontalFlip);

            // Persist as Windows Boot Default in isolated temp state JSON
            var bootPreset = imported with
            {
                ProfileName = "Desk 2K Locked Focus",
                IsStartupDefault = true,
                IspSettings = CameraIspSettings.Default with { ColorLook = CameraColorLookPreset.WarmPodcastGlow }
            };

            var statePath = Path.Combine(tempDir, "camera_studio.json");
            var state = new SavedCameraStudioState(
                SavedProfiles: [bootPreset],
                LastActiveDeviceStates: [],
                EnableFocusLockGuardianDaemon: true);

            CameraStudioService.QueueSaveStateBackground(state, statePath);
            await CameraStudioService.FlushPendingSavesAsync();

            var loadedState = CameraStudioService.LoadState(statePath);
            Assert.Single(loadedState.SafePresets);
            Assert.Equal("Desk 2K Locked Focus", loadedState.SafePresets[0].ProfileName);
            Assert.Equal(CameraColorLookPreset.WarmPodcastGlow, loadedState.SafePresets[0].SafeIsp.ColorLook);

            // Verify ResolveBootStartupProfiles matches physical C200 and ignores virtual cameras
            var obsVirtual = c200 with
            {
                DeviceId = "VIRTUAL_OBS",
                FriendlyName = "OBS Virtual Camera",
                SerialNumber = null,
                IsVirtualCamera = true
            };

            var (updatedAfterBoot, toApply) = CameraStudioService.ResolveBootStartupProfiles(loadedState, [obsVirtual, c200]);
            Assert.Single(toApply);
            Assert.Equal(c200.DeviceId, toApply[0].Camera.DeviceId);
            Assert.Equal(415, toApply[0].Profile.ManualFocusValue);
            Assert.Single(updatedAfterBoot.SafeLastStates);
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
    public void GreenScreenEngine_ChromaKey_CustomImage_BokehBlur_AndEmbeddedAiSegmentation_WorkCleanly()
    {
        const int w = 64;
        const int h = 64;
        byte[] src = new byte[w * h * 4];
        byte[] dst = new byte[w * h * 4];

        // Fill outer background with green cloth (#00B140 -> R=0, G=177, B=64)
        // and inner person box (16..48, 16..48) with warm skin tone (R=215, G=160, B=130)
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                bool isSubject = x >= 16 && x < 48 && y >= 16 && y < 48;
                src[idx + 0] = isSubject ? (byte)130 : (byte)64;  // B
                src[idx + 1] = isSubject ? (byte)160 : (byte)177; // G
                src[idx + 2] = isSubject ? (byte)215 : (byte)0;   // R
                src[idx + 3] = 255;
            }
        }

        using var pipeline = new CameraIspPipeline();

        // 1. Chroma Key -> Custom Background Image (solid deep red R=200, G=20, B=30)
        byte[] customBg = new byte[32 * 32 * 4];
        for (int i = 0; i < customBg.Length; i += 4)
        {
            customBg[i + 0] = 30;  // B
            customBg[i + 1] = 20;  // G
            customBg[i + 2] = 200; // R
            customBg[i + 3] = 255;
        }
        pipeline.SetCustomBackgroundBgraFrame(customBg, 32, 32);

        var chromaCustomImg = CameraIspSettings.Default with
        {
            GreenScreenMode = CameraGreenScreenKeyMode.ChromaColorKey,
            VirtualBackgroundEffect = CameraVirtualBackgroundEffect.CustomImage,
            ChromaKeyColorHex = "#00B140",
            GreenScreenThreshold = 40,
            GreenScreenFeather = 10,
            GreenScreenSpillSuppression = 60
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, chromaCustomImg);

        // Upper-right sampled corner color should match #00B140
        Assert.Equal("#00B140", pipeline.LatestSampledCornerColorHex);

        // Background corner (2,2) is replaced by Custom Image (B=30, G=20, R=200)
        int bgCorner = ((2 * w) + 2) * 4;
        Assert.Equal(30, dst[bgCorner + 0]);
        Assert.Equal(20, dst[bgCorner + 1]);
        Assert.Equal(200, dst[bgCorner + 2]);

        // Subject center (32,32) preserves warm skin tone (B=130, G=160, R=215)
        int fgCenter = ((32 * w) + 32) * 4;
        Assert.Equal(130, dst[fgCenter + 0]);
        Assert.Equal(160, dst[fgCenter + 1]);
        Assert.Equal(215, dst[fgCenter + 2]);

        // 2. Chroma Key -> Pure Broadcast #00FF00 Virtual Green Screen
        var chromaPureGreen = chromaCustomImg with
        {
            VirtualBackgroundEffect = CameraVirtualBackgroundEffect.VirtualGreenScreen
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, chromaPureGreen);
        Assert.Equal(0, dst[bgCorner + 0]);
        Assert.Equal(255, dst[bgCorner + 1]);
        Assert.Equal(0, dst[bgCorner + 2]);

        // 3. Embedded 451 KB AI Person Cutout + DSLR Bokeh Blur runs cleanly offline (Eco 2-frame cadence)
        var aiBokeh = CameraIspSettings.Default with
        {
            GreenScreenMode = CameraGreenScreenKeyMode.AiPersonNoCloth,
            VirtualBackgroundEffect = CameraVirtualBackgroundEffect.StudioBokehBlur,
            EcoLowResourceAi = true,
            BackgroundBlurStrength = 70
        };
        pipeline.ProcessFrameBgra32(src, dst, w, h, aiBokeh);
        pipeline.ProcessFrameBgra32(src, dst, w, h, aiBokeh); // Eco alternate-frame reuse pass
        Assert.NotEqual("Model Resource Unavailable", pipeline.AiAccelerationBadge);
        Assert.NotEqual("Unavailable", pipeline.AiAccelerationBadge);
    }

    [Fact]
    public void SavedCameraStudioState_SchemaMigration_DiscardsLegacyV230LastStates_WhileKeepingNamedPresets()
    {
        var c200 = CreateMockAnkerC200();
        var namedPreset = new SavedCameraProfile("id1", "My Named Preset", c200.DeviceId, c200.FriendlyName, c200.SerialNumber);
        var staleLastState = new SavedCameraProfile("id2", "Live Hardware", c200.DeviceId, c200.FriendlyName, null, Gamma: 800, ManualExposureValue: -1);

        var legacyV230 = new SavedCameraStudioState(
            SavedProfiles: [namedPreset],
            LastActiveDeviceStates: [staleLastState],
            SchemaVersion: 0);

        Assert.Single(legacyV230.SafePresets);
        Assert.Empty(legacyV230.SafeLastStates);

        var normalizedV2 = legacyV230.Normalize();
        Assert.Equal(SavedCameraStudioState.CurrentSchemaVersion, normalizedV2.SchemaVersion);
        Assert.Single(normalizedV2.SafePresets);
        Assert.Empty(normalizedV2.SafeLastStates);
    }
}
