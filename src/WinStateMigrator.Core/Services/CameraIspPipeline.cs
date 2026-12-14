using System.Globalization;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// High-throughput zero-allocation Software ISP pixel pipeline (BGRA32 -> BGRA32):
/// - Precomputed 256-entry R/G/B tone + temperature + tint + gamma + lift/gain LUTs
/// - Skin-safe Vibrance &amp; 7 Studio Color Look Presets (Natural, Warm Podcast, Crisp Tech, Teal &amp; Orange, Noir Mono, Cyberpunk, High-Key)
/// - Smooth Digital Crop-Zoom (1.0x..4.0x) + X/Y Pan + Mirror/Vertical Flip
/// - Shape &amp; Streamer Masking (Circle Facecam, Rounded Card, Portrait 9:16, Cinema 2.39:1 Letterbox)
/// - Outside-Mask Room Treatments (Dimmed Studio Spotlight, Room Privacy Mosaic Pixelation, Solid Blackout, Transparent Cutout)
/// - Dedicated Rectangular Room Privacy Censorship Box + Smooth Radial Vignette + Split Before/After Compare.
/// </summary>
public sealed class CameraIspPipeline
{
    private readonly object _lutLock = new();
    private CameraIspSettings _cachedSettings = CameraIspSettings.Default;
    private readonly byte[] _lutB = new byte[256];
    private readonly byte[] _lutG = new byte[256];
    private readonly byte[] _lutR = new byte[256];
    private bool _lutsInitialized;

    public CameraIspPipeline()
    {
        RebuildLuts(CameraIspSettings.Default);
    }

    /// <summary>
    /// Safe span overload for unit tests and snapshot processing.
    /// </summary>
    public unsafe void ProcessFrameBgra32(
        ReadOnlySpan<byte> sourceBgra,
        Span<byte> destBgra,
        int width,
        int height,
        CameraIspSettings settings)
    {
        int required = checked(width * height * 4);
        if (sourceBgra.Length < required || destBgra.Length < required || width <= 0 || height <= 0)
        {
            return;
        }

        fixed (byte* pSrc = sourceBgra)
        fixed (byte* pDst = destBgra)
        {
            ProcessFrameBgra32Unsafe(pSrc, pDst, width, height, settings);
        }
    }

