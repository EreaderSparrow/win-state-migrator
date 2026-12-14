using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WaomInstaller;

public static class Program
{
    private const string UninstallRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WAOM";
    private const string AppDisplayName = "WAOM — Windows All-In-One Maintenance";
    private const string AppVersion = "2.3.1";
    private const string StartupTaskName = "WinStateMigrator_AutoStart";

    [STAThread]
    public static int Main(string[] args)
    {
        bool isSilent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/S", StringComparison.OrdinalIgnoreCase));
        bool isUninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));

        if (isUninstall)
        {
            return RunUninstall(isSilent);
        }

        if (isSilent)
        {
            var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WAOM");
            var (ok, err) = PerformInstall(defaultDir, desktopShortcut: true, startMenuShortcut: true, launchAtStartup: false);
            if (!ok) Console.Error.WriteLine(err);
            return ok ? 0 : 1;
        }

        var app = new Application();
        var win = new InstallerWindow();
        app.Run(win);
        return win.InstallSucceeded ? 0 : 0;
    }

    internal static (bool Ok, string Message) PerformInstall(
        string installDir,
        bool desktopShortcut,
        bool startMenuShortcut,
        bool launchAtStartup,
        IProgress<string>? status = null)
    {
        try
        {
            using var payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("WAOM.EmbeddedPayload.gz");
            if (payloadStream is null)
            {
                return (false, "Embedded WAOM payload stream was not found in this installer build.");
            }

            // Close any running WAOM / WinStateMigrator instance gracefully before replacing binary
            status?.Report("Stopping any running WAOM background instances...");
            foreach (var procName in new[] { "WAOM", "WinStateMigrator" })
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (p.Id != Environment.ProcessId)
                        {
                            p.Kill();
                            p.WaitForExit(3000);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }

            Directory.CreateDirectory(installDir);
            var targetExe = Path.Combine(installDir, "WAOM.exe");
            var uninstallerExe = Path.Combine(installDir, "Uninstall-WAOM.exe");

            status?.Report($"Extracting WAOM.exe to {installDir}...");
            using (var gz = new GZipStream(payloadStream, CompressionMode.Decompress))
            using (var outFs = new FileStream(targetExe, FileMode.Create, FileAccess.Write, FileShare.None, 131072))
            {
                gz.CopyTo(outFs);
            }

            var selfPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfPath) && File.Exists(selfPath) &&
                !string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfPath, uninstallerExe, overwrite: true);
            }

            if (desktopShortcut)
            {
                status?.Report("Creating Desktop shortcut...");
                var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "WAOM.lnk");
                TryCreateShortcut(desktopLnk, targetExe, installDir, AppDisplayName);
            }

            if (startMenuShortcut)
            {
                status?.Report("Creating Start Menu shortcut...");
                var startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "WAOM");
                Directory.CreateDirectory(startMenuDir);
                TryCreateShortcut(Path.Combine(startMenuDir, "WAOM — Windows All-In-One Maintenance.lnk"), targetExe, installDir, AppDisplayName);
                TryCreateShortcut(Path.Combine(startMenuDir, "Uninstall WAOM.lnk"), uninstallerExe, installDir, "Uninstall WAOM", "--uninstall");
            }

            if (launchAtStartup)
            {
                status?.Report("Registering Windows Logon Task...");
                RunSchtasks($"/Create /TN \"{StartupTaskName}\" /TR \"\\\"{targetExe}\\\" --autostart\" /SC ONLOGON /RL HIGHEST /F");
            }

            status?.Report("Registering in Windows Installed Apps...");
            var sizeKb = (int)(new FileInfo(targetExe).Length / 1024);
            using (var key = Registry.LocalMachine.CreateSubKey(UninstallRegKey, writable: true))
            {
                key.SetValue("DisplayName", AppDisplayName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", "WAOM Open-Source");
                key.SetValue("InstallLocation", installDir);
                key.SetValue("DisplayIcon", targetExe);
                key.SetValue("UninstallString", $"\"{uninstallerExe}\" --uninstall");
                key.SetValue("QuietUninstallString", $"\"{uninstallerExe}\" --uninstall --silent");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
            }

            status?.Report("Installation complete!");
            return (true, targetExe);
        }
        catch (Exception ex)
        {
            return (false, $"Installation failed: {ex.Message}");
        }
    }

    private static int RunUninstall(bool silent)
    {
        if (!silent)
        {
            var res = MessageBox.Show(
                "Uninstall WAOM (Windows All-In-One Maintenance) from this PC?\n\n(Your personal backups and saved profiles in AppData will be kept safe.)",
                "Uninstall WAOM",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return 0;
        }

        try
        {
            string? installDir = null;
            using (var key = Registry.LocalMachine.OpenSubKey(UninstallRegKey, writable: false))
            {
                installDir = key?.GetValue("InstallLocation")?.ToString();
            }
            installDir ??= AppContext.BaseDirectory;

            foreach (var procName in new[] { "WAOM", "WinStateMigrator" })
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try { if (p.Id != Environment.ProcessId) { p.Kill(); p.WaitForExit(3000); } }
                    catch { }
                    finally { p.Dispose(); }
                }
            }

            RunSchtasks($"/Delete /TN \"{StartupTaskName}\" /F");
            RunSchtasks("/Delete /TN \"WinStateMigrator_DisplayLayout\" /F");

            try
            {
                var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "WAOM.lnk");
                if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

                var startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "WAOM");
                if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, recursive: true);
            }
            catch { }

            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); } catch { }

            CleanupWaomOwnedApoEngineIfPresent(installDir);

            var targetExe = Path.Combine(installDir, "WAOM.exe");
            try { if (File.Exists(targetExe)) File.Delete(targetExe); } catch { }

            // Schedule self-deletion of uninstaller & folder after exit
            var pid = Environment.ProcessId;
            var escapedDir = installDir.Replace("'", "''");
            var cmd = $"Wait-Process -Id {pid} -Timeout 10 -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 400; Remove-Item -LiteralPath '{escapedDir}' -Recurse -Force -ErrorAction SilentlyContinue";
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -WindowStyle Hidden -Command \"{cmd}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (!silent)
            {
                MessageBox.Show("WAOM has been uninstalled cleanly.", "Uninstall Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (!silent) MessageBox.Show($"Uninstall error: {ex.Message}", "WAOM Uninstaller", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static void CleanupWaomOwnedApoEngineIfPresent(string installDir)
    {
        const string preClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
        const string postClsid = "{EC1CC9CE-FAED-4822-828A-82A81A6D79}";
        const string actualPostClsid = "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}";

        try
        {
            string? regDll = null;
            using (var inproc = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{preClsid}\InprocServer32", writable: false))
            {
                regDll = inproc?.GetValue(null)?.ToString();
            }

            var fullInstallDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            bool ownedByWaom = !string.IsNullOrWhiteSpace(regDll) &&
                               Path.GetFullPath(regDll).StartsWith(fullInstallDir, StringComparison.OrdinalIgnoreCase);
            if (!ownedByWaom)
            {
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\WAOM", throwOnMissingSubKey: false); } catch { }
                return;
            }

            EnableTakeOwnershipPrivileges();
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            foreach (var flow in new[] { "Render", "Capture" })
            {
                var flowRoot = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}";
                using var rootKey = Registry.LocalMachine.OpenSubKey(flowRoot, writable: false);
                if (rootKey is null) continue;

                foreach (var guid in rootKey.GetSubKeyNames())
                {
                    using var childKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\EqualizerAPO\Child APOs\{guid}", writable: false);
                    var fxPath = $@"{flowRoot}\{guid}\FxProperties";

                    try
                    {
                        using (var ownerKey = Registry.LocalMachine.OpenSubKey(fxPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
                        {
                            if (ownerKey is not null)
                            {
                                var sec = new RegistrySecurity();
                                sec.SetOwner(admins);
                                ownerKey.SetAccessControl(sec);
                            }
                        }
                        using (var permKey = Registry.LocalMachine.OpenSubKey(fxPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
                        {
                            if (permKey is not null)
                            {
                                var sec = permKey.GetAccessControl();
                                sec.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                                permKey.SetAccessControl(sec);
                            }
                        }
                        using var fxWrite = Registry.LocalMachine.OpenSubKey(fxPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.FullControl);
                        if (fxWrite is null) continue;

                        if (childKey is not null)
                        {
                            foreach (var prop in new[] {
                                "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1",
                                "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},2",
                                "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5",
                                "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6",
                                "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7" })
                            {
                                var saved = childKey.GetValue(prop)?.ToString();
                                if (string.IsNullOrWhiteSpace(saved) || saved == "!VALUE")
                                {
                                    try { fxWrite.DeleteValue(prop, throwOnMissingValue: false); } catch { }
                                }
                                else
                                {
                                    fxWrite.SetValue(prop, saved, RegistryValueKind.String);
                                }
                            }
                        }

                        foreach (var vn in fxWrite.GetValueNames().ToList())
                        {
                            if (fxWrite.GetValue(vn)?.ToString() is string sv &&
                                (sv.Equals(preClsid, StringComparison.OrdinalIgnoreCase) ||
                                 sv.Equals(postClsid, StringComparison.OrdinalIgnoreCase) ||
                                 sv.Equals(actualPostClsid, StringComparison.OrdinalIgnoreCase)))
                            {
                                try { fxWrite.DeleteValue(vn, throwOnMissingValue: false); } catch { }
                            }
                        }
                    }
                    catch { }
                }
            }

            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\CLSID\{preClsid}", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\CLSID\{actualPostClsid}", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{preClsid}", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{actualPostClsid}", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\EqualizerAPO", throwOnMissingSubKey: false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\WAOM", throwOnMissingSubKey: false); } catch { }

            using var p = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Restart-Service -Name Audiosrv -Force -ErrorAction SilentlyContinue\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(8000);
        }
        catch { }
    }

    private static void EnableTakeOwnershipPrivileges()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028, out var hToken)) return;
        try
        {
            foreach (var priv in new[] { "SeTakeOwnershipPrivilege", "SeRestorePrivilege" })
            {
                if (LookupPrivilegeValue(null, priv, out var luid))
                {
                    var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x00000002 };
                    AdjustTokenPrivileges(hToken, false, ref tp, 0, nint.Zero, nint.Zero);
                }
            }
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out nint TokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, nint PreviousState, nint ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    private static void RunSchtasks(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p is not null)
            {
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                p.WaitForExit(4000);
                Task.WaitAll([o, e], 1000);
            }
        }
        catch { }
    }

    private static void TryCreateShortcut(string lnkPath, string targetPath, string workingDir, string description, string arguments = "")
    {
        try
        {
            var linkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (linkType is null) return;
            var obj = Activator.CreateInstance(linkType);
            if (obj is not IShellLinkW link) return;

            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDir);
            link.SetDescription(description);
            if (!string.IsNullOrWhiteSpace(arguments)) link.SetArguments(arguments);
            link.SetIconLocation(targetPath, 0);

            if (link is IPersistFile file)
            {
                file.Save(lnkPath, true);
            }
        }
        catch { }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, int fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(nint hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

internal sealed class InstallerWindow : Window
{
    private readonly TextBox _dirBox;
    private readonly CheckBox _desktopChk;
    private readonly CheckBox _startMenuChk;
    private readonly CheckBox _startupChk;
    private readonly CheckBox _launchNowChk;
    private readonly TextBlock _statusText;
    private readonly ProgressBar _progress;
    private readonly Button _installBtn;

    public bool InstallSucceeded { get; private set; }

    public InstallerWindow()
    {
        Title = "WAOM v2.1 Setup — Windows All-In-One Maintenance";
        Width = 540;
        Height = 430;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x15, 0x1C));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new TextBlock
        {
            Text = "WAOM — Windows All-In-One Maintenance",
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White
        });
        header.Children.Add(new TextBlock
        {
            Text = "v2.1.0 • Self-Contained EQ & Local AI Voice • Universal RGB & AIO LCD Studio • File Manager • System Maintenance",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD)),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(header);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x21, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x3A, 0x4B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14)
        };

        var cardStack = new StackPanel();
        cardStack.Children.Add(new TextBlock
        {
            Text = "Installation Folder",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            Margin = new Thickness(0, 0, 0, 5)
        });

        var dirDock = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var browseBtn = new Button
        {
            Content = "Browse...",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x36)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63))
        };
        DockPanel.SetDock(browseBtn, Dock.Right);
        _dirBox = new TextBox
        {
            Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WAOM"),
            Padding = new Thickness(8, 5, 8, 5),
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x22)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x3A, 0x4B))
        };
        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Choose WAOM Installation Folder" };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                _dirBox.Text = Path.Combine(dlg.FolderName, "WAOM");
            }
        };
        dirDock.Children.Add(browseBtn);
        dirDock.Children.Add(_dirBox);
        cardStack.Children.Add(dirDock);

        _desktopChk = CreateCheck("Create Desktop shortcut", true);
        _startMenuChk = CreateCheck("Create Start Menu shortcuts & Uninstaller", true);
        _startupChk = CreateCheck("Start WAOM silently with Windows (for Startup RGB & AIO LCD profiles)", false);
        _launchNowChk = CreateCheck("Launch WAOM when setup finishes", true);

        cardStack.Children.Add(_desktopChk);
        cardStack.Children.Add(_startMenuChk);
        cardStack.Children.Add(_startupChk);
        cardStack.Children.Add(_launchNowChk);

        card.Child = cardStack;
        root.Children.Add(card);

        _statusText = new TextBlock
        {
            Text = "Ready to install offline — zero additional downloads required.",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            Margin = new Thickness(0, 14, 0, 6)
        };
        root.Children.Add(_statusText);

        _progress = new ProgressBar
        {
            Height = 8,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x21, 0x2A)),
            Foreground = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
            Margin = new Thickness(0, 0, 0, 16)
        };
        root.Children.Add(_progress);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 10, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x36)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63))
        };
        cancelBtn.Click += (_, _) => Close();

        _installBtn = new Button
        {
            Content = "Install WAOM",
            Padding = new Thickness(22, 8, 22, 8),
            FontWeight = FontWeights.Bold,
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA))
        };
        _installBtn.Click += async (_, _) => await RunInstallClickedAsync();

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(_installBtn);
        root.Children.Add(btnRow);

        Content = root;
    }

    private static CheckBox CreateCheck(string label, bool isChecked) =>
        new()
        {
            Content = label,
            IsChecked = isChecked,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
            Margin = new Thickness(0, 0, 0, 8)
        };

    private async Task RunInstallClickedAsync()
    {
        var dir = _dirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir)) return;

        _installBtn.IsEnabled = false;
        _progress.IsIndeterminate = true;

        var desktop = _desktopChk.IsChecked == true;
        var startMenu = _startMenuChk.IsChecked == true;
        var startup = _startupChk.IsChecked == true;
        var launchNow = _launchNowChk.IsChecked == true;

        var reporter = new Progress<string>(msg => _statusText.Text = msg);
        var (ok, resultOrErr) = await Task.Run(() => Program.PerformInstall(dir, desktop, startMenu, startup, reporter));

        _progress.IsIndeterminate = false;
        _progress.Value = ok ? 100 : 0;

        if (!ok)
        {
            _statusText.Text = resultOrErr;
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            _installBtn.IsEnabled = true;
            MessageBox.Show(this, resultOrErr, "WAOM Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        InstallSucceeded = true;
        _statusText.Text = "WAOM v2.1 installed successfully!";
        _statusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));

        if (launchNow && File.Exists(resultOrErr))
        {
            try
            {
                Process.Start(new ProcessStartInfo(resultOrErr) { UseShellExecute = true, WorkingDirectory = dir });
            }
            catch { }
        }

        await Task.Delay(350);
        Close();
    }
}
