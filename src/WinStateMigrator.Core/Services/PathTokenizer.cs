using System.Runtime.InteropServices;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Converts absolute Windows paths into portable environment-tokenized paths
/// (e.g., %APPDATA%\bakkesmod) and resolves them on a target Windows installation.
/// </summary>
public sealed class PathTokenizer
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");
    private static readonly Guid FolderIdSavedGames = new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4");
    private static readonly Guid FolderIdLocalAppDataLow = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");
    private static readonly Guid FolderIdPublic = new("DFDF76A2-C82A-4D63-906A-5644AC457385");
    private static readonly Guid FolderIdPublicDocuments = new("ED4824AF-DCE4-45A8-81E2-FC7965083634");

    private readonly Dictionary<string, string> _tokenMap;
    private readonly IReadOnlyList<(string Token, string ResolvedPath)> _orderedTokens;

    public PathTokenizer(IEnumerable<KeyValuePair<string, string>>? customTokens = null)
    {
        var rawMap = customTokens is not null
            ? new Dictionary<string, string>(customTokens, StringComparer.OrdinalIgnoreCase)
            : CaptureCurrentMachineTokens();

        _tokenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in rawMap)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _tokenMap[key] = NormalizePath(value);
            }
        }

        // Sort longest path first so %APPDATA% matches before %USERPROFILE% and %SYSTEMDRIVE%.
        _orderedTokens = _tokenMap
            .Select(kv => (Token: kv.Key, ResolvedPath: kv.Value))
            .OrderByDescending(x => x.ResolvedPath.Length)
            .ThenBy(x => GetTokenSpecificityRank(x.Token))
            .ToList();
    }

    public IReadOnlyDictionary<string, string> Tokens => _tokenMap;

    public static Dictionary<string, string> CaptureCurrentMachineTokens()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/') ?? "C:";
        var publicDir = TryGetKnownFolderPath(FolderIdPublic)
            ?? Environment.GetEnvironmentVariable("PUBLIC")
            ?? Path.Combine(systemDrive + Path.DirectorySeparatorChar, "Users", "Public");
        var publicDocuments = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        if (string.IsNullOrWhiteSpace(publicDocuments))
        {
            publicDocuments = TryGetKnownFolderPath(FolderIdPublicDocuments)
                ?? Path.Combine(publicDir, "Documents");
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%APPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["%LOCALAPPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["%LOCALLOW%"] = TryGetKnownFolderPath(FolderIdLocalAppDataLow) ?? Path.Combine(userProfile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["%DESKTOP%"] = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ["%DOWNLOADS%"] = TryGetKnownFolderPath(FolderIdDownloads) ?? Path.Combine(userProfile, "Downloads"),
            ["%PICTURES%"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            ["%VIDEOS%"] = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            ["%SAVEDGAMES%"] = TryGetKnownFolderPath(FolderIdSavedGames) ?? Path.Combine(userProfile, "Saved Games"),
            ["%PUBLICDOCUMENTS%"] = publicDocuments,
            ["%PUBLIC%"] = publicDir,
            ["%PROGRAMFILESX86%"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ["%PROGRAMFILES%"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ["%PROGRAMDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["%USERPROFILE%"] = userProfile,
            ["%SYSTEMDRIVE%"] = systemDrive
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
        if (string.IsNullOrWhiteSpace(tokenizedPath))
        {
            return tokenizedPath;
        }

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

        return tokenizedPath.Replace('/', Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// Detokenizes a path and returns false if it begins with an unmapped %TOKEN%.
    /// Prevents non-Windows / data-drive tokenizers from accidentally reading unexpanded tokens.
    /// </summary>
    public bool TryDetokenize(string tokenizedPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(tokenizedPath))
        {
            return false;
        }

        foreach (var (token, resolved) in _orderedTokens)
        {
            if (tokenizedPath.Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                resolvedPath = resolved;
                return !string.IsNullOrWhiteSpace(resolvedPath);
            }

            if (tokenizedPath.StartsWith(token + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                tokenizedPath.StartsWith(token + "/", StringComparison.OrdinalIgnoreCase))
            {
                resolvedPath = resolved + tokenizedPath[token.Length..].Replace('/', Path.DirectorySeparatorChar);
                return !string.IsNullOrWhiteSpace(resolvedPath);
            }
        }

        if (tokenizedPath.StartsWith('%') && tokenizedPath.IndexOf('%', 1) > 1)
        {
            return false;
        }

        resolvedPath = tokenizedPath.Replace('/', Path.DirectorySeparatorChar);
        return true;
    }

    /// <summary>
    /// Returns the set of shared Windows container directories (e.g. %LOCALAPPDATA%\Packages,
    /// %DOCUMENTS%\My Games, %APPDATA%, %USERPROFILE%) that must never be swept wholesale as a single game
    /// or added to claimedRoots.
    /// </summary>
    public HashSet<string> BuildProtectedSharedRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, value) in _tokenMap)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                roots.Add(NormalizePath(value));
            }
        }

        if (TryDetokenize("%DOCUMENTS%", out var docs) && !string.IsNullOrWhiteSpace(docs))
        {
            roots.Add(NormalizePath(Path.Combine(docs, "My Games")));
        }

        if (TryDetokenize("%LOCALAPPDATA%", out var localAppData) && !string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(NormalizePath(Path.Combine(localAppData, "Packages")));
        }

        return roots;
    }

    /// <summary>
    /// Converts a tokenized destination path (e.g. %APPDATA%\bakkesmod\cfg\config.cfg)
    /// into a portable archive-relative path (e.g. payload/APPDATA/bakkesmod/cfg/config.cfg).
    /// </summary>
    public static string ToArchiveRelativePath(string tokenizedDestination, bool zstdCompressed = false)
    {
        var normalized = tokenizedDestination.Replace('\\', '/').TrimStart('/');
        string corePath;

        if (normalized.StartsWith('%'))
        {
            var closingPercent = normalized.IndexOf('%', 1);
            if (closingPercent > 1)
            {
                var tokenName = normalized[1..closingPercent];
                var remainder = normalized[(closingPercent + 1)..].TrimStart('/');
                corePath = string.IsNullOrEmpty(remainder)
                    ? $"payload/{tokenName}"
                    : $"payload/{tokenName}/{remainder}";
            }
            else
            {
                corePath = $"payload/CUSTOM/{SanitizeRelativeSegments(normalized)}";
            }
        }
        else if (normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
        {
            var driveLetter = char.ToUpperInvariant(normalized[0]);
            var remainder = normalized[2..].TrimStart('/');
            corePath = string.IsNullOrEmpty(remainder)
                ? $"payload/DRIVE_{driveLetter}"
                : $"payload/DRIVE_{driveLetter}/{remainder}";
        }
        else
        {
            corePath = $"payload/CUSTOM/{SanitizeRelativeSegments(normalized)}";
        }

        return zstdCompressed ? corePath + ".zst" : corePath;
    }

    public static string NormalizePath(string path)
    {
        var trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (root is not null && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string SanitizeRelativeSegments(string value) =>
        value.Replace(":", string.Empty).Replace('%', '_');

    private static int GetTokenSpecificityRank(string token) =>
        token.ToUpperInvariant() switch
        {
            "%PROGRAMFILESX86%" => 20,
            "%PROGRAMFILES%" => 25,
            "%PUBLIC%" => 85,
            "%USERPROFILE%" => 90,
            "%PROGRAMDATA%" => 95,
            "%SYSTEMDRIVE%" => 100,
            _ => 10
        };

    private static string? TryGetKnownFolderPath(Guid rfid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var hr = SHGetKnownFolderPath(in rfid, 0, nint.Zero, out var pszPath);
        if (hr != 0 || pszPath == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pszPath);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pszPath);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);
}
