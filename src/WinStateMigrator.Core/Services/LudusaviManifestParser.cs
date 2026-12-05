using System.Net.Http;
using System.Text;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Fast, zero-DOM streaming parser for the open-source Ludusavi / PCGamingWiki manifest.yaml
/// (20,000+ games) and per-game .ludusavi.yaml secondary manifests.
/// Also handles optional user-triggered download/update of the manifest to local cache.
/// </summary>
public static class LudusaviManifestParser
{
    public const string DefaultManifestUrl =
        "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";

    public static string GetDefaultCachePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WinStateMigrator", "ludusavi-manifest.yaml");
    }

    public static async Task<LudusaviManifestDatabase> DownloadAndParseDefaultManifestAsync(
        string? targetPath = null,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        var cachePath = string.IsNullOrWhiteSpace(targetPath) ? GetDefaultCachePath() : targetPath;
        var dir = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        statusProgress?.Report("Downloading Ludusavi PCGamingWiki manifest (20,000+ games)...");
        var tempPath = cachePath + ".tmp";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator/1.0 (+https://github.com/EreaderSparrow/win-state-migrator)");

        using var response = await http.GetAsync(DefaultManifestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            await remoteStream.CopyToAsync(fileStream, cancellationToken);
        }

        File.Move(tempPath, cachePath, overwrite: true);
        statusProgress?.Report("Indexing Ludusavi game save database...");
        return await Task.Run(() => ParseFile(cachePath), cancellationToken);
    }

    public static LudusaviManifestDatabase LoadIfCached(string? customPath = null)
    {
        var path = !string.IsNullOrWhiteSpace(customPath) ? customPath : GetDefaultCachePath();
        if (!File.Exists(path))
        {
            return LudusaviManifestDatabase.Empty;
        }

        try
        {
            return ParseFile(path);
        }
        catch
        {
            return LudusaviManifestDatabase.Empty;
        }
    }

    public static LudusaviManifestDatabase ParseFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
        return Parse(reader, filePath);
    }

    public static LudusaviManifestDatabase ParseText(string yamlContent, string? sourcePath = null)
    {
        using var reader = new StringReader(yamlContent);
        return Parse(reader, sourcePath);
    }

    private enum SectionKind
    {
        None,
        Files,
        Registry,
        InstallDir,
        Steam,
        Skip
    }

    private enum RuleSubSection
    {
        None,
        When,
        Tags
    }

    public static LudusaviManifestDatabase Parse(TextReader reader, string? sourcePath = null)
    {
        var games = new List<LudusaviGameEntry>(4096);
        var steamAppNames = new Dictionary<int, string>(16384);

        string? currentGame = null;
        int? currentSteamId = null;
        var currentInstallDirs = new List<string>(2);
        var currentFiles = new List<LudusaviFileRule>(4);
        var currentRegKeys = new List<string>(2);

        var section = SectionKind.None;
        var subSection = RuleSubSection.None;

        string? activeRulePath = null;
        bool activeRuleIsRegistry = false;
        bool activeRuleHasWhen = false;
        bool activeRuleMatchesWindows = false;
        bool activeRuleHasSaveTag = false;
        bool activeRuleHasConfigTag = false;

        void FlushRule()
        {
            if (activeRulePath is null)
            {
                return;
            }

            var includeOnWindows = !activeRuleHasWhen || activeRuleMatchesWindows;
            if (includeOnWindows)
            {
                if (activeRuleIsRegistry)
                {
                    if (activeRulePath.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) ||
                        activeRulePath.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase))
                    {
                        currentRegKeys.Add(activeRulePath);
                    }
                }
                else if (IsWindowsOrGenericPath(activeRulePath))
                {
                    currentFiles.Add(new LudusaviFileRule(
                        activeRulePath,
                        activeRuleHasSaveTag || !activeRuleHasConfigTag,
                        activeRuleHasConfigTag));
                }
            }

            activeRulePath = null;
            activeRuleIsRegistry = false;
            activeRuleHasWhen = false;
            activeRuleMatchesWindows = false;
            activeRuleHasSaveTag = false;
            activeRuleHasConfigTag = false;
            subSection = RuleSubSection.None;
        }

        void FlushGame()
        {
            FlushRule();
            if (currentGame is null)
            {
                return;
            }

            if (currentSteamId.HasValue && currentSteamId.Value > 0)
            {
                steamAppNames.TryAdd(currentSteamId.Value, currentGame);
            }

            if (currentFiles.Count > 0 || currentRegKeys.Count > 0)
            {
                games.Add(new LudusaviGameEntry(
                    Name: currentGame,
                    SteamAppId: currentSteamId,
                    InstallDirs: currentInstallDirs.Count > 0 ? currentInstallDirs.ToArray() : [],
                    WindowsFiles: currentFiles.Count > 0 ? currentFiles.ToArray() : [],
                    WindowsRegistryKeys: currentRegKeys.Count > 0 ? currentRegKeys.ToArray() : []));
            }

            currentGame = null;
            currentSteamId = null;
            currentInstallDirs.Clear();
            currentFiles.Clear();
            currentRegKeys.Clear();
            section = SectionKind.None;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var span = line.AsSpan();
            var indent = CountLeadingSpaces(span);
            if (indent >= span.Length)
            {
                continue;
            }

            var trimmed = span[indent..].TrimEnd();
            if (trimmed.IsEmpty || trimmed[0] == '#' || trimmed.SequenceEqual("---"))
            {
                continue;
            }

            // Indent 0: New top-level Game Name
            if (indent == 0)
            {
                FlushGame();
                if (TryExtractYamlKey(trimmed, out var gameName))
                {
                    currentGame = gameName;
                }
                continue;
            }

            if (currentGame is null)
            {
                continue;
            }

            // Indent 2: Section header (files, registry, installDir, steam, cloud, launch, alias)
            if (indent == 2)
            {
                FlushRule();
                if (TryExtractYamlKey(trimmed, out var secKey))
                {
                    section = secKey switch
                    {
                        "files" => SectionKind.Files,
                        "registry" => SectionKind.Registry,
                        "installDir" => SectionKind.InstallDir,
                        "steam" => SectionKind.Steam,
                        _ => SectionKind.Skip
                    };
                }
                else
                {
                    section = SectionKind.Skip;
                }
                continue;
            }

            if (section == SectionKind.Skip || section == SectionKind.None)
            {
                continue;
            }

            // Indent 4: Items inside section
            if (indent == 4)
            {
                if (section == SectionKind.Files || section == SectionKind.Registry)
                {
                    FlushRule();
                    if (TryExtractYamlKey(trimmed, out var rulePath))
                    {
                        activeRulePath = rulePath;
                        activeRuleIsRegistry = section == SectionKind.Registry;
                    }
                }
                else if (section == SectionKind.InstallDir)
                {
                    if (TryExtractYamlKey(trimmed, out var installDirName) && !string.IsNullOrWhiteSpace(installDirName))
                    {
                        currentInstallDirs.Add(installDirName);
                    }
                }
                else if (section == SectionKind.Steam)
                {
                    if (trimmed.StartsWith("id:", StringComparison.Ordinal))
                    {
                        var valSpan = trimmed[3..].Trim();
                        if (int.TryParse(valSpan, out var parsedId))
                        {
                            currentSteamId = parsedId;
                        }
                    }
                }
                continue;
            }

            // Indent >= 6: Rule metadata (when, tags)
            if (activeRulePath is not null && indent >= 6)
            {
                if (indent == 6)
                {
                    if (trimmed.StartsWith("when:", StringComparison.Ordinal))
                    {
                        subSection = RuleSubSection.When;
                        activeRuleHasWhen = true;
                    }
                    else if (trimmed.StartsWith("tags:", StringComparison.Ordinal))
                    {
                        subSection = RuleSubSection.Tags;
                        if (trimmed.Contains("save", StringComparison.OrdinalIgnoreCase))
                        {
                            activeRuleHasSaveTag = true;
                        }
                        if (trimmed.Contains("config", StringComparison.OrdinalIgnoreCase))
                        {
                            activeRuleHasConfigTag = true;
                        }
                    }
                    else
                    {
                        subSection = RuleSubSection.None;
                    }
                }
                else if (subSection == RuleSubSection.When)
                {
                    // Matches "- os: windows" or "os: windows"
                    if (trimmed.Contains("os: windows", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Contains("os: \"windows\"", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Contains("os: 'windows'", StringComparison.OrdinalIgnoreCase))
                    {
                        activeRuleMatchesWindows = true;
                    }
                }
                else if (subSection == RuleSubSection.Tags)
                {
                    if (trimmed.Equals("- save", StringComparison.OrdinalIgnoreCase))
                    {
                        activeRuleHasSaveTag = true;
                    }
                    else if (trimmed.Equals("- config", StringComparison.OrdinalIgnoreCase))
                    {
                        activeRuleHasConfigTag = true;
                    }
                }
            }
        }

        FlushGame();
        return new LudusaviManifestDatabase(games, steamAppNames, sourcePath);
    }

    private static bool IsWindowsOrGenericPath(string path) =>
        path.StartsWith("<win", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("<home>", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("<base>", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("<game>", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("<root>", StringComparison.OrdinalIgnoreCase);

    private static int CountLeadingSpaces(ReadOnlySpan<char> span)
    {
        var i = 0;
        while (i < span.Length && span[i] == ' ')
        {
            i++;
        }
        return i;
    }

    private static bool TryExtractYamlKey(ReadOnlySpan<char> trimmed, out string key)
    {
        key = string.Empty;
        if (trimmed.IsEmpty || trimmed[0] == '-')
        {
            return false;
        }

        // Quoted key: "..." or '...'
        if (trimmed[0] == '"' || trimmed[0] == '\'')
        {
            var quote = trimmed[0];
            var sb = new StringBuilder(trimmed.Length);
            for (var i = 1; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (quote == '"' && c == '\\' && i + 1 < trimmed.Length)
                {
                    var next = trimmed[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => next
                    });
                    continue;
                }

                if (quote == '\'' && c == '\'' && i + 1 < trimmed.Length && trimmed[i + 1] == '\'')
                {
                    sb.Append('\'');
                    i++;
                    continue;
                }

                if (c == quote)
                {
                    // Must be followed by ':'
                    if (i + 1 < trimmed.Length && trimmed[i + 1] == ':')
                    {
                        key = sb.ToString();
                        return true;
                    }
                    return false;
                }

                sb.Append(c);
            }

            return false;
        }

        // Unquoted key: find last ':' followed by end-of-line or space (handles Windows paths like C:/... or HKEY_CURRENT_USER/...)
        var colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx <= 0)
        {
            return false;
        }

        if (colonIdx < trimmed.Length - 1 && trimmed[colonIdx + 1] != ' ')
        {
            return false;
        }

        key = trimmed[..colonIdx].Trim().ToString();
        return key.Length > 0;
    }
}
