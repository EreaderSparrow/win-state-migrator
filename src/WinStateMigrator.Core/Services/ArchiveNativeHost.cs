using System.Runtime.InteropServices;
using System.Text;
using SharpSevenZip;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Locates and initializes the bundled LGPL 7-Zip native engine (7z.dll) across single-file
/// published WAOM.exe (.NET NATIVE_DLL_SEARCH_DIRECTORIES self-extract directory), dev/test builds,
/// and optional user override paths (100% self-sufficient, zero external 7-Zip install required).
/// </summary>
public static class ArchiveNativeHost
{
    private static readonly object InitLock = new();
    private static bool _initialized;
    private static string? _resolvedLibraryPath;

    public static bool EnsureInitialized(out string? libraryPath, out string? error)
    {
        lock (InitLock)
        {
            if (_initialized && !string.IsNullOrWhiteSpace(_resolvedLibraryPath) && File.Exists(_resolvedLibraryPath))
            {
                libraryPath = _resolvedLibraryPath;
                error = null;
                return true;
            }

            var candidate = ResolveSevenZipDllPath();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                libraryPath = null;
                error = "Bundled 7z.dll native archive engine could not be found.";
                return false;
            }

            try
            {
                SharpSevenZipBase.SetLibraryPath(candidate);
                _resolvedLibraryPath = candidate;
                _initialized = true;
                libraryPath = candidate;
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                libraryPath = null;
                error = $"Failed to initialize 7z.dll at '{candidate}': {ex.Message}";
                return false;
            }
        }
    }

    public static string? ResolveSevenZipDllPath(string? nativeSearchDirsOverride = null)
    {
        var baseDir = AppContext.BaseDirectory;
        var userOverride = Path.Combine(AppSettingsService.GetAppDataRoot(), "native", "7z.dll");

        var candidates = new List<string>
        {
            userOverride,
            Path.Combine(baseDir, "7z.dll"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "7z.dll"),
            Path.Combine(baseDir, "x64", "7z.dll")
        };

        // Critical for PublishSingleFile=true + IncludeNativeLibrariesForSelfExtract=true:
        // .NET extracts bundled native DLLs (including 7z.dll) into NATIVE_DLL_SEARCH_DIRECTORIES (%TEMP%\.net\WAOM\<bundle>\)
        var nativeDirs = nativeSearchDirsOverride
            ?? (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string);
        if (!string.IsNullOrWhiteSpace(nativeDirs))
        {
            foreach (var dir in nativeDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "7z.dll"));
                candidates.Add(Path.Combine(dir, "runtimes", "win-x64", "native", "7z.dll"));
            }
        }

        // NativeLibrary loader probe (resolves from .NET single-file bundle before falling back to system Program Files)
        var loadedPath = TryResolveViaNativeLibraryLoader();
        if (!string.IsNullOrWhiteSpace(loadedPath))
        {
            candidates.Add(loadedPath);
        }

        // Last-resort system fallback if ever stripped
        candidates.Add(@"C:\Program Files\7-Zip\7z.dll");

        foreach (var path in candidates)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    return Path.GetFullPath(path);
                }
            }
            catch { }
        }

        return null;
    }

    private static string? TryResolveViaNativeLibraryLoader()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (NativeLibrary.TryLoad("7z.dll", typeof(ArchiveNativeHost).Assembly, DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.AssemblyDirectory, out var handle) &&
                handle != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                var len = GetModuleFileNameW(handle, sb, sb.Capacity);
                if (len > 0)
                {
                    var resolved = sb.ToString(0, len);
                    if (File.Exists(resolved))
                    {
                        return resolved;
                    }
                }
            }
        }
        catch { }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetModuleFileNameW(IntPtr hModule, StringBuilder lpFilename, int nSize);
}
