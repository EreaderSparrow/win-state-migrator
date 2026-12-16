using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Per-user Windows DPAPI-encrypted password cache (native crypt32.dll CryptProtectData /
/// CryptUnprotectData, zero external dependencies) for archives when the user explicitly checks
/// "Remember password for this archive". Never stores plaintext passwords on disk.
/// </summary>
public static class ArchivePasswordStore
{
    private static readonly object StoreLock = new();

    private static string GetStorePath() =>
        Path.Combine(AppSettingsService.GetAppDataRoot(), "archive_passwords.dpapi");

    public static string? TryGetSavedPassword(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath)) return null;
        var key = NormalizeKey(archivePath);
        lock (StoreLock)
        {
            var dict = LoadInternal();
            return dict.TryGetValue(key, out var pw) ? pw : null;
        }
    }

    public static void SavePassword(string archivePath, string password)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrEmpty(password)) return;
        var key = NormalizeKey(archivePath);
        lock (StoreLock)
        {
            var dict = LoadInternal();
            dict[key] = password;
            SaveInternal(dict);
        }
    }

    public static void ForgetPassword(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath)) return;
        var key = NormalizeKey(archivePath);
        lock (StoreLock)
        {
            var dict = LoadInternal();
            if (dict.Remove(key))
            {
                SaveInternal(dict);
            }
        }
    }

    public static void ClearAllSavedPasswords()
    {
        lock (StoreLock)
        {
            try
            {
                var path = GetStorePath();
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    private static string NormalizeKey(string archivePath)
    {
        try { return Path.GetFullPath(archivePath).ToLowerInvariant(); }
        catch { return archivePath.Trim().ToLowerInvariant(); }
    }

    private static Dictionary<string, string> LoadInternal()
    {
        if (!OperatingSystem.IsWindows()) return new(StringComparer.OrdinalIgnoreCase);
        var path = GetStorePath();
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);

        try
        {
            var encrypted = File.ReadAllBytes(path);
            var plain = UnprotectDpapi(encrypted);
            if (plain is null) return new(StringComparer.OrdinalIgnoreCase);
            var json = Encoding.UTF8.GetString(plain);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return parsed is not null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveInternal(Dictionary<string, string> dict)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var path = GetStorePath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(dict);
            var plain = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectDpapi(plain);
            if (encrypted is null) return;
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path, overwrite: true);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? ProtectDpapi(byte[] input)
    {
        var handle = GCHandle.Alloc(input, GCHandleType.Pinned);
        DATA_BLOB outBlob = default;
        try
        {
            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "WAOM Archive Password Cache", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
            {
                return null;
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? UnprotectDpapi(byte[] input)
    {
        var handle = GCHandle.Alloc(input, GCHandleType.Pinned);
        DATA_BLOB outBlob = default;
        try
        {
            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
            {
                return null;
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
