using System.Globalization;
using System.Text.RegularExpressions;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Smart multi-archive &amp; split-volume grouper supporting:
/// - Independent multi-archive selection (e.g. GameBase.zip + GamePatch.zip -> extracted in one batch)
/// - Modern RAR splits (.part1.rar / .part01.rar / .part001.rar)
/// - Numbered 7-Zip/ZIP splits (.7z.001 / .zip.001 / .001)
/// - Legacy RAR splits (.rar + .r00..r99)
/// - Spanned ZIP sets (.z01..z99 + .zip)
/// Also verifies contiguous volume completeness before extraction starts.
/// </summary>
public static partial class ArchiveVolumeGrouper
{
    private static readonly HashSet<string> StandardExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst", ".iso", ".cab", ".wim"
    };

    public static bool IsSupportedArchivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var name = Path.GetFileName(path.Trim());
        if (string.IsNullOrWhiteSpace(name)) return false;

        var ext = Path.GetExtension(name);
        if (StandardExtensions.Contains(ext)) return true;
        if (NumberedSplitRegex().IsMatch(name)) return true;
        if (LegacyRarPartRegex().IsMatch(name)) return true;
        if (SpannedZipPartRegex().IsMatch(name)) return true;
        return false;
    }

    public static List<ArchiveVolumeGroup> GroupSelectedArchives(IReadOnlyList<string> selectedPaths)
    {
        var groups = new List<ArchiveVolumeGroup>();
        var claimedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in selectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(raw);
            var dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
            var fileName = Path.GetFileName(fullPath);

            // 1. Modern RAR split: Name.part01.rar / Name.part1.rar
            var rarPartMatch = RarPartRegex().Match(fileName);
            if (rarPartMatch.Success)
            {
                var stem = rarPartMatch.Groups["stem"].Value;
                var groupKey = $"rarpart|{dir}|{stem}";
                if (!claimedKeys.Add(groupKey)) continue;

                var siblings = FindMatchingFilesInDir(dir, f =>
                {
                    var m = RarPartRegex().Match(f);
                    return m.Success && m.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase);
                });

                var ordered = siblings
                    .Select(p => (Path: p, Num: int.Parse(RarPartRegex().Match(Path.GetFileName(p)).Groups["num"].Value, CultureInfo.InvariantCulture)))
                    .OrderBy(x => x.Num)
                    .ToList();

                var missing = FindMissingSequenceParts(ordered.Select(x => x.Num).ToList(), startExpected: 1, n => $"{stem}.part{n}.rar");
                var anchor = ordered.FirstOrDefault().Path ?? fullPath;
                groups.Add(new ArchiveVolumeGroup(
                    AnchorPath: anchor,
                    AllVolumePaths: ordered.Select(x => x.Path).ToList(),
                    SuggestedSubfolderName: SanitizeSubfolderStem(stem),
                    IsMultiVolume: ordered.Count > 1 || missing.Count > 0,
                    MissingParts: missing));
                continue;
            }

            // 2. Numbered split: Name.7z.001 / Name.zip.001 / Name.001
            var numMatch = NumberedSplitRegex().Match(fileName);
            if (numMatch.Success)
            {
                var basePart = numMatch.Groups["base"].Value;
                var groupKey = $"numsplit|{dir}|{basePart}";
                if (!claimedKeys.Add(groupKey)) continue;

                var siblings = FindMatchingFilesInDir(dir, f =>
                {
                    var m = NumberedSplitRegex().Match(f);
                    return m.Success && m.Groups["base"].Value.Equals(basePart, StringComparison.OrdinalIgnoreCase);
                });

                var ordered = siblings
                    .Select(p => (Path: p, Num: int.Parse(NumberedSplitRegex().Match(Path.GetFileName(p)).Groups["num"].Value, CultureInfo.InvariantCulture)))
                    .OrderBy(x => x.Num)
                    .ToList();

                var missing = FindMissingSequenceParts(ordered.Select(x => x.Num).ToList(), startExpected: 1, n => $"{basePart}.{n:D3}");
                var anchor = ordered.FirstOrDefault().Path ?? fullPath;
                groups.Add(new ArchiveVolumeGroup(
                    AnchorPath: anchor,
                    AllVolumePaths: ordered.Select(x => x.Path).ToList(),
                    SuggestedSubfolderName: SanitizeSubfolderStem(StripArchiveExtensions(basePart)),
                    IsMultiVolume: ordered.Count > 1 || missing.Count > 0,
                    MissingParts: missing));
                continue;
            }

            // 3. Spanned ZIP (.z01..z99 + .zip)
            var zPartMatch = SpannedZipPartRegex().Match(fileName);
            if (zPartMatch.Success || fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var stem = zPartMatch.Success
                    ? zPartMatch.Groups["stem"].Value
                    : Path.GetFileNameWithoutExtension(fileName);
                var zipPath = Path.Combine(dir, stem + ".zip");
                var zParts = FindMatchingFilesInDir(dir, f =>
                {
                    var m = SpannedZipPartRegex().Match(f);
                    return m.Success && m.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase);
                });

                if (zParts.Count > 0)
                {
                    var groupKey = $"zspan|{dir}|{stem}";
                    if (!claimedKeys.Add(groupKey)) continue;

                    var orderedParts = zParts
                        .Select(p => (Path: p, Num: int.Parse(SpannedZipPartRegex().Match(Path.GetFileName(p)).Groups["num"].Value, CultureInfo.InvariantCulture)))
                        .OrderBy(x => x.Num)
                        .ToList();

                    var missing = FindMissingSequenceParts(orderedParts.Select(x => x.Num).ToList(), startExpected: 1, n => $"{stem}.z{n:D2}");
                    var allVols = orderedParts.Select(x => x.Path).ToList();
                    if (File.Exists(zipPath))
                    {
                        allVols.Add(zipPath);
                    }
                    else
                    {
                        missing.Add($"{stem}.zip");
                    }

                    groups.Add(new ArchiveVolumeGroup(
                        AnchorPath: File.Exists(zipPath) ? zipPath : fullPath,
                        AllVolumePaths: allVols,
                        SuggestedSubfolderName: SanitizeSubfolderStem(stem),
                        IsMultiVolume: true,
                        MissingParts: missing));
                    continue;
                }
            }

            // 4. Legacy RAR (.rar + .r00..r99)
            var rPartMatch = LegacyRarPartRegex().Match(fileName);
            if (rPartMatch.Success || fileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
            {
                var stem = rPartMatch.Success
                    ? rPartMatch.Groups["stem"].Value
                    : Path.GetFileNameWithoutExtension(fileName);
                var rarPath = Path.Combine(dir, stem + ".rar");
                var rParts = FindMatchingFilesInDir(dir, f =>
                {
                    var m = LegacyRarPartRegex().Match(f);
                    return m.Success && m.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase);
                });

                if (rParts.Count > 0)
                {
                    var groupKey = $"rleg|{dir}|{stem}";
                    if (!claimedKeys.Add(groupKey)) continue;

                    var orderedParts = rParts
                        .Select(p => (Path: p, Num: int.Parse(LegacyRarPartRegex().Match(Path.GetFileName(p)).Groups["num"].Value, CultureInfo.InvariantCulture)))
                        .OrderBy(x => x.Num)
                        .ToList();

                    var missing = FindMissingSequenceParts(orderedParts.Select(x => x.Num).ToList(), startExpected: 0, n => $"{stem}.r{n:D2}");
                    var allVols = new List<string>();
                    if (File.Exists(rarPath)) allVols.Add(rarPath);
                    else missing.Insert(0, $"{stem}.rar");
                    allVols.AddRange(orderedParts.Select(x => x.Path));

                    groups.Add(new ArchiveVolumeGroup(
                        AnchorPath: File.Exists(rarPath) ? rarPath : fullPath,
                        AllVolumePaths: allVols,
                        SuggestedSubfolderName: SanitizeSubfolderStem(stem),
                        IsMultiVolume: true,
                        MissingParts: missing));
                    continue;
                }
            }

            // 5. Standard standalone archive (including multiple independent .zip / .7z / .rar files selected together!)
            var singleKey = $"single|{fullPath}";
            if (!claimedKeys.Add(singleKey)) continue;

            groups.Add(new ArchiveVolumeGroup(
                AnchorPath: fullPath,
                AllVolumePaths: [fullPath],
                SuggestedSubfolderName: SanitizeSubfolderStem(StripArchiveExtensions(fileName)),
                IsMultiVolume: false,
                MissingParts: []));
        }

        return groups;
    }

    public static string StripArchiveExtensions(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && stem.Length > 4)
        {
            stem = stem[..^4];
        }
        return stem;
    }

    private static string SanitizeSubfolderStem(string stem) =>
        string.IsNullOrWhiteSpace(stem) ? "Extracted" : stem.Trim().TrimEnd('.');

    private static List<string> FindMatchingFilesInDir(string dir, Func<string, bool> fileNamePredicate)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return [];
        try
        {
            return Directory.EnumerateFiles(dir)
                .Where(p => fileNamePredicate(Path.GetFileName(p)))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<string> FindMissingSequenceParts(List<int> sortedNumbers, int startExpected, Func<int, string> formatMissing)
    {
        var missing = new List<string>();
        if (sortedNumbers.Count == 0) return missing;

        var present = sortedNumbers.ToHashSet();
        var maxNum = sortedNumbers[^1];
        for (var n = startExpected; n <= maxNum; n++)
        {
            if (!present.Contains(n))
            {
                missing.Add(formatMissing(n));
            }
        }
        return missing;
    }

    [GeneratedRegex(@"^(?<stem>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPartRegex();

    [GeneratedRegex(@"^(?<base>.+)\.(?<num>\d{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberedSplitRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.z(?<num>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex SpannedZipPartRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.r(?<num>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyRarPartRegex();
}