    public unsafe void ProcessFrameBgra32Unsafe(
        byte* pSrc,
        byte* pDst,
        int width,
        int height,
        CameraIspSettings settings)
    {
        if (pSrc == null || pDst == null || width <= 0 || height <= 0)
        {
            return;
        }

        int totalBytes = width * height * 4;
        if (settings.IsIdentityBypass)
        {
            Buffer.MemoryCopy(pSrc, pDst, totalBytes, totalBytes);
            return;
        }

        EnsureLutsUpToDate(settings);

        byte[] lutB = _lutB;
        byte[] lutG = _lutG;
        byte[] lutR = _lutR;

        var look = settings.ColorLook;
        bool isNoirMono = look == CameraColorLookPreset.MoodyNoirMono;
        bool isTealOrange = look == CameraColorLookPreset.TealAndOrangeCinema;
        bool isCyberpunk = look == CameraColorLookPreset.CyberpunkNeon;

        float vibranceAmt = (float)Math.Clamp(settings.Vibrance / 100.0, -1.0, 1.5);
        if (look == CameraColorLookPreset.CrispTechStudio) vibranceAmt += 0.18f;
        else if (look == CameraColorLookPreset.CyberpunkNeon) vibranceAmt += 0.35f;
        else if (look == CameraColorLookPreset.WarmPodcastGlow) vibranceAmt += 0.12f;
        bool hasVibrance = Math.Abs(vibranceAmt) > 0.01f && !isNoirMono;

        float vigStrength = (float)Math.Clamp(settings.VignetteStrength / 100.0, 0.0, 1.0);
        if (isNoirMono && vigStrength < 0.25f) vigStrength = 0.25f;
        bool hasVignette = vigStrength > 0.005f;

        // Spatial Crop-Zoom & Pan mapping (16.16 fixed-point source coordinates)
        double zoom = Math.Clamp(settings.DigitalZoomFactor, 1.0, 4.0);
        double cropW = width / zoom;
        double cropH = height / zoom;
        double maxOffsetX = (width - cropW) * 0.5;
        double maxOffsetY = (height - cropH) * 0.5;
        double panX = Math.Clamp(settings.DigitalPanX, -1.0, 1.0);
        double panY = Math.Clamp(settings.DigitalPanY, -1.0, 1.0);
        double startX = maxOffsetX + (panX * maxOffsetX);
        double startY = maxOffsetY + (panY * maxOffsetY);
        double stepX = cropW / Math.Max(1, width);
        double stepY = cropH / Math.Max(1, height);

        bool mirrorH = settings.SoftwareMirrorHorizontal;
        bool flipV = settings.SoftwareFlipVertical;
        bool hasSpatialTransform = zoom > 1.001 || mirrorH || flipV;

        // Privacy censorship rectangle
        bool hasCensorBox = settings.EnablePrivacyCensorZone;
        bool censorSolid = settings.PrivacyZoneSolidBlackout;
        int censorX0 = (int)Math.Round((Math.Clamp(settings.PrivacyZoneLeftPercent, 0, 98) / 100.0) * width);
        int censorY0 = (int)Math.Round((Math.Clamp(settings.PrivacyZoneTopPercent, 0, 98) / 100.0) * height);
        int censorX1 = Math.Clamp(censorX0 + (int)Math.Round((Math.Clamp(settings.PrivacyZoneWidthPercent, 2, 100) / 100.0) * width), 0, width);
        int censorY1 = Math.Clamp(censorY0 + (int)Math.Round((Math.Clamp(settings.PrivacyZoneHeightPercent, 2, 100) / 100.0) * height), 0, height);
        int pixelBlock = Math.Clamp(settings.MaskPixelateBlockSize, 6, 64);

        // Mask geometry
        var maskShape = settings.MaskShape;
        var outsideMode = settings.MaskOutsideMode;
        bool hasMask = maskShape != CameraMaskShape.None;
        float maskScale = (float)Math.Clamp(settings.MaskSizePercent / 100.0, 0.30, 1.0);
        float featherNorm = (float)Math.Clamp(settings.MaskFeatherPercent / 100.0, 0.01, 0.65);
        float spotlightDim = (float)Math.Clamp(settings.SpotlightOutsideBrightness, 0.04, 0.85);
        bool showBorder = settings.ShowMaskAccentBorder && outsideMode != CameraMaskOutsideMode.DimmedSpotlight;
        ParseHexColorBgr(settings.MaskBorderColorHex, out byte borderB, out byte borderG, out byte borderR);

        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float minHalf = MathF.Min(halfW, halfH);
        float invHalfW = 1.0f / MathF.Max(1f, halfW);
        float invHalfH = 1.0f / MathF.Max(1f, halfH);

        bool splitCompare = settings.SplitBeforeAfterCompare;
        int splitX = width / 2;

        Parallel.For(0, height, y =>
        {
            byte* dstRow = pDst + (y * width * 4);

            int srcY = y;
            if (hasSpatialTransform)
            {
                double mappedY = flipV ? (startY + ((height - 1 - y) * stepY)) : (startY + (y * stepY));
                srcY = Math.Clamp((int)mappedY, 0, height - 1);
            }

            float ny = (y - halfH) * invHalfH; // -1..+1

            for (int x = 0; x < width; x++)
            {
                byte* dstPx = dstRow + (x * 4);

                if (splitCompare && x < splitX)
                {
                    byte* rawPx = pSrc + (((y * width) + x) * 4);
                    dstPx[0] = rawPx[0];
                    dstPx[1] = rawPx[1];
                    dstPx[2] = rawPx[2];
                    dstPx[3] = 255;
                    continue;
                }

                if (splitCompare && x == splitX)
                {
                    dstPx[0] = 246;
                    dstPx[1] = 130;
                    dstPx[2] = 59;
                    dstPx[3] = 255;
                    continue;
                }

                int sampleX = x;
                int sampleY = srcY;
                if (hasSpatialTransform)
                {
                    double mappedX = mirrorH ? (startX + ((width - 1 - x) * stepX)) : (startX + (x * stepX));
                    sampleX = Math.Clamp((int)mappedX, 0, width - 1);
                }

                // Rectangular Room Privacy Censorship Box
                if (hasCensorBox && x >= censorX0 && x < censorX1 && y >= censorY0 && y < censorY1)
                {
                    if (censorSolid)
                    {
                        dstPx[0] = 14;
                        dstPx[1] = 17;
                        dstPx[2] = 24;
                        dstPx[3] = 255;
                        continue;
                    }

                    int bx = (sampleX / pixelBlock) * pixelBlock + (pixelBlock / 2);
                    int by = (sampleY / pixelBlock) * pixelBlock + (pixelBlock / 2);
                    sampleX = Math.Clamp(bx, 0, width - 1);
                    sampleY = Math.Clamp(by, 0, height - 1);
                }

                // Evaluate shape mask coverage (1.0 = inside facecam, 0.0 = outside)
                float maskAlpha = 1.0f;
                float edgeDistancePx = 999f;
                if (hasMask)
                {
                    ComputeMaskCoverage(
                        maskShape,
                        outsideMode,
                        x,
                        y,
                        width,
                        height,
                        halfW,
                        halfH,
                        minHalf,
                        maskScale,
                        featherNorm,
                        out maskAlpha,
                        out edgeDistancePx);

                    if (outsideMode == CameraMaskOutsideMode.PrivacyPixelateRoom && maskAlpha < 0.85f)
                    {
                        int bx = (sampleX / pixelBlock) * pixelBlock + (pixelBlock / 2);
                        int by = (sampleY / pixelBlock) * pixelBlock + (pixelBlock / 2);
                        sampleX = Math.Clamp(bx, 0, width - 1);
                        sampleY = Math.Clamp(by, 0, height - 1);
                    }
                }

                byte* srcPx = pSrc + (((sampleY * width) + sampleX) * 4);
                int b = lutB[srcPx[0]];
                int g = lutG[srcPx[1]];
                int r = lutR[srcPx[2]];

                if (isNoirMono)
                {
                    int luma = ((r * 77) + (g * 150) + (b * 29)) >> 8;
                    // S-curve contrast punch for classic Noir B&W
                    luma = Math.Clamp(((luma - 128) * 295 >> 8) + 128, 0, 255);
                    r = g = b = luma;
                }
                else if (isTealOrange)
                {
                    int luma = ((r * 77) + (g * 150) + (b * 29)) >> 8;
                    if (luma < 128)
                    {
                        // Cool teal shadows
                        int shadowWeight = (128 - luma) >> 3;
                        b = Math.Min(255, b + shadowWeight);
                        g = Math.Min(255, g + (shadowWeight >> 1));
                        r = Math.Max(0, r - (shadowWeight >> 1));
                    }
                    else
                    {
                        // Warm golden-orange skin/highlights
                        int hiWeight = (luma - 128) >> 3;
                        r = Math.Min(255, r + hiWeight);
                        g = Math.Min(255, g + (hiWeight >> 2));
                        b = Math.Max(0, b - (hiWeight >> 1));
                    }
                }
                else if (isCyberpunk)
                {
                    int luma = ((r * 77) + (g * 150) + (b * 29)) >> 8;
                    if (luma < 135)
                    {
                        int w = (135 - luma) >> 3;
                        b = Math.Min(255, b + (w * 3 >> 1));
                        r = Math.Min(255, r + (w >> 1));
                    }
                    else
                    {
                        int w = (luma - 135) >> 3;
                        b = Math.Min(255, b + w);
                        g = Math.Min(255, g + (w >> 1));
                    }
                }

                if (hasVibrance)
                {
                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    float sat = (maxC - minC) / 255.0f;
                    float boost = 1.0f + (vibranceAmt * (1.0f - sat));
                    float luma = (0.299f * r) + (0.587f * g) + (0.114f * b);
                    r = Math.Clamp((int)(luma + ((r - luma) * boost)), 0, 255);
                    g = Math.Clamp((int)(luma + ((g - luma) * boost)), 0, 255);
                    b = Math.Clamp((int)(luma + ((b - luma) * boost)), 0, 255);
                }

                if (hasVignette)
                {
                    float nx = (x - halfW) * invHalfW;
                    float r2 = (nx * nx) + (ny * ny); // 0 center .. 2 corners
                    float vigGain = Math.Clamp(1.0f - (vigStrength * r2 * 0.58f), 0.12f, 1.0f);
                    r = (int)(r * vigGain);
                    g = (int)(g * vigGain);
                    b = (int)(b * vigGain);
                }

                byte outAlpha = 255;
                if (hasMask)
                {
                    if (showBorder && maskShape is CameraMaskShape.CircleFacecam or CameraMaskShape.RoundedStreamerCard or CameraMaskShape.Portrait9x16 &&
                        edgeDistancePx >= -2.4f && edgeDistancePx <= 0.8f)
                    {
                        r = borderR;
                        g = borderG;
                        b = borderB;
                        maskAlpha = 1.0f;
                    }

                    switch (outsideMode)
                    {
                        case CameraMaskOutsideMode.DimmedSpotlight:
                        {
                            float gain = spotlightDim + ((1.0f - spotlightDim) * maskAlpha);
                            r = (int)(r * gain);
                            g = (int)(g * gain);
                            b = (int)(b * gain);
                            break;
                        }
                        case CameraMaskOutsideMode.PrivacyPixelateRoom:
                        {
                            // Slight dim on pixelated room background so subject pops cleanly
                            float gain = 0.72f + (0.28f * maskAlpha);
                            r = (int)(r * gain);
                            g = (int)(g * gain);
                            b = (int)(b * gain);
                            break;
                        }
                        case CameraMaskOutsideMode.SolidBlackout:
                        {
                            r = (int)(r * maskAlpha);
                            g = (int)(g * maskAlpha);
                            b = (int)(b * maskAlpha);
                            break;
                        }
                        case CameraMaskOutsideMode.TransparentCutout:
                        {
                            outAlpha = (byte)Math.Clamp((int)(maskAlpha * 255.0f), 0, 255);
                            r = (r * outAlpha) >> 8;
                            g = (g * outAlpha) >> 8;
                            b = (b * outAlpha) >> 8;
                            break;
                        }
                    }
                }

                dstPx[0] = (byte)b;
                dstPx[1] = (byte)g;
                dstPx[2] = (byte)r;
                dstPx[3] = outAlpha;
            }
        });
    }

