using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinStateMigrator.App;

public partial class App : Application
{
    public static bool IsExplicitShutdownRequested { get; private set; }

    public static void RequestExplicitApplicationShutdown(int exitCode = 0)
    {
        IsExplicitShutdownRequested = true;
        Current?.Shutdown(exitCode);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        SessionEnding += (_, _) => IsExplicitShutdownRequested = true;

        DispatcherUnhandledException += (_, args) =>
        {
            var logPath = Path.Combine(Path.GetTempPath(), "WinStateMigrator_crash.log");
            File.WriteAllText(logPath, args.Exception.ToString());
        };

        base.OnStartup(e);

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
