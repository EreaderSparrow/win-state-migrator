using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record RegistryValueSpec(
    string Hive,
    string SubKeyPath,
    string ValueName);

public sealed record CapturedRegistryValue(
    string Hive,
    string SubKeyPath,
    string ValueName,
    bool KeyExisted,
    bool ValueExisted,
    string? ValueKind,
    string? SerializedData);

public sealed record TweakUndoSnapshot(
    string ModuleName,
    DateTimeOffset CapturedUtc,
    IReadOnlyList<CapturedRegistryValue> Entries);

/// <summary>
/// Captures exact pre-tweak Windows registry state (including whether each key/value previously
/// existed or was absent) into %LOCALAPPDATA%\WinStateMigrator\undo\ before OS/Performance/Debloat
/// tweaks run, and restores the user's exact original values on Revert instead of blindly writing
/// hardcoded defaults.
/// </summary>
public static class TweakUndoSnapshotService
{
    public static string GetUndoDirectory(string? customDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(customDirectory)
            ? Path.Combine(AppSettingsService.GetAppDataRoot(), "undo")
            : customDirectory;
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string? CaptureAndSave(
        string moduleName,
        IEnumerable<RegistryValueSpec> specs,
        string? customDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var captured = new List<CapturedRegistryValue>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in specs)
        {
            var dedup = $"{spec.Hive}|{spec.SubKeyPath}|{spec.ValueName}";
            if (!seen.Add(dedup))
            {
                continue;
            }

            captured.Add(CaptureSingleValue(spec));
        }

        if (captured.Count == 0)
        {
            return null;
        }

        var snapshot = new TweakUndoSnapshot(moduleName, DateTimeOffset.UtcNow, captured);
        var dir = GetUndoDirectory(customDirectory);
        var safeModule = string.Concat(moduleName.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var jsonPath = Path.Combine(dir, $"undo_{safeModule}_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var latestPath = Path.Combine(dir, $"undo_{safeModule}_latest.json");

        var json = JsonSerializer.Serialize(snapshot, BackupManifest.JsonOptions);
        WriteAtomicUtf8(jsonPath, json);
        WriteAtomicUtf8(latestPath, json);
        return jsonPath;
    }

    public static TweakUndoSnapshot? TryLoadLatest(string moduleName, string? customDirectory = null)
    {
        try
        {
            var dir = GetUndoDirectory(customDirectory);
            var safeModule = string.Concat(moduleName.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var latestPath = Path.Combine(dir, $"undo_{safeModule}_latest.json");
            if (!File.Exists(latestPath))
            {
                return null;
            }

            var json = File.ReadAllText(latestPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<TweakUndoSnapshot>(json, BackupManifest.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static (int RestoredCount, int FailedCount) RestoreSnapshot(TweakUndoSnapshot snapshot)
    {
        if (!OperatingSystem.IsWindows() || snapshot.Entries.Count == 0)
        {
            return (0, 0);
        }

        var restored = 0;
        var failed = 0;

        foreach (var entry in snapshot.Entries)
        {
            try
            {
                using var root = OpenHive(entry.Hive);
                if (root is null)
                {
                    failed++;
                    continue;
                }

                if (!entry.ValueExisted)
                {
                    using var key = root.OpenSubKey(entry.SubKeyPath, writable: true);
                    key?.DeleteValue(entry.ValueName, throwOnMissingValue: false);
                    restored++;
                    continue;
                }

                using var targetKey = root.CreateSubKey(entry.SubKeyPath, writable: true);
                if (targetKey is null)
                {
                    failed++;
                    continue;
                }

                var (kind, valueObj) = DeserializeValue(entry.ValueKind ?? "String", entry.SerializedData ?? string.Empty);
                targetKey.SetValue(entry.ValueName, valueObj, kind);
                restored++;
            }
            catch
            {
                failed++;
            }
        }

        return (restored, failed);
    }

    public static CapturedRegistryValue CaptureSingleValue(RegistryValueSpec spec)
    {
        try
        {
            using var root = OpenHive(spec.Hive);
            using var key = root?.OpenSubKey(spec.SubKeyPath, writable: false);
            if (key is null)
            {
                return new CapturedRegistryValue(spec.Hive, spec.SubKeyPath, spec.ValueName, false, false, null, null);
            }

            var raw = key.GetValue(spec.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is null)
            {
                return new CapturedRegistryValue(spec.Hive, spec.SubKeyPath, spec.ValueName, true, false, null, null);
            }

            var kind = key.GetValueKind(spec.ValueName);
            var (kindStr, serialized) = SerializeValue(kind, raw);
            return new CapturedRegistryValue(spec.Hive, spec.SubKeyPath, spec.ValueName, true, true, kindStr, serialized);
        }
        catch
        {
            return new CapturedRegistryValue(spec.Hive, spec.SubKeyPath, spec.ValueName, false, false, null, null);
        }
    }

    private static RegistryKey? OpenHive(string hive) => hive.ToUpperInvariant() switch
    {
        "HKCU" or "HKEY_CURRENT_USER" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        _ => null
    };

    private static (string Kind, string Data) SerializeValue(RegistryValueKind kind, object raw) => kind switch
    {
        RegistryValueKind.DWord => ("DWord", unchecked((uint)Convert.ToInt32(raw, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.QWord => ("QWord", unchecked((ulong)Convert.ToInt64(raw, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.Binary when raw is byte[] b => ("Binary", Convert.ToBase64String(b)),
        RegistryValueKind.ExpandString => ("ExpandString", raw.ToString() ?? string.Empty),
        RegistryValueKind.MultiString when raw is string[] arr => ("MultiString", JsonSerializer.Serialize(arr)),
        _ => ("String", raw.ToString() ?? string.Empty)
    };

    private static (RegistryValueKind Kind, object Value) DeserializeValue(string kindStr, string data) => kindStr switch
    {
        "DWord" => (RegistryValueKind.DWord, unchecked((int)uint.Parse(data, CultureInfo.InvariantCulture))),
        "QWord" => (RegistryValueKind.QWord, unchecked((long)ulong.Parse(data, CultureInfo.InvariantCulture))),
        "Binary" => (RegistryValueKind.Binary, Convert.FromBase64String(data)),
        "ExpandString" => (RegistryValueKind.ExpandString, data),
        "MultiString" => (RegistryValueKind.MultiString, JsonSerializer.Deserialize<string[]>(data) ?? []),
        _ => (RegistryValueKind.String, data)
    };

    private static void WriteAtomicUtf8(string path, string content)
    {
        var tmp = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
