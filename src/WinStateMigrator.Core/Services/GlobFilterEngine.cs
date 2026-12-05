using Microsoft.Extensions.FileSystemGlobbing;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Evaluates cache directory exclusions, signature include/exclude globs, binary overlay filters,
/// and config file re-pathing eligibility.
/// </summary>
public sealed class GlobFilterEngine
{
    private static readonly HashSet<string> DefaultTextRepathExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini", ".json", ".xml", ".cfg", ".conf", ".toml", ".yaml", ".yml", ".ps1", ".gitconfig"
    };

    private readonly HashSet<string> _ignoredDirectoryNames;
    private readonly List<string> _ignoredRelativeSuffixes;
    private readonly HashSet<string> _binaryExtensions;

    public GlobFilterEngine(GlobalIgnoreRules globalIgnore)
    {
        _ignoredDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _ignoredRelativeSuffixes = [];

        foreach (var entry in globalIgnore.Directories)
        {
            var normalized = entry.Replace('\\', '/').Trim('/');
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            if (normalized.Contains('/'))
            {
                _ignoredRelativeSuffixes.Add("/" + normalized);
            }
            else
            {
                _ignoredDirectoryNames.Add(normalized);
            }
        }

        _binaryExtensions = new HashSet<string>(
            globalIgnore.BinaryExtensions.Select(ext => ext.StartsWith('.') ? ext : "." + ext),
            StringComparer.OrdinalIgnoreCase);
    }

    public bool ShouldSkipDirectory(string directoryFullPath, bool excludeCaches)
    {
        if (!excludeCaches)
        {
            return false;
        }

        var dirName = Path.GetFileName(directoryFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (_ignoredDirectoryNames.Contains(dirName))
        {
            return true;
        }

        if (_ignoredRelativeSuffixes.Count > 0)
        {
            var slashNormalized = directoryFullPath.Replace('\\', '/').TrimEnd('/');
            foreach (var suffix in _ignoredRelativeSuffixes)
            {
                if (slashNormalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsBinaryExtension(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && _binaryExtensions.Contains(ext);
    }

    public static bool IsRepathEligible(string filePath, IReadOnlyCollection<string>? signatureRepathExtensions = null)
    {
        var fileName = Path.GetFileName(filePath);
        var ext = Path.GetExtension(filePath);

        if (signatureRepathExtensions is not null)
        {
            if (signatureRepathExtensions.Count == 0)
            {
                return false;
            }

            return signatureRepathExtensions.Any(ruleExt =>
                string.Equals(ext, ruleExt, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, ruleExt, StringComparison.OrdinalIgnoreCase));
        }

        return (!string.IsNullOrEmpty(ext) && DefaultTextRepathExtensions.Contains(ext))
            || string.Equals(fileName, ".gitconfig", StringComparison.OrdinalIgnoreCase);
    }

    public static Matcher BuildSignatureMatcher(SignatureRule rule)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        if (rule.IncludeGlobs.Count == 0)
        {
            matcher.AddInclude("**/*");
        }
        else
        {
            foreach (var include in rule.IncludeGlobs)
            {
                matcher.AddInclude(include.Replace('\\', '/'));
            }
        }

        foreach (var exclude in rule.ExcludeGlobs)
        {
            matcher.AddExclude(exclude.Replace('\\', '/'));
        }

        return matcher;
    }

    public static bool MatchesSignature(Matcher matcher, string relativeFilePath)
    {
        var normalized = relativeFilePath.Replace('\\', '/').TrimStart('/');
        return matcher.Match(normalized).HasMatches;
    }
}
