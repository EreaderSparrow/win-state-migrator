using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

public sealed record DesktopIconClassification(
    int CategoryOrder,
    string CategoryName,
    string FolderName,
    string? ResolvedFilePath,
    string Extension,
    DateTimeOffset LastWriteUtc,
    bool IsConfidentMatch = true);

/// <summary>
/// 3-Layer Smart Classifier for Windows Desktop icons:
/// 1. Cached user/learned overrides (%LOCALAPPDATA%\WinStateMigrator\icon_categories.json)
/// 2. Word-boundary offline rules + Ludusavi 20,000+ PCGamingWiki Game DB + .lnk target inspection
/// 3. Optional online auto-lookup (Wikipedia / DuckDuckGo Instant Answer) for unknown apps, cached locally!
/// </summary>
public static class DesktopIconClassifier
{
    public static readonly IReadOnlyDictionary<string, int> CategoryOrderMap =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["System"] = 1,
            ["Game Launchers"] = 2,
            ["Games"] = 3,
            ["Browsers"] = 4,
            ["Social & Comms"] = 5,
            ["Creative & Media"] = 6,
            ["Dev & Productivity"] = 7,
            ["Hardware & Utilities"] = 8,
            ["Files & Folders"] = 9
        };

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
        "league of legends", "counter-strike", "cs2", "dota", "fortnite", "apex legends", "overwatch",
        "fifa", "poly bridge", "tokyo xtreme", "need for speed", "skyrim", "fallout",
        "witcher", "baldurs gate", "baldur's gate", "hades", "terraria", "stardew", "palworld",
        "helldivers", "warframe", "destiny", "halo", "pubg", "rust", "ark survival", "beamng",
        "euro truck", "american truck", "xdefiant", "the finals", "dark souls", "sekiro",
        "yakuza", "final fantasy", "europa universalis", "civilization", "elder scrolls",
        "fullclutch", "simracing", "iracing"
    ];

    private static readonly string[] BrowserKeywords =
        ["chrome", "firefox", "edge", "brave", "opera", "vivaldi", "arc", "zen browser", "tor browser", "chromium"];

    private static readonly string[] SocialKeywords =
        ["discord", "telegram", "whatsapp", "slack", "teams", "zoom", "spotify", "twitch", "vencord", "skype", "signal", "youtube music", "deltachart", "deltachat"];

    private static readonly string[] CreativeKeywords =
    [
        "obs", "vegas", "premiere", "after effects", "photoshop", "illustrator", "lightroom",
        "blender", "davinci", "fl studio", "ableton", "audacity", "vlc", "mpv", "gimp",
        "figma", "autodesk", "fusion", "maya", "cinema 4d", "paint.net", "krita", "handbrake",
        "clipchamp", "capcut", "sharex", "streamlabs", "voicemeeter", "iptvnator", "bigscreen"
    ];

    private static readonly string[] DevProdKeywords =
    [
        "visual studio", "vs code", "cursor", "rider", "intellij", "pycharm", "github",
        "git bash", "terminal", "powershell", "notion", "obsidian", "word", "excel", "powerpoint",
        "onenote", "notepad++", "sublime", "winstate", "qbittorrent", "jdownloader", "7-zip", "winrar",
        "everything", "winscp", "putty", "docker", "postman", "wireshark", "virtualbox", "vmware",
        "antigravity", "claude", "chatgpt", "gemini", "unity", "unreal engine", "godot",
        "meta quest developer", "android studio", "foxhound"
    ];

    private static readonly string[] UtilityKeywords =
    [
        "afterburner", "rivatuner", "nvidia", "geforce", "amd", "adrenalin", "ryzen", "intel",
        "logi", "g hub", "moza", "simsonn", "icue", "razer", "synapse", "steelseries", "openrgb",
        "fancontrol", "hwinfo", "cpu-z", "gpu-z", "crystaldisk", "meta horizon", "oculus",
        "virtual desktop", "parsec", "moonlight", "sunshine", "8bitdo", "ds4", "rewasd",
        "process lasso", "tailscale", "mullvad", "protonvpn", "wireguard", "surfshark", "nordvpn",
        "expressvpn", "vpn", "ccleaner", "bleachbit", "revo", "wiztree", "treesize", "rufus",
        "winaero", "tweaker", "equalizer apo", "sapphire", "trixx", "firestorm", "trcc", "gcc",
        "epomaker", "ankerwork", "userbenchmark", "benchmark", "driver", "minipanel", "positioner"
    ];

    public static string GetCacheFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "icon_categories.json");
    }

    public static Dictionary<string, string> LoadLearnedCategories(string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetCacheFilePath() : customPath;
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, BackupManifest.JsonOptions);
            return parsed is not null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void SaveLearnedCategories(IReadOnlyDictionary<string, string> categories, string? customPath = null)
    {
        var path = string.IsNullOrWhiteSpace(customPath) ? GetCacheFilePath() : customPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(categories, BackupManifest.JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    public static HashSet<string> LoadCachedLudusaviGameTitles()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var db = LudusaviManifestParser.LoadIfCached();
        if (!db.IsLoaded)
        {
            return set;
        }

        foreach (var g in db.Games)
        {
            if (!string.IsNullOrWhiteSpace(g.Name))
            {
                set.Add(g.Name);
            }
        }
        return set;
    }

    public static DesktopIconClassification Classify(
        string displayName,
        IReadOnlyDictionary<string, string>? desktopFileIndex = null,
        IReadOnlyDictionary<string, string>? learnedCache = null,
        IReadOnlySet<string>? ludusaviGameTitles = null)
    {
        var trimmed = displayName.Trim();
        var lower = trimmed.ToLowerInvariant();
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

        // 0. Check learned / user-cached category first
        if (learnedCache is not null &&
            learnedCache.TryGetValue(trimmed, out var cachedCategory) &&
            CategoryOrderMap.TryGetValue(cachedCategory, out var cachedOrder))
        {
            return new(cachedOrder, cachedCategory, cachedCategory, filePath, ext, lastWrite, IsConfidentMatch: true);
        }

        // 1. System icons
        if (MatchesWordBoundary(lower, SystemKeywords))
            return new(1, "System", "System", filePath, ext, lastWrite);

        // 2. Game Launchers & Emulators
        if (MatchesWordBoundary(lower, LauncherKeywords))
            return new(2, "Game Launchers", "Game Launchers", filePath, ext, lastWrite);

        // 3. Hardware & Utilities (checked BEFORE broad game rules so Surfshark/SIMSONN/UserBenchmark never misclassify!)
        if (MatchesWordBoundary(lower, UtilityKeywords))
            return new(8, "Hardware & Utilities", "Hardware & Utilities", filePath, ext, lastWrite);

        // 4. Browsers
        if (MatchesWordBoundary(lower, BrowserKeywords))
            return new(4, "Browsers", "Browsers", filePath, ext, lastWrite);

        // 5. Social & Comms
        if (MatchesWordBoundary(lower, SocialKeywords))
            return new(5, "Social & Comms", "Social & Comms", filePath, ext, lastWrite);

        // 6. Creative & Media
        if (MatchesWordBoundary(lower, CreativeKeywords))
            return new(6, "Creative & Media", "Creative & Media", filePath, ext, lastWrite);

        // 7. Dev & Productivity
        if (MatchesWordBoundary(lower, DevProdKeywords))
            return new(7, "Dev & Productivity", "Dev & Productivity", filePath, ext, lastWrite);

        // 8. Games (Ludusavi 20k+ DB exact match OR .url shortcut OR known game title OR .lnk pointing to game folder)
        if ((ludusaviGameTitles is not null && ludusaviGameTitles.Contains(trimmed)) ||
            ext == ".url" ||
            MatchesWordBoundary(lower, GameKeywords) ||
            ShortcutPointsToGameFolder(filePath))
        {
            return new(3, "Games", "Games", filePath, ext, lastWrite);
        }

        // 9. Unknown -> Files & Folders (flagged IsConfidentMatch = false so online lookup can learn it!)
        return new(9, "Files & Folders", "Files & Folders", filePath, ext, lastWrite, IsConfidentMatch: ext == "<DIR>");
    }

    /// <summary>
    /// Privacy guard: only application shortcuts (.lnk) and executables (.exe) are eligible
    /// for opt-in online lookup. Personal documents (.pdf, .docx, .txt, images, folders, etc.)
    /// are NEVER sent over the network.
    /// </summary>
    public static bool IsEligibleForOnlineLookup(DesktopIconClassification classification) =>
        !classification.IsConfidentMatch &&
        (classification.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
         classification.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase));

    public static List<string> FindOnlineLookupCandidates(IEnumerable<string> iconNames)
    {
        var desktopIndex = BuildDesktopFileIndex();
        var learned = LoadLearnedCategories();
        var ludusaviTitles = LoadCachedLudusaviGameTitles();

        var candidates = new List<string>();
        foreach (var name in iconNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var cls = Classify(name, desktopIndex, learned, ludusaviTitles);
            if (IsEligibleForOnlineLookup(cls))
            {
                candidates.Add(name);
            }
        }

        return candidates;
    }

    /// <summary>
    /// Looks up unknown desktop app shortcuts (.lnk/.exe ONLY) online using Wikipedia &amp; DuckDuckGo
    /// ONLY when <paramref name="userOptedIn"/> is explicitly true, and caches the result locally.
    /// </summary>
    public static async Task<(int LookedUp, int Learned)> LookupAndLearnUnknownIconsAsync(
        IEnumerable<string> iconNames,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        bool userOptedIn = false)
    {
        if (!userOptedIn)
        {
            return (0, 0);
        }

        var desktopIndex = BuildDesktopFileIndex();
        var learned = LoadLearnedCategories();
        var ludusaviTitles = LoadCachedLudusaviGameTitles();

        var unknowns = new List<string>();
        foreach (var name in iconNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var cls = Classify(name, desktopIndex, learned, ludusaviTitles);
            if (IsEligibleForOnlineLookup(cls))
            {
                unknowns.Add(name);
            }
        }

        if (unknowns.Count == 0)
        {
            return (0, 0);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.0 (+https://github.com/EreaderSparrow/win-state-migrator)");

        var learnedNow = 0;
        for (var i = 0; i < unknowns.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawName = unknowns[i];
            var cleanQuery = CleanAppNameForSearch(rawName);
            statusProgress?.Report($"Identifying ({i + 1}/{unknowns.Count}): {rawName}...");

            var summary = await FetchShortDescriptionAsync(http, cleanQuery, cancellationToken);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                var inferred = InferCategoryFromDescription(summary);
                if (inferred is not null)
                {
                    learned[rawName] = inferred;
                    learnedNow++;
                }
            }
        }

        if (learnedNow > 0)
        {
            SaveLearnedCategories(learned);
        }

        return (unknowns.Count, learnedNow);
    }

    private static async Task<string?> FetchShortDescriptionAsync(HttpClient http, string query, CancellationToken ct)
    {
        // 1. DuckDuckGo Instant Answer API (free, no key)
        try
        {
            var ddgUrl = $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1";
            var json = await http.GetStringAsync(ddgUrl, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("AbstractText", out var abs) && !string.IsNullOrWhiteSpace(abs.GetString()))
            {
                return abs.GetString();
            }
        }
        catch { }

        // 2. Wikipedia OpenSearch + Summary fallback (free, no key)
        try
        {
            var searchUrl = $"https://en.wikipedia.org/w/api.php?action=opensearch&search={Uri.EscapeDataString(query)}&limit=1&namespace=0&format=json";
            var json = await http.GetStringAsync(searchUrl, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 2)
            {
                var titles = doc.RootElement[1];
                if (titles.GetArrayLength() > 0)
                {
                    var title = titles[0].GetString();
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        var sumUrl = $"https://en.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(title)}";
                        var sumJson = await http.GetStringAsync(sumUrl, ct);
                        using var sumDoc = JsonDocument.Parse(sumJson);
                        if (sumDoc.RootElement.TryGetProperty("extract", out var extEl))
                        {
                            return extEl.GetString();
                        }
                    }
                }
            }
        }
        catch { }

        return null;
    }

    public static string? InferCategoryFromDescription(string description)
    {
        var lower = description.ToLowerInvariant();

        if (lower.Contains("video game") || lower.Contains("action game") || lower.Contains("racing game") ||
            lower.Contains("role-playing game") || lower.Contains("first-person shooter") || lower.Contains("puzzle game") ||
            lower.Contains("simulation game") || lower.Contains("multiplayer game") || lower.Contains("developed by"))
        {
            return "Games";
        }

        if (lower.Contains("web browser"))
            return "Browsers";

        if (lower.Contains("instant messaging") || lower.Contains("chat") || lower.Contains("voip") ||
            lower.Contains("music streaming") || lower.Contains("social media"))
        {
            return "Social & Comms";
        }

        if (lower.Contains("video editor") || lower.Contains("video editing") || lower.Contains("3d computer graphics") ||
            lower.Contains("audio editor") || lower.Contains("media player") || lower.Contains("streaming software") ||
            lower.Contains("image editor") || lower.Contains("cad"))
        {
            return "Creative & Media";
        }

        if (lower.Contains("integrated development") || lower.Contains("source-code editor") || lower.Contains("game engine") ||
            lower.Contains("download manager") || lower.Contains("bittorrent") || lower.Contains("version control") ||
            lower.Contains("note-taking") || lower.Contains("productivity"))
        {
            return "Dev & Productivity";
        }

        if (lower.Contains("vpn") || lower.Contains("virtual private network") || lower.Contains("overclocking") ||
            lower.Contains("benchmark") || lower.Contains("driver") || lower.Contains("system cleaner") ||
            lower.Contains("hardware") || lower.Contains("utility") || lower.Contains("tweaking") ||
            lower.Contains("equalizer") || lower.Contains("peripheral"))
        {
            return "Hardware & Utilities";
        }

        return null;
    }

    private static string CleanAppNameForSearch(string rawName)
    {
        var cleaned = Path.GetFileNameWithoutExtension(rawName);
        cleaned = Regex.Replace(cleaned, @"\bv?\d+(\.\d+)+\b", "", RegexOptions.IgnoreCase);
        return cleaned.Trim();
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

    private static bool MatchesWordBoundary(string lowerName, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            var idx = lowerName.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                var beforeOk = idx == 0 || !char.IsLetterOrDigit(lowerName[idx - 1]);
                var afterIdx = idx + kw.Length;
                var afterOk = afterIdx >= lowerName.Length || !char.IsLetterOrDigit(lowerName[afterIdx]);
                if (beforeOk && afterOk)
                {
                    return true;
                }

                idx = lowerName.IndexOf(kw, idx + 1, StringComparison.OrdinalIgnoreCase);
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