    private static void ComputeMaskCoverage(
        CameraMaskShape shape,
        CameraMaskOutsideMode outsideMode,
        int x,
        int y,
        int width,
        int height,
        float halfW,
        float halfH,
        float minHalf,
        float maskScale,
        float featherNorm,
        out float alpha,
        out float signedDistancePx)
    {
        float featherPx = outsideMode == CameraMaskOutsideMode.DimmedSpotlight
            ? MathF.Max(12f, minHalf * featherNorm * 1.35f)
            : 2.0f;

        switch (shape)
        {
            case CameraMaskShape.CircleFacecam:
            {
                float radius = minHalf * maskScale;
                float dx = x - halfW;
                float dy = y - halfH;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                signedDistancePx = dist - radius; // < 0 inside, > 0 outside
                break;
            }

            case CameraMaskShape.RoundedStreamerCard:
            {
                float boxHalfW = halfW * maskScale;
                float boxHalfH = halfH * maskScale;
                float cornerR = MathF.Min(boxHalfW, boxHalfH) * 0.22f;
                float qx = MathF.Abs(x - halfW) - (boxHalfW - cornerR);
                float qy = MathF.Abs(y - halfH) - (boxHalfH - cornerR);
                float outX = MathF.Max(qx, 0f);
                float outY = MathF.Max(qy, 0f);
                signedDistancePx = MathF.Sqrt((outX * outX) + (outY * outY)) + MathF.Min(MathF.Max(qx, qy), 0f) - cornerR;
                break;
            }

            case CameraMaskShape.Portrait9x16:
            {
                float targetHalfW = MathF.Min(halfW, (height * (9f / 16f)) * 0.5f * maskScale);
                signedDistancePx = MathF.Abs(x - halfW) - targetHalfW;
                break;
            }

            case CameraMaskShape.CinemaLetterbox239:
            {
                float targetHalfH = MathF.Min(halfH, (width / 2.39f) * 0.5f * maskScale);
                signedDistancePx = MathF.Abs(y - halfH) - targetHalfH;
                featherPx = outsideMode == CameraMaskOutsideMode.DimmedSpotlight ? featherPx : 1.2f;
                break;
            }

            default:
                signedDistancePx = -999f;
                alpha = 1.0f;
                return;
        }

        if (signedDistancePx <= -featherPx)
        {
            alpha = 1.0f;
        }
        else if (signedDistancePx >= featherPx)
        {
            alpha = 0.0f;
        }
        else
        {
            float t = (signedDistancePx + featherPx) / (2.0f * featherPx); // 0..1
            alpha = 1.0f - (t * t * (3.0f - (2.0f * t))); // smoothstep
        }
    }

