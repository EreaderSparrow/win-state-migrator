using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.Infrastructure;

/// <summary>
/// Manages WAOM's MainWindow system tray icon (when 'Close button (X) minimizes WAOM to system tray' is active)
/// plus the persistent single-instance activation signal (<c>Local\WAOM_OpenStudio_Signal</c>) so clicking WAOM.exe
/// or clicking the tray icon immediately restores &amp; focuses the existing MainWindow.
/// Also handles <c>TaskbarCreated</c> so the tray icon survives <c>explorer.exe</c> restarts automatically.
/// </summary>
public sealed class MainWindowTrayHost : IDisposable
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const int WM_APP_TRAY = 0x8000 + 78;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;

    private readonly Action _onRestoreWindowRequested;
    private readonly Action _onRgbLightsOutRequested;
    private readonly Action _onExitApplicationRequested;
    private readonly uint _wmTaskbarCreated;

    private HwndSource? _messageSink;
    private nint _hIcon;
    private bool _trayVisible;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _registeredSignalWait;
    private bool _disposed;

    public MainWindowTrayHost(
        Action onRestoreWindowRequested,
        Action onRgbLightsOutRequested,
        Action onExitApplicationRequested)
    {
        _onRestoreWindowRequested = onRestoreWindowRequested;
        _onRgbLightsOutRequested = onRgbLightsOutRequested;
        _onExitApplicationRequested = onExitApplicationRequested;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        InitializeSingleInstanceSignal();
    }

    public bool IsTrayIconVisible => _trayVisible;

    public void ShowTrayIcon()
    {
        if (_disposed) return;

        EnsureMessageSinkAndIcon();
        if (_messageSink is null) return;

        if (!_trayVisible)
        {
            AddNotifyIconCore();
        }

        // Promote WAOM.exe out of Windows 11's '^' overflow popup immediately and once more after Explorer settles
        ProWindowsSetupService.PromoteOwnTrayIconInWindows11();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            ProWindowsSetupService.PromoteOwnTrayIconInWindows11();
        });
    }

    public void HideTrayIcon()
    {
        if (!_trayVisible || _messageSink is null) return;

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageSink.Handle,
            uID = 2
        };
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        _trayVisible = false;
    }

    private void InitializeSingleInstanceSignal()
    {
        try
        {
            _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, HeadlessHardwareTrayHost.OpenMainWindowSignalName);
            _registeredSignalWait = ThreadPool.RegisterWaitForSingleObject(
                _openSignal,
                (_, _) => Application.Current?.Dispatcher?.InvokeAsync(_onRestoreWindowRequested),
                null,
                -1,
                executeOnlyOnce: false);
        }
        catch { }
    }

    private void EnsureMessageSinkAndIcon()
    {
        if (_messageSink is not null) return;

        var parameters = new HwndSourceParameters("WAOM_MainWindowTraySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageSink = new HwndSource(parameters);
        _messageSink.AddHook(WndProc);

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            _hIcon = ExtractIconW(nint.Zero, exePath, 0);
        }
    }

    private void AddNotifyIconCore()
    {
        if (_messageSink is null) return;

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageSink.Handle,
            uID = 2,
            uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != nint.Zero ? NIF_ICON : 0),
            uCallbackMessage = WM_APP_TRAY,
            hIcon = _hIcon,
            szTip = "WAOM — Windows All-In-One Maintenance (Click to open, Right-click to exit)"
        };

        _trayVisible = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_wmTaskbarCreated != 0 && (uint)msg == _wmTaskbarCreated && _trayVisible)
        {
            _trayVisible = false;
            AddNotifyIconCore();
            ProWindowsSetupService.PromoteOwnTrayIconInWindows11();
            return nint.Zero;
        }

        if (msg == WM_APP_TRAY)
        {
            int eventId = (int)(lParam & 0xFFFF);
            if (eventId is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                handled = true;
                _onRestoreWindowRequested();
            }
            else if (eventId is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                ShowTrayContextMenu(hwnd);
            }
        }

        return nint.Zero;
    }

    private void ShowTrayContextMenu(nint hwnd)
    {
        nint hMenu = CreatePopupMenu();
        if (hMenu == nint.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, 2001, "Open WAOM");
            AppendMenuW(hMenu, MF_STRING, 2002, "RGB Lights Out");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, 2003, "Exit WAOM");

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, nint.Zero);

            if (cmd == 2001)
            {
                _onRestoreWindowRequested();
            }
            else if (cmd == 2002)
            {
                _onRgbLightsOutRequested();
            }
            else if (cmd == 2003)
            {
                _onExitApplicationRequested();
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        HideTrayIcon();

        try { _registeredSignalWait?.Unregister(null); } catch { }
        try { _openSignal?.Dispose(); } catch { }

        if (_hIcon != nint.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = nint.Zero;
        }

        try { _messageSink?.Dispose(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint ExtractIconW(nint hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);
}
