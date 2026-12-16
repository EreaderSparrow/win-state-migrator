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

            // Retry briefly on transient sharing locks before falling back to settings.json.bak
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var json = File.ReadAllText(path, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, BackupManifest.JsonOptions);
                    if (loaded is not null)
                    {
                        if (customPath is null) _cached = loaded;
                        return loaded;
                    }
                    break;
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(40);
                }
                catch
                {
                    break;
                }
            }

            // Try automatic recovery from settings.json.bak before falling back to defaults
            var bakPath = path + ".bak";
            if (File.Exists(bakPath))
            {
                try
                {
                    var bakJson = File.ReadAllText(bakPath, Encoding.UTF8);
                    var recovered = JsonSerializer.Deserialize<AppSettings>(bakJson, BackupManifest.JsonOptions);
                    if (recovered is not null)
                    {
                        if (customPath is null) _cached = recovered;
                        return recovered;
                    }
                }
                catch
                {
                    // Fall through to quarantine + defaults
                }
            }

            // Quarantine corrupt file (do NOT cache defaults over a transiently locked file unless truly unreadable)
            try
            {
                if (File.Exists(path))
                {
                    var quarantine = $"{path}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
                    File.Copy(path, quarantine, overwrite: true);
                }
            }
            catch
            {
                // Best-effort quarantine
            }

            return new AppSettings();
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

            // Preserve last known good config as settings.json.bak before atomic swap
            if (File.Exists(path))
            {
                try
                {
                    File.Copy(path, path + ".bak", overwrite: true);
                }
                catch
                {
                    // Best-effort backup
                }
            }

            var tmp = path + $".{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(settings, BackupManifest.JsonOptions);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
            }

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