    private void EnsureLutsUpToDate(CameraIspSettings settings)
    {
        if (_lutsInitialized && _cachedSettings == settings)
        {
            return;
        }

        lock (_lutLock)
        {
            if (_lutsInitialized && _cachedSettings == settings)
            {
                return;
            }

            RebuildLuts(settings);
            _cachedSettings = settings;
            _lutsInitialized = true;
        }
    }

    private void RebuildLuts(CameraIspSettings s)
    {
        double temp = Math.Clamp(s.TemperatureShift, -100.0, 100.0) / 100.0;
        double tint = Math.Clamp(s.TintShift, -100.0, 100.0) / 100.0;
        double lift = Math.Clamp(s.ExposureLift, -60.0, 60.0) / 255.0;
        double gain = Math.Clamp(s.HighlightGain, 0.35, 2.5);
        double gamma = Math.Clamp(s.SoftwareGamma, 0.35, 2.6);

        double rScale = Math.Clamp(s.RedChannelGain, 0.3, 2.0) * (1.0 + (temp * 0.22) + (tint * 0.08));
        double gScale = Math.Clamp(s.GreenChannelGain, 0.3, 2.0) * (1.0 - (tint * 0.14));
        double bScale = Math.Clamp(s.BlueChannelGain, 0.3, 2.0) * (1.0 - (temp * 0.22) + (tint * 0.08));

        // Fold Studio Look base tone adjustments into the 3 channel LUTs
        switch (s.ColorLook)
        {
            case CameraColorLookPreset.WarmPodcastGlow:
                rScale *= 1.08;
                gScale *= 1.01;
                bScale *= 0.91;
                gamma *= 0.96;
                lift += 0.015;
                break;

            case CameraColorLookPreset.CrispTechStudio:
                rScale *= 0.98;
                bScale *= 1.04;
                gain *= 1.06;
                lift -= 0.02;
                break;

            case CameraColorLookPreset.HighKeyBright:
                gain *= 1.15;
                gamma *= 0.86;
                lift += 0.03;
                break;
        }

        double invGamma = 1.0 / Math.Max(0.2, gamma);

        for (int i = 0; i < 256; i++)
        {
            double norm = i / 255.0;
            double curved = Math.Pow(Math.Clamp((norm + lift) * gain, 0.0, 1.0), invGamma);

            // Subtle S-curve for Crisp Tech Studio
            if (s.ColorLook == CameraColorLookPreset.CrispTechStudio)
            {
                curved = Math.Clamp(0.5 + ((curved - 0.5) * 1.10), 0.0, 1.0);
            }

            _lutR[i] = (byte)Math.Clamp((int)Math.Round(curved * rScale * 255.0), 0, 255);
            _lutG[i] = (byte)Math.Clamp((int)Math.Round(curved * gScale * 255.0), 0, 255);
            _lutB[i] = (byte)Math.Clamp((int)Math.Round(curved * bScale * 255.0), 0, 255);
        }
    }

    private static void ParseHexColorBgr(string? hex, out byte b, out byte g, out byte r)
    {
        b = 246;
        g = 130;
        r = 59; // #3B82F6 default WAOM blue
        if (string.IsNullOrWhiteSpace(hex)) return;

        var clean = hex.Trim().TrimStart('#');
        if (clean.Length == 8) clean = clean[2..];
        if (clean.Length == 6 &&
            byte.TryParse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte pr) &&
            byte.TryParse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte pg) &&
            byte.TryParse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte pb))
        {
            r = pr;
            g = pg;
            b = pb;
        }
    }
}
