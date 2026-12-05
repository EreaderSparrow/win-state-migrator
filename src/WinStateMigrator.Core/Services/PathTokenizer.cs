namespace WinStateMigrator.Core.Services;

/// <summary>
/// Converts absolute Windows paths into portable environment-tokenized paths
/// (e.g., %APPDATA%\bakkesmod) and resolves them on a target Windows installation.
/// </summary>
public sealed class PathTokenizer
{
    private readonly IReadOnlyList<(string Token, string ResolvedPath)> _orderedTokens;

    public PathTokenizer(IDictionary<string, string>? customTokens = null)
    {
        var map = customTokens is not null
            ? new Dictionary<string, string>(customTokens, StringComparer.OrdinalIgnoreCase)
            : CaptureCurrentMachineTokens();

        // Sort longest-first so %APPDATA% matches before %USERPROFILE%.
        _orderedTokens = map
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => (kv.Key, NormalizePath(kv.Value)))
            .OrderByDescending(x => x.Item2.Length)
            .ToList();
    }

    public static Dictionary<string, string> CaptureCurrentMachineTokens()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%APPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["%LOCALAPPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["%LOCALLOW%"] = Path.Combine(userProfile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["%SAVEDGAMES%"] = Path.Combine(userProfile, "Saved Games"),
            ["%PROGRAMDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["%USERPROFILE%"] = userProfile
        };
    }

    public string Tokenize(string absolutePath)
    {
        var normalized = NormalizePath(absolutePath);
        foreach (var (token, prefix) in _orderedTokens)
        {
            if (normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }

            if (normalized.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return token + normalized[prefix.Length..];
            }
        }

        return normalized;
    }

    public string Detokenize(string tokenizedPath)
    {
        foreach (var (token, resolved) in _orderedTokens)
        {
            if (tokenizedPath.Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                return resolved;
            }

            if (tokenizedPath.StartsWith(token + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                tokenizedPath.StartsWith(token + "/", StringComparison.OrdinalIgnoreCase))
            {
                return resolved + tokenizedPath[token.Length..].Replace('/', Path.DirectorySeparatorChar);
            }
        }

        return tokenizedPath;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
