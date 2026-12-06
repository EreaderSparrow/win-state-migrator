using System.Text;
using System.Text.Json;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public static class AppSettingsService
{
    private static readonly object SyncLock = new();
    private static AppSettings? _cached;

    public static event Action<AppSettings>? SettingsChanged;

    public static string GetAppDataRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "WinStateMigrator");
    }

    public static string GetSettingsFilePath() => Path.Combine(GetAppDataRoot(), "settings.json");

    public static AppSettings Load(string? customPath = null)
    {
        lock (SyncLock)
        {
            if (customPath is null && _cached is not null)
            {
                return _cached;
            }

            var path = string.IsNullOrWhiteSpace(customPath) ? GetSettingsFilePath() : customPath;
            if (!File.Exists(path))
            {
                var defaults = new AppSettings();
                if (customPath is null) _cached = defaults;
                return defaults;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, BackupManifest.JsonOptions) ?? new AppSettings();
                if (customPath is null) _cached = loaded;
                return loaded;
            }
            catch
            {
                var defaults = new AppSettings();
                if (customPath is null) _cached = defaults;
                return defaults;
            }
        }
    }

    public static void Save(AppSettings settings, string? customPath = null)
    {
        AppSettings snapshot;
        lock (SyncLock)
        {
            var path = string.IsNullOrWhiteSpace(customPath) ? GetSettingsFilePath() : customPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, BackupManifest.JsonOptions), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);

            if (customPath is null)
            {
                _cached = settings;
            }
            snapshot = settings;
        }

        if (customPath is null)
        {
            SettingsChanged?.Invoke(snapshot);
        }
    }
}
