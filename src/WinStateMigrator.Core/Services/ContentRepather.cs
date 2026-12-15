using System.Text;
using System.Text.RegularExpressions;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Safely rewrites embedded legacy user/system paths inside text configuration files and HKCU registry strings,
/// handling standard Windows backslashes (\), JSON/TOML escaped backslashes (\\), and POSIX forward slashes (/)
/// with strict path-boundary checks so partial username prefixes never corrupt unrelated paths.
/// </summary>
public sealed class ContentRepather
{
    public const int MaxTextConfigBytes = 16 * 1024 * 1024; // 16 MB safety ceiling for text config rewriting

    private readonly List<CompiledRule> _rules = [];

    public ContentRepather(
        IReadOnlyDictionary<string, string> sourceTokens,
        IReadOnlyDictionary<string, string> targetTokens)
        : this([sourceTokens], targetTokens)
    {
    }

    public ContentRepather(
        IEnumerable<IReadOnlyDictionary<string, string>> sourceTokenSets,
        IReadOnlyDictionary<string, string> targetTokens)
    {
        var rawPairs = new List<(string SourcePath, string TargetPath)>();

        foreach (var sourceTokens in sourceTokenSets)
        {
            foreach (var (token, rawSource) in sourceTokens)
            {
                if (token.Equals("%SYSTEMDRIVE%", StringComparison.OrdinalIgnoreCase))
                {
                    // Never blindly text-replace a bare 2-char drive letter like "C:" across config files.
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rawSource) || !targetTokens.TryGetValue(token, out var rawTarget) || string.IsNullOrWhiteSpace(rawTarget))
                {
                    continue;
                }

                var normSource = PathTokenizer.NormalizePath(rawSource);
                var normTarget = PathTokenizer.NormalizePath(rawTarget);

                if (normSource.Length < 4 || !normSource.Contains(Path.DirectorySeparatorChar))
                {
                    continue;
                }

                if (string.Equals(normSource, normTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                rawPairs.Add((normSource, normTarget));
            }
        }

        // Longest source path first so %APPDATA% rewrites before %USERPROFILE%
        foreach (var (src, dst) in rawPairs
                     .OrderByDescending(p => p.SourcePath.Length)
                     .DistinctBy(p => p.SourcePath.ToUpperInvariant()))
        {
            // Variant 1: JSON/TOML escaped double-backslashes (C:\\Users\\OldName)
            var srcDoubleSlash = src.Replace("\\", "\\\\");
            var dstDoubleSlash = dst.Replace("\\", "\\\\");
            _rules.Add(BuildBoundaryRule(srcDoubleSlash, dstDoubleSlash));

            // Variant 2: Standard Windows single-backslashes (C:\Users\OldName)
            _rules.Add(BuildBoundaryRule(src, dst));

            // Variant 3: Forward-slash normalized paths (C:/Users/OldName)
            var srcForward = src.Replace('\\', '/');
            var dstForward = dst.Replace('\\', '/');
            _rules.Add(BuildBoundaryRule(srcForward, dstForward));
        }
    }

    public bool HasMappings => _rules.Count > 0;

    public (string Rewritten, bool Changed) RewriteText(string content)
    {
        if (!HasMappings || string.IsNullOrEmpty(content))
        {
            return (content, false);
        }

        var current = content;
        var anyChanged = false;

        foreach (var rule in _rules)
        {
            var updated = rule.Pattern.Replace(current, _ =>
            {
                anyChanged = true;
                return rule.Replacement;
            });
            current = updated;
        }

        return (current, anyChanged);
    }

    public (string Rewritten, bool Changed) RewriteRegistryString(string valueData) =>
        RewriteText(valueData);

    /// <summary>
    /// Attempts to decode text config bytes (preserving BOM if present), rewrite legacy paths,
    /// and re-encode. Leaves binary buffers (containing NUL bytes) untouched.
    /// </summary>
    public (byte[] OutputBytes, bool Changed) TryRewriteConfigBytes(byte[] rawBytes)
    {
        if (!HasMappings || rawBytes.Length == 0 || rawBytes.Length > MaxTextConfigBytes)
        {
            return (rawBytes, false);
        }

        // Detect UTF-16 LE/BE BOMs first; otherwise reject NUL bytes (binary safety guard)
        var (encoding, preambleLength) = DetectTextEncoding(rawBytes);
        if (encoding is null)
        {
            return (rawBytes, false);
        }

        string decoded;
        try
        {
            decoded = encoding.GetString(rawBytes, preambleLength, rawBytes.Length - preambleLength);
        }
        catch
        {
            return (rawBytes, false);
        }

        var (rewritten, changed) = RewriteText(decoded);
        if (!changed)
        {
            return (rawBytes, false);
        }

        var preamble = preambleLength > 0 ? rawBytes[..preambleLength] : [];
        var body = encoding.GetBytes(rewritten);
        if (preamble.Length == 0)
        {
            return (body, true);
        }

        var combined = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, combined, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, combined, preamble.Length, body.Length);
        return (combined, true);
    }

    private static (Encoding? Encoding, int PreambleBytes) DetectTextEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            if (ContainsNullByte(bytes, 3))
            {
                return (null, 0);
            }
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true), 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true), 2);
        }

        if (ContainsNullByte(bytes, 0))
        {
            return (null, 0);
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), 0);
    }

    private static bool ContainsNullByte(byte[] bytes, int startIndex)
    {
        for (var i = startIndex; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static CompiledRule BuildBoundaryRule(string literalSource, string literalTarget)
    {
        // Match literalSource only when NOT followed by an alphanumeric/underscore/dash/dot path-name continuation
        // (prevents C:\Users\Bob from corrupting C:\Users\Bobby while matching C:\Users\Bob\foo, "C:\Users\Bob", etc.)
        var escaped = Regex.Escape(literalSource);
        var regex = new Regex(
            $"{escaped}(?![A-Za-z0-9_.\\-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        return new CompiledRule(regex, literalTarget);
    }

    private sealed record CompiledRule(Regex Pattern, string Replacement);
}
