using System.Text;

namespace WinStateMigrator.Core.Services;

public sealed record DesktopIconClassification(
    int CategoryOrder,
    string CategoryName,
    string FolderName,
    string? ResolvedFilePath,
    string Extension,
    DateTimeOffset LastWriteUtc);

/// <summary>
/// Smart classifier for Windows Desktop icons inspired by DesktopOrganizer &amp; Desktop Frames+.
/// Classifies desktop icons into clean ordered categories:
/// 1. System -> 2. Game Launchers -> 3. Games -> 4. Browsers -> 5. Social &amp; Comms
/// -> 6. Creative &amp; Media -> 7. Dev &amp; Productivity -> 8. Hardware &amp; Utilities -> 9. Files &amp; Folders.
/// </summary>
public static class DesktopIconClassifier
{
    private static readonly string[] SystemKeywords =
        ["recycle bin", "this pc", "control panel", "network", "user's files"];

    private static readonly string[] LauncherKeywords =
    [
        "steam", "epic games", "ea app", "origin", "ubisoft", "uplay", "gog galaxy",
        "battle.net", "riot client", "xbox", "playnite", "hydra", "bakkesmod",
        "vortex", "mod organizer", "curseforge", "prismlauncher", "atlauncher",
        "rpcs3", "pcsx2", "dolphin", "ryujinx", "yuzu", "suyu", "cemu", "retroarch", "ppsspp", "duckstation"
    ];

    private static readonly string[] GameKeywords =
    [
        "cyberpunk", "elden ring", "minecraft", "grand theft auto", "gta", "rocket league",
        "forza", "assetto corsa", "red dead", "battlefield", "call of duty", "valorant",
        "league of legends", "counter-strike", "cs2", "dota", "fortnite", "apex", "overwatch",
        "fc 2", "fifa", "poly bridge", "tokyo xtreme", "need for speed", "skyrim", "fallout",
        "witcher", "baldurs gate", "baldur's gate", "hades", "terraria", "stardew", "palworld",
        "helldivers", "warframe", "destiny", "halo", "pubg", "rust", "ark", "beamng", "euro truck",
        "american truck", "racer", "sim", "simulator", "xdefiant", "the finals", "dark souls",
        "sekiro", "yakuza", "final fantasy", "europa universalis", "civilization", "elder scrolls"
    ];

    private static readonly string[] BrowserKeywords =
        ["chrome", "firefox", "edge", "brave", "opera", "vivaldi", "arc", "zen browser", "tor browser", "chromium"];

    private static readonly string[] SocialKeywords =
        ["discord", "telegram", "whatsapp", "slack", "teams", "zoom", "spotify", "twitch", "vencord", "skype", "signal"];

    private static readonly string[] CreativeKeywords =
    [
        "obs", "vegas", "premiere", "after effects", "photoshop", "illustrator", "lightroom",
        "blender", "davinci", "fl studio", "ableton", "audacity", "vlc", "mpv", "gimp",
        "figma", "autodesk", "fusion", "maya", "cinema 4d", "paint.net", "krita", "handbrake",
        "clipchamp", "capcut", "sharex", "streamlabs", "voicemeeter"
    ];

    private static readonly string[] DevProdKeywords =
    [
        "visual studio", "vs code", "code", "cursor", "rider", "intellij", "pycharm", "github",
        "git", "terminal", "powershell", "notion", "obsidian", "word", "excel", "powerpoint",
        "onenote", "notepad++", "sublime", "winstate", "qbittorrent", "7-zip", "winrar",
        "everything", "winscp", "putty", "docker", "postman", "wireshark", "virtualbox", "vmware",
        "antigravity", "claude", "chatgpt"
    ];

    private static readonly string[] UtilityKeywords =
    [
        "afterburner", "rivatuner", "nvidia", "geforce", "amd", "adrenalin", "ryzen", "logi",
        "g hub", "moza", "icue", "razer", "synapse", "steelseries", "openrgb", "fancontrol",
        "hwinfo", "cpu-z", "gpu-z", "crystaldisk", "meta horizon", "oculus", "virtual desktop",
        "parsec", "moonlight", "sunshine", "8bitdo", "ds4", "reWASD", "process lasso", "tailscale",
        "mullvad", "protonvpn", "wireguard", "ccleaner", "revo", "wiztree", "treesize", "rufus"
    ];

