using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinStateMigrator.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\WAOM_SingleInstance_Mutex";
    private Mutex? _singleInstanceMutex;

    public static bool IsExplicitShutdownRequested { get; private set; }
    internal static bool SuppressAutoStartupForTests { get; set; }

    public static void RequestExplicitApplicationShutdown(int exitCode = 0)
    {
        if (Current?.MainWindow is MainWindow mainWindow && !mainWindow.TryConfirmExplicitExit())
        {
            // User chose "No" on active-operation confirmation — keep WAOM running!
            return;
        }

        IsExplicitShutdownRequested = true;
        Current?.Shutdown(exitCode);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (SuppressAutoStartupForTests)
        {
            base.OnStartup(e);
            return;
        }

        SessionEnding += (_, _) => IsExplicitShutdownRequested = true;

        // Global crash logging across UI Dispatcher, background threads, and unobserved Tasks
        DispatcherUnhandledException += (_, args) =>
        {
            var logPath = WriteCrashLog("DispatcherUnhandledException", args.Exception);
            if (MainWindow is null || !MainWindow.IsLoaded)
            {
                try
                {
                    MessageBox.Show(
                        $"WAOM hit an unexpected startup error:\n\n{args.Exception.GetBaseException().Message}\n\nCrash log saved to:\n{logPath}",
                        "WAOM Startup Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch { }
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                WriteCrashLog("AppDomainUnhandledException", ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);

#if WAOM_DEV_DIAGNOSTICS
        // Dev-only headless live QA suite runner: runs all 7 automated QA suites & writes full diagnostic log
        if (e.Args.Any(a => a.Equals("--run-qa-suite", StringComparison.OrdinalIgnoreCase)))
        {
            var exitCode = 0;
            try
            {
                var engine = new Core.Services.DevQaDiagnosticsEngine();
                var results = new List<Core.Services.QaSuiteResult>();
                foreach (var suite in Core.Services.DevQaDiagnosticsEngine.AllSuites)
                {
                    var res = await engine.RunSuiteAsync(suite.Id);
                    results.Add(res);
                    if (res.Status != Core.Services.QaSuiteStatus.Passed) exitCode = 1;
                }
                var logPath = Core.Services.DevQaDiagnosticsEngine.SaveDiagnosticReportLog(results, engine.CumulativeBytesWritten);
                var latestPath = Path.Combine(Core.Services.AppSettingsService.GetAppDataRoot(), "logs", "waom_qa_diagnostics_latest.log");
                File.Copy(logPath, latestPath, overwrite: true);
                engine.CleanSandbox();
            }
            catch (Exception ex)
            {
                WriteCrashLog("DevQaSuiteRunner", ex);
                exitCode = 1;
            }
            finally
            {
                Shutdown(exitCode);
            }
            return;
        }
#endif

        // Silent Windows Startup mode: apply matching multi-monitor display layout and exit
        if (e.Args.Any(a => a.Equals("--apply-display-layout", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                await Task.Delay(3000); // Wait for Explorer desktop & monitors to finish initializing
                var monitors = Core.Services.DisplayLayoutService.GetConnectedMonitors();
                var profiles = Core.Services.DisplayLayoutService.LoadProfiles();
                var settings = Core.Services.DisplayLayoutService.LoadSettings();
                var match = Core.Services.DisplayLayoutService.FindBestMatchingProfile(profiles, monitors, settings);
                if (match is not null)
                {
                    Core.Services.DisplayLayoutService.ApplyProfile(match, monitors, settings);
                }
            }
            catch
            {
                // Silent background startup should never pop up an error box
            }
            finally
            {
                Shutdown(0);
            }
            return;
        }

        var idx = Array.FindIndex(e.Args, a => a.Equals("--self-test-render", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < e.Args.Length)
        {
            var backupPng = e.Args[idx + 1];
            var restorePng = idx + 2 < e.Args.Length ? e.Args[idx + 2] : null;

            try
            {
                var window = new MainWindow();
                MainWindow = window;
                window.Show();

                if (window.DataContext is ViewModels.MainViewModel vm)
                {
                    await vm.Backup.ScanSystemAsync();
                }

                window.UpdateLayout();
                await Task.Delay(250);
                window.UpdateLayout();
                await SaveWindowPngAsync(window, backupPng);

                if (!string.IsNullOrWhiteSpace(restorePng))
                {
                    if (window.DataContext is ViewModels.MainViewModel restoreVm)
                    {
                        restoreVm.IsCategoryRestoreMode = true;
                    }
                    window.UpdateLayout();
                    await Task.Delay(200);
                    window.UpdateLayout();
                    await SaveWindowPngAsync(window, restorePng);
                }

                IsExplicitShutdownRequested = true;
                window.Close();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(backupPng + ".err.txt", ex.ToString());
                Shutdown(2);
            }

            return;
        }

        var isAutoStart = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        var isExplicitHeadless = e.Args.Any(a => a.Equals("--headless-hardware", StringComparison.OrdinalIgnoreCase));

        // Process-lifetime Mutex prevents duplicate WAOM instances racing on settings.json, HID/RGB handles, or updates.
        var createdNew = false;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            // Signal any running WAOM studio/headless tray instance to come to foreground, then exit cleanly.
            if (!isAutoStart && !isExplicitHeadless)
            {
                Infrastructure.HeadlessHardwareTrayHost.TrySignalRunningHeadlessInstance();
            }
            Shutdown(0);
            return;
        }

        // If a headless WAOM tray host is already running in the background and the user clicks WAOM.exe,
        // signal it to release hardware handles and open the full WAOM Studio window cleanly.
        if (!isAutoStart && !isExplicitHeadless && Infrastructure.HeadlessHardwareTrayHost.TrySignalRunningHeadlessInstance())
        {
            Shutdown(0);
            return;
        }

        var appSettings = Core.Services.AppSettingsService.Load();

        if (isExplicitHeadless || (isAutoStart && appSettings.RunHeadlessTrayOnStartup))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var headlessHost = new Infrastructure.HeadlessHardwareTrayHost(() =>
            {
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                LaunchFullMainWindow(isAutoStart: false, startMinimized: false);
            });

            var keepResident = await headlessHost.StartAsync(appSettings);
            if (!keepResident)
            {
                headlessHost.Dispose();
                Shutdown(0);
            }
            return;
        }

        LaunchFullMainWindow(isAutoStart, appSettings.StartMinimizedOnBoot);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch { }
        try
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }
        catch { }
        base.OnExit(e);
    }

    private static string WriteCrashLog(string source, Exception ex)
    {
        try
        {
            var logsDir = Path.Combine(Core.Services.AppSettingsService.GetAppDataRoot(), "logs");
            Directory.CreateDirectory(logsDir);
            var timestamped = Path.Combine(logsDir, $"crash_{DateTimeOffset.Now:yyyyMMdd_HHmmss}_{source}.log");
            var body = $"# WAOM Crash Report ({source}) — {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{ex}";
            File.WriteAllText(timestamped, body);

            // Also update legacy %TEMP%\WinStateMigrator_crash.log pointer for convenience
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "WinStateMigrator_crash.log"), body);
            return timestamped;
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "WinStateMigrator_crash.log");
        }
    }

    private void LaunchFullMainWindow(bool isAutoStart, bool startMinimized)
    {
        var mainWindow = new MainWindow();
        if (isAutoStart && startMinimized)
        {
            mainWindow.WindowState = WindowState.Minimized;
        }

        MainWindow = mainWindow;
        mainWindow.Show();

        if (mainWindow.DataContext is ViewModels.MainViewModel mainVm)
        {
            _ = mainVm.RunPostLaunchTasksAsync(isAutoStart);
        }
    }

    private static async Task SaveWindowPngAsync(Window window, string outputPath)
    {
        var width = (int)Math.Max(window.ActualWidth, 1280);
        var height = (int)Math.Max(window.ActualHeight, 840);

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(window);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        await using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }
}
