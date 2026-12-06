using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenRGB.NET;
using WinStateMigrator.Core.Models;
using ORgbColor = OpenRGB.NET.Color;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Universal multi-brand RGB &amp; Lighting controller powered by the open-source OpenRGB SDK (127.0.0.1:6742).
/// Supports 1,000+ devices across Gigabyte, Sapphire (TriXX/Nitro+), ASUS Aura, MSI Mystic Light,
/// PNY, Zotac, Razer, Logitech, Corsair, G.Skill, Kingston, and ARGB fans/strips — without vendor bloatware.
/// </summary>
public sealed class RgbLightingService : IDisposable
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 6742;

    private readonly object _syncLock = new();
    private OpenRgbClient? _client;

    public bool IsConnected => _client is { Connected: true };

    public static string GetProfilesFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "rgb_profiles.json");
    }

    public static List<RgbLightingProfile> LoadProfiles(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<RgbLightingProfile>>(json, BackupManifest.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void SaveProfiles(IReadOnlyList<RgbLightingProfile> profiles, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetProfilesFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(profiles, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public bool TryConnect(out string error) => TryConnect(DefaultHost, DefaultPort, out error);

    public bool TryConnect(string host, int port, out string error)
    {
        error = string.Empty;
        lock (_syncLock)
        {
            DisconnectInternal();
            try
            {
                var client = new OpenRgbClient(host, port, "WinState Migrator RGB", autoConnect: false, 2500);
                client.Connect();
                _client = client;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    public void Disconnect()
    {
        lock (_syncLock)
        {
            DisconnectInternal();
        }
    }

    private void DisconnectInternal()
    {
        if (_client is not null)
        {
            try { _client.Dispose(); } catch { }
            _client = null;
        }
    }

    public IReadOnlyList<RgbDeviceInfo> GetDevices()
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return [];
            }

            var controllers = _client.GetAllControllerData();
            var list = new List<RgbDeviceInfo>(controllers.Length);

            for (var i = 0; i < controllers.Length; i++)
            {
                var dev = controllers[i];
                var modes = dev.Modes
                    .Select((m, idx) => new RgbModeInfo(idx, m.Name))
                    .ToList();

                var activeModeName = dev.ActiveModeIndex >= 0 && dev.ActiveModeIndex < dev.Modes.Length
                    ? dev.Modes[dev.ActiveModeIndex].Name
                    : "Unknown";

                var firstColor = dev.Colors.Length > 0 ? dev.Colors[0] : new ORgbColor(0, 0, 0);
                var primaryHex = ToHex(firstColor.R, firstColor.G, firstColor.B);

                list.Add(new RgbDeviceInfo(
                    Index: i,
                    Name: dev.Name,
                    DeviceType: dev.Type.ToString(),
                    Vendor: string.IsNullOrWhiteSpace(dev.Vendor) ? "Generic" : dev.Vendor,
                    LedCount: dev.Leds.Length,
                    ActiveModeIndex: dev.ActiveModeIndex,
                    ActiveModeName: activeModeName,
                    PrimaryColorHex: primaryHex,
                    Modes: modes));
            }

            return list;
        }
    }

    public int ApplyStaticColorToAll(byte r, byte g, byte b)
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return 0;
            }

            var controllers = _client.GetAllControllerData();
            var color = new ORgbColor(r, g, b);
            var updated = 0;

            for (var i = 0; i < controllers.Length; i++)
            {
                var dev = controllers[i];
                if (dev.Colors.Length == 0) continue;

                try
                {
                    var directOrStaticIdx = FindBestSoftwareControlMode(dev);
                    if (directOrStaticIdx >= 0 && dev.ActiveModeIndex != directOrStaticIdx)
                    {
                        _client.UpdateMode(i, directOrStaticIdx);
                    }

                    var colors = new ORgbColor[dev.Colors.Length];
                    Array.Fill(colors, color);
                    _client.UpdateLeds(i, colors);
                    updated++;
                }
                catch
                {
                    // Continue updating remaining controllers even if one rejects Direct mode
                }
            }

            return updated;
        }
    }

    public bool ApplyToSingleDevice(int deviceIndex, int? modeIndex, byte r, byte g, byte b)
    {
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected)
            {
                return false;
            }

            var dev = _client.GetControllerData(deviceIndex);
            if (modeIndex.HasValue && modeIndex.Value >= 0 && modeIndex.Value < dev.Modes.Length)
            {
                _client.UpdateMode(deviceIndex, modeIndex.Value);
            }

            if (dev.Colors.Length > 0)
            {
                var colors = new ORgbColor[dev.Colors.Length];
                Array.Fill(colors, new ORgbColor(r, g, b));
                _client.UpdateLeds(deviceIndex, colors);
            }

            return true;
        }
    }

    /// <summary>
    /// Streams smooth software RGB effects (Breathing, RainbowWave, ColorCycle) to all connected devices
    /// until cancelled.
    /// </summary>
    public async Task RunSoftwareEffectLoopAsync(
        RgbEffectKind effect,
        byte baseR,
        byte baseG,
        byte baseB,
        int speedPercent,
        CancellationToken cancellationToken)
    {
        if (effect == RgbEffectKind.LightsOut)
        {
            ApplyStaticColorToAll(0, 0, 0);
            return;
        }

        if (effect == RgbEffectKind.Static)
        {
            ApplyStaticColorToAll(baseR, baseG, baseB);
            return;
        }

        // Switch controllers to Direct mode once before streaming frames
        int[] ledCounts;
        lock (_syncLock)
        {
            if (_client is null || !_client.Connected) return;
            var controllers = _client.GetAllControllerData();
            ledCounts = new int[controllers.Length];
            for (var i = 0; i < controllers.Length; i++)
            {
                ledCounts[i] = controllers[i].Colors.Length;
                var directIdx = FindBestSoftwareControlMode(controllers[i]);
                if (directIdx >= 0 && controllers[i].ActiveModeIndex != directIdx)
                {
                    try { _client.UpdateMode(i, directIdx); } catch { }
                }
            }
        }

        var speedScale = Math.Clamp(speedPercent, 10, 100) / 50.0;
        var phase = 0.0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)); // 20 FPS smooth, minimal CPU

        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            phase += 0.06 * speedScale;
            lock (_syncLock)
            {
                if (_client is null || !_client.Connected) return;

                for (var devIdx = 0; devIdx < ledCounts.Length; devIdx++)
                {
                    var count = ledCounts[devIdx];
                    if (count <= 0) continue;

                    var colors = new ORgbColor[count];
                    switch (effect)
                    {
                        case RgbEffectKind.Breathing:
                        {
                            var brightness = 0.12 + 0.88 * (0.5 + 0.5 * Math.Sin(phase));
                            var c = new ORgbColor(
                                (byte)Math.Clamp(baseR * brightness, 0, 255),
                                (byte)Math.Clamp(baseG * brightness, 0, 255),
                                (byte)Math.Clamp(baseB * brightness, 0, 255));
                            Array.Fill(colors, c);
                            break;
                        }
                        case RgbEffectKind.ColorCycle:
                        {
                            var hue = (phase * 35.0) % 360.0;
                            var (cr, cg, cb) = HsvToRgb(hue, 1.0, 1.0);
                            Array.Fill(colors, new ORgbColor(cr, cg, cb));
                            break;
                        }
                        case RgbEffectKind.RainbowWave:
                        {
                            for (var led = 0; led < count; led++)
                            {
                                var hue = (phase * 50.0 + (led * 360.0 / Math.Max(count, 8))) % 360.0;
                                var (cr, cg, cb) = HsvToRgb(hue, 1.0, 1.0);
                                colors[led] = new ORgbColor(cr, cg, cb);
                            }
                            break;
                        }
                    }

                    try { _client.UpdateLeds(devIdx, colors); } catch { }
                }
            }
        }
    }

    public static string GetManagedEngineDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "engines", "openrgb");
    }

    public static string? FindInstalledOpenRgbExe()
    {
        // 1. Check our managed embedded engine folder first
        var managedDir = GetManagedEngineDirectory();
        if (Directory.Exists(managedDir))
        {
            try
            {
                var managedExe = Directory.EnumerateFiles(managedDir, "OpenRGB.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(managedExe) && File.Exists(managedExe))
                {
                    return managedExe;
                }
            }
            catch { }
        }

        // 2. Check any currently running OpenRGB process
        try
        {
            foreach (var proc in Process.GetProcessesByName("OpenRGB"))
            {
                try
                {
                    var path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        return path;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        // 3. Check Startup & Start Menu .lnk shortcuts
        foreach (var shortcutRoot in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        })
        {
            if (string.IsNullOrWhiteSpace(shortcutRoot) || !Directory.Exists(shortcutRoot)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(shortcutRoot, "*OpenRGB*.lnk", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 }))
                {
                    var target = TryResolveShortcutTarget(lnk);
                    if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
                    {
                        return target;
                    }
                }
            }
            catch { }
        }

        // 4. Check common install & portable locations (including Documents, Downloads, Desktop, C:\, D:\, E:\)
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>
        {
            @"C:\Program Files\OpenRGB\OpenRGB.exe",
            @"C:\Program Files (x86)\OpenRGB\OpenRGB.exe",
            @"C:\OpenRGB\OpenRGB.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenRGB", "OpenRGB.exe")
        };

        var searchRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "Downloads"),
            Path.Combine(userProfile, "Desktop"),
            userProfile,
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\",
            @"D:\",
            @"E:\"
        };

        foreach (var root in searchRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*OpenRGB*", new EnumerationOptions { IgnoreInaccessible = true }))
                {
                    candidates.Add(Path.Combine(dir, "OpenRGB.exe"));
                }
            }
            catch { }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            string? target = shortcut.TargetPath as string;
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Automatically downloads and extracts the portable OpenRGB hardware engine into WinState Migrator's
    /// internal engines folder so the user never has to install or open an external app.
    /// </summary>
    public static async Task<(bool Ok, string? ExePath, string Message)> ProvisionManagedEngineAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = FindInstalledOpenRgbExe();
        if (existing is not null)
        {
            return (true, existing, $"Found RGB hardware engine at '{existing}'.");
        }

        var engineDir = GetManagedEngineDirectory();
        Directory.CreateDirectory(engineDir);
        var zipPath = Path.Combine(engineDir, "openrgb_win64.zip");

        var downloadUrls = new List<string>
        {
            "https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.1/OpenRGB_1.1_Windows_64_8e16de2.zip",
            "https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.0/OpenRGB_1.0_Windows_64_81bbe18.zip"
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.3");

        // Dynamic fallback: scrape openrgb.org/releases.html in case future versions move URLs
        try
        {
            var html = await http.GetStringAsync("https://openrgb.org/releases.html", cancellationToken);
            foreach (Match m in Regex.Matches(html, @"https?://[^""'\s>]+Windows_64[^""'\s>]+\.zip", RegexOptions.IgnoreCase))
            {
                if (!downloadUrls.Contains(m.Value, StringComparer.OrdinalIgnoreCase))
                {
                    downloadUrls.Insert(0, m.Value);
                    break;
                }
            }
        }
        catch { }

        Exception? lastError = null;
        foreach (var url in downloadUrls)
        {
            try
            {
                progress?.Report("Downloading built-in RGB 1.1 hardware engine (one-time ~21 MB setup)...");
                LiveTerminalBus.Command($"GET {url}");
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                await using (var src = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await src.CopyToAsync(dst, cancellationToken);
                }

                progress?.Report("Extracting RGB hardware engine...");
                LiveTerminalBus.Info($"Extracting OpenRGB 1.1 engine to '{engineDir}'...");
                ZipFile.ExtractToDirectory(zipPath, engineDir, overwriteFiles: true);
                try { File.Delete(zipPath); } catch { }

                var extracted = FindInstalledOpenRgbExe();
                if (extracted is not null)
                {
                    LiveTerminalBus.Success($"Provisioned RGB hardware engine at '{extracted}'.");
                    return (true, extracted, "Built-in RGB 1.1 hardware engine provisioned and ready.");
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        return (false, null, $"Could not auto-download RGB engine: {lastError?.Message ?? "network unavailable"}.");
    }

    /// <summary>
    /// Ensures the WHQL-signed PawnIO SMBus driver is installed when elevated so OpenRGB 1.1 can control
    /// SMBus/I2C GPUs (e.g. Sapphire RX 9070 XT), DDR4/DDR5 RAM, and motherboard SMBus controllers.
    /// </summary>
    public static async Task EnsurePawnIoSmbusDriverAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(@"C:\Program Files\PawnIO"))
        {
            return;
        }

        var isElevated = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            isElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        if (!isElevated)
        {
            return;
        }

        try
        {
            progress?.Report("Installing signed PawnIO SMBus driver for GPU & RAM RGB support...");
            var psi = new ProcessStartInfo("winget.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("install");
            psi.ArgumentList.Add("--id");
            psi.ArgumentList.Add("namazso.PawnIO");
            psi.ArgumentList.Add("--silent");
            psi.ArgumentList.Add("--accept-package-agreements");
            psi.ArgumentList.Add("--accept-source-agreements");

            using var p = Process.Start(psi);
            if (p is not null)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                await p.WaitForExitAsync(timeoutCts.Token);
            }
        }
        catch { }
    }

    public static bool TryStartOpenRgbServerHeadless(out string message, bool restartIfRunningWithoutServer = true)
    {
        var exe = FindInstalledOpenRgbExe();
        if (exe is null)
        {
            message = "RGB hardware engine not found locally.";
            return false;
        }

        try
        {
            if (restartIfRunningWithoutServer)
            {
                foreach (var proc in Process.GetProcessesByName("OpenRGB"))
                {
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
            };
            psi.ArgumentList.Add("--server");
            psi.ArgumentList.Add("--noautoconnect");
            LiveTerminalBus.Command($"\"{exe}\" --server --noautoconnect");
            Process.Start(psi);
            message = $"Started integrated RGB hardware engine ({Path.GetFileName(Path.GetDirectoryName(exe))}).";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to start RGB engine: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// All-in-one integrated connect: tries connecting immediately; if not listening, auto-discovers or
    /// auto-provisions the headless RGB 1.1 engine + PawnIO SMBus driver, starts it silently, and connects.
    /// </summary>
    public async Task<(bool Ok, string Message)> EnsureConnectedAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (TryConnect(out _))
        {
            return (true, "Connected to RGB hardware engine.");
        }

        progress?.Report("Initializing integrated RGB hardware engine...");
        var (provOk, _, provMsg) = await ProvisionManagedEngineAsync(progress, cancellationToken);
        if (!provOk)
        {
            return (false, provMsg);
        }

        await EnsurePawnIoSmbusDriverAsync(progress, cancellationToken);

        progress?.Report("Starting background RGB hardware service...");
        if (!TryStartOpenRgbServerHeadless(out var startMsg, restartIfRunningWithoutServer: true))
        {
            return (false, startMsg);
        }

        // Poll up to 15 seconds while OpenRGB 1.1 enumerates motherboard IT5702, GPU I2C, RAM & USB RGB devices
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(500, cancellationToken);
            progress?.Report($"Scanning motherboard, GPU, RAM & peripheral RGB ({attempt}/30)...");
            if (TryConnect(out _))
            {
                return (true, "Connected to integrated RGB hardware engine.");
            }
        }

        return (false, "RGB hardware engine started, but is still scanning buses. Click 'Scan & Connect RGB' once more.");
    }

    public static async Task<bool> TryInstallOpenRgbViaWingetAsync(CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add("CalcProgrammer1.OpenRGB");
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");

        using var p = Process.Start(psi);
        if (p is null) return false;
        await p.WaitForExitAsync(cancellationToken);
        return p.ExitCode == 0;
    }

    public static bool TryParseHexColor(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6) return false;

        return byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out r) &&
               byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out g) &&
               byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static (byte R, byte G, byte B) HsvToRgb(double hueDegrees, double saturation, double value)
    {
        var h = ((hueDegrees % 360) + 360) % 360;
        var c = value * saturation;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = value - c;

        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp(Math.Round((r1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255), 0, 255));
    }

    private static int FindBestSoftwareControlMode(Device dev)
    {
        for (var i = 0; i < dev.Modes.Length; i++)
        {
            if (dev.Modes[i].Name.Equals("Direct", StringComparison.OrdinalIgnoreCase))
                return i;
        }
        for (var i = 0; i < dev.Modes.Length; i++)
        {
            if (dev.Modes[i].Name.Equals("Static", StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return dev.Modes.Length > 0 ? 0 : -1;
    }

    public void Dispose()
    {
        Disconnect();
    }
}