    public static DesktopIconClassification Classify(string displayName, IReadOnlyDictionary<string, string>? desktopFileIndex = null)
    {
        var lower = displayName.Trim().ToLowerInvariant();
        string? filePath = null;
        var ext = string.Empty;
        var lastWrite = DateTimeOffset.MinValue;

        if (desktopFileIndex is not null && desktopFileIndex.TryGetValue(displayName, out var foundPath))
        {
            filePath = foundPath;
            try
            {
                if (Directory.Exists(foundPath))
                {
                    ext = "<DIR>";
                    lastWrite = new DateTimeOffset(Directory.GetLastWriteTimeUtc(foundPath), TimeSpan.Zero);
                }
                else if (File.Exists(foundPath))
                {
                    var fi = new FileInfo(foundPath);
                    ext = fi.Extension.ToLowerInvariant();
                    lastWrite = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                }
            }
            catch { }
        }

        // 1. System icons
        if (MatchesAny(lower, SystemKeywords))
            return new(1, "System", "System", filePath, ext, lastWrite);

        // 2. Game Launchers & Emulators
        if (MatchesAny(lower, LauncherKeywords))
            return new(2, "Game Launchers", "Game Launchers", filePath, ext, lastWrite);

        // 3. Games (.url Steam/Epic shortcuts OR known game names OR .lnk pointing into SteamLibrary/Games)
        if (ext == ".url" || MatchesAny(lower, GameKeywords) || ShortcutPointsToGameFolder(filePath))
            return new(3, "Games", "Games", filePath, ext, lastWrite);

        // 4. Browsers
        if (MatchesAny(lower, BrowserKeywords))
            return new(4, "Browsers", "Browsers", filePath, ext, lastWrite);

        // 5. Social & Comms
        if (MatchesAny(lower, SocialKeywords))
            return new(5, "Social & Comms", "Social & Comms", filePath, ext, lastWrite);

        // 6. Creative & Media
        if (MatchesAny(lower, CreativeKeywords))
            return new(6, "Creative & Media", "Creative & Media", filePath, ext, lastWrite);

        // 7. Dev & Productivity
        if (MatchesAny(lower, DevProdKeywords))
            return new(7, "Dev & Productivity", "Dev & Productivity", filePath, ext, lastWrite);

        // 8. Hardware & Utilities
        if (MatchesAny(lower, UtilityKeywords))
            return new(8, "Hardware & Utilities", "Hardware & Utilities", filePath, ext, lastWrite);

        // 9. Everything else (Files & Folders)
        return new(9, "Files & Folders", "Files & Folders", filePath, ext, lastWrite);
    }

    public static Dictionary<string, string> BuildDesktopFileIndex()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(root))
                {
                    var fileName = Path.GetFileName(entry);
                    if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    map.TryAdd(fileName, entry);
                    var stem = Path.GetFileNameWithoutExtension(entry);
                    if (!string.IsNullOrWhiteSpace(stem))
                    {
                        map.TryAdd(stem, entry);
                    }
                }
            }
            catch { }
        }

        return map;
    }

    private static bool MatchesAny(string lowerName, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (lowerName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ShortcutPointsToGameFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            // Fast binary ASCII/UTF-16 scan of .lnk target path (zero COM dependency!)
            var bytes = File.ReadAllBytes(path);
            var ascii = Encoding.Latin1.GetString(bytes);
            return ascii.Contains("steamapps", StringComparison.OrdinalIgnoreCase) ||
                   ascii.Contains("SteamLibrary", StringComparison.OrdinalIgnoreCase) ||
                   ascii.Contains("Epic Games", StringComparison.OrdinalIgnoreCase) ||
                   ascii.Contains("GOG Games", StringComparison.OrdinalIgnoreCase) ||
                   ascii.Contains("XboxGames", StringComparison.OrdinalIgnoreCase) ||
                   ascii.Contains("\\Games\\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
