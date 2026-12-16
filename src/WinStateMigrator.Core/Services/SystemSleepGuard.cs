using System.Runtime.InteropServices;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Reference-counted Win32 SetThreadExecutionState guard that prevents Windows idle sleep / Modern Standby
/// while long-running operations (Backup, Restore, Combine, SHA-256 Verify, Firmware Flash) are active,
/// and automatically restores normal power management when the last active scope disposes.
/// </summary>
public static class SystemSleepGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private static readonly object SyncLock = new();
    private static int _activeCount;

    public static bool IsActive
    {
        get
        {
            lock (SyncLock)
            {
                return _activeCount > 0;
            }
        }
    }

    public static IDisposable Acquire()
    {
        lock (SyncLock)
        {
            _activeCount++;
            if (_activeCount == 1 && OperatingSystem.IsWindows())
            {
                try
                {
                    SetThreadExecutionState(EsContinuous | EsSystemRequired);
                }
                catch
                {
                    // Best-effort power guard
                }
            }
        }

        return new ReleaseToken();
    }

    private static void Release()
    {
        lock (SyncLock)
        {
            if (_activeCount <= 0)
            {
                _activeCount = 0;
                return;
            }

            _activeCount--;
            if (_activeCount == 0 && OperatingSystem.IsWindows())
            {
                try
                {
                    SetThreadExecutionState(EsContinuous);
                }
                catch
                {
                    // Best-effort power restore
                }
            }
        }
    }

    private sealed class ReleaseToken : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Release();
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
