using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Automatically detects all Windows installations (active OS + secondary Windows SSDs/partitions)
/// and builds per-drive / per-Windows-instance SourceDriveContexts with optional user folder overrides.
/// </summary>
public static class WindowsInstallationDetector
{
    private static readonly HashSet<string> ExcludedUserDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public",
        "Default",
        "Default User",
        "All Users",
        "defaultuser0",
        "WDAGUtilityAccount"
    };

    private static readonly string[] ProfileMarkers =
    [
        "AppData",
        "Documents",
        "Downloads",
        "Desktop",
        "NTUSER.DAT"
    ];

    /// <summary>
    /// Detects all Windows installations across ready fixed/removable drives (or the supplied drive roots for testing).
    /// Returns the active Windows instance first, followed by any secondary Windows user profiles found on other drives.
    /// </summary>
    public static IReadOnlyList<WindowsInstanceInfo> DetectWindowsInstances(
        IEnumerable<string>? driveRoots = null,
        string? activeSystemDriveOverride = null,
        string? activeUserNameOverride = null,
        IReadOnlyDictionary<string, string>? activeMachineTokensOverride = null)
    {
        var results = new List<WindowsInstanceInfo>();

        var activeDriveRoot = EnsureTrailingSlash(
            activeSystemDriveOverride
            ?? Path.GetPathRoot(Environment.SystemDirectory)
            ?? @"C:\");
        var activeUserName = activeUserNameOverride ?? Environment.UserName;
        var activeTokens = activeMachineTokensOverride is not null
            ? new Dictionary<string, string>(activeMachineTokensOverride, StringComparer.OrdinalIgnoreCase)
            : PathTokenizer.CaptureCurrentMachineTokens();

        var rootsToInspect = (driveRoots ?? EnumerateReadyDriveRoots())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(EnsureTrailingSlash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r.Equals(activeDriveRoot, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var driveRoot in rootsToInspect)
        {
            if (!Directory.Exists(driveRoot))
            {
                continue;
            }

            var driveLetter = driveRoot.TrimEnd('\\', '/');
            var driveChar = driveLetter.TrimEnd(':');

            if (driveRoot.Equals(activeDriveRoot, StringComparison.OrdinalIgnoreCase))
            {
                var activeProfile = activeTokens.TryGetValue("%USERPROFILE%", out var up)
                    ? up
                    : Path.Combine(driveRoot, "Users", activeUserName);
                var instanceId = BuildInstanceId(driveChar, activeUserName);

                results.Add(new WindowsInstanceInfo(
                    InstanceId: instanceId,
                    DriveRoot: driveRoot,
                    DriveLetter: driveLetter,
                    UserName: activeUserName,
                    UserProfilePath: activeProfile,
                    WindowsDirectory: Path.Combine(driveRoot, "Windows"),
                    IsActiveWindows: true,
                    DisplayLabel: $"{driveLetter} Windows ({activeUserName}) • Active",
                    DetectedTokens: activeTokens));

                // Also detect any *other* user profiles on the active drive if they exist?
                // Keep active drive focused on active user by default to avoid permission errors on other users' folders.
                continue;
            }

            // Secondary Windows detection: check for X:\Windows\System32 (or explorer.exe) and X:\Users
            var winDir = Path.Combine(driveRoot, "Windows");
            var sys32 = Path.Combine(winDir, "System32");
            var explorerExe = Path.Combine(winDir, "explorer.exe");
            var usersDir = Path.Combine(driveRoot, "Users");

            if ((!Directory.Exists(sys32) && !File.Exists(explorerExe)) || !Directory.Exists(usersDir))
            {
                continue;
            }

            foreach (var profileDir in EnumerateUserProfileDirs(usersDir))
            {
                var userName = Path.GetFileName(profileDir);
                if (string.IsNullOrWhiteSpace(userName))
                {
                    continue;
                }

                var tokens = BuildTokensForSecondaryWindows(driveRoot, profileDir);
                var instanceId = BuildInstanceId(driveChar, userName);
                results.Add(new WindowsInstanceInfo(
                    InstanceId: instanceId,
                    DriveRoot: driveRoot,
                    DriveLetter: driveLetter,
                    UserName: userName,
                    UserProfilePath: profileDir,
                    WindowsDirectory: winDir,
                    IsActiveWindows: false,
                    DisplayLabel: $"{driveLetter} Windows ({userName})",
                    DetectedTokens: tokens));
            }
        }

        return results;
    }

    /// <summary>
    /// Builds the full list of switchable SourceDriveContexts (all detected Windows instances + all non-Windows data drives).
    /// </summary>
    public static IReadOnlyList<SourceDriveContext> BuildDriveContexts(
        IReadOnlyDictionary<string, Dictionary<string, string>>? persistedOverrides = null,
        IEnumerable<string>? driveRootsOverride = null,
        string? activeSystemDriveOverride = null,
        string? activeUserNameOverride = null,
        IReadOnlyDictionary<string, string>? activeMachineTokensOverride = null)
    {
        var allRoots = (driveRootsOverride ?? EnumerateReadyDriveRoots())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(EnsureTrailingSlash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var volumeLabels = ReadVolumeLabelsSafe();
        var winInstances = DetectWindowsInstances(allRoots, activeSystemDriveOverride, activeUserNameOverride, activeMachineTokensOverride);
        var windowsRoots = winInstances
            .Select(w => w.DriveRoot)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var contexts = new List<SourceDriveContext>();

        // 1. Add all Windows instances (active first, then secondary Windows SSDs)
        foreach (var win in winInstances)
        {
            volumeLabels.TryGetValue(win.DriveRoot, out var volLabel);
            var overrides = GetOverridesForContext(persistedOverrides, win.InstanceId);

            contexts.Add(new SourceDriveContext(
                ContextId: win.InstanceId,
                Kind: win.IsActiveWindows ? DriveContextKind.ActiveWindows : DriveContextKind.SecondaryWindows,
                DriveRoot: win.DriveRoot,
                DriveLabel: win.DisplayLabel,
                VolumeLabel: volLabel,
                UserName: win.UserName,
                IsActiveWindows: win.IsActiveWindows,
                BaseTokens: win.DetectedTokens,
                CustomTokenOverrides: overrides));
        }

        // 2. Add all remaining non-Windows data drives (D:, F:, H:, T:, etc.)
        var preferredUser = activeUserNameOverride ?? Environment.UserName;
        foreach (var root in allRoots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (windowsRoots.Contains(root) || !Directory.Exists(root))
            {
                continue;
            }

            var driveLetter = root.TrimEnd('\\', '/');
            var driveChar = driveLetter.TrimEnd(':').ToLowerInvariant();
            var contextId = $"drive_{driveChar}";
            volumeLabels.TryGetValue(root, out var volLabel);
            var displayLabel = string.IsNullOrWhiteSpace(volLabel)
                ? driveLetter
                : $"{driveLetter} ({volLabel})";

            var baseTokens = ProbeConventionalFoldersOnDataDrive(root, preferredUser);
            var overrides = GetOverridesForContext(persistedOverrides, contextId);

            contexts.Add(new SourceDriveContext(
                ContextId: contextId,
                Kind: DriveContextKind.DataDrive,
                DriveRoot: root,
                DriveLabel: displayLabel,
                VolumeLabel: volLabel,
                UserName: null,
                IsActiveWindows: false,
                BaseTokens: baseTokens,
                CustomTokenOverrides: overrides));
        }

        return contexts;
    }

    public static Dictionary<string, string> BuildTokensForSecondaryWindows(string driveRoot, string userProfilePath)
    {
        var normalizedRoot = EnsureTrailingSlash(driveRoot);
        var driveLetter = normalizedRoot.TrimEnd('\\', '/');
        var profile = PathTokenizer.NormalizePath(userProfilePath);

        var documents = ResolveWithOneDriveFallback(profile, "Documents");
        var desktop = ResolveWithOneDriveFallback(profile, "Desktop");
        var pictures = ResolveWithOneDriveFallback(profile, "Pictures");
        var videos = ResolveWithOneDriveFallback(profile, "Videos");
        var downloads = Path.Combine(profile, "Downloads");
        var savedGames = Path.Combine(profile, "Saved Games");

        var publicDir = Path.Combine(normalizedRoot, "Users", "Public");
        var publicDocs = Path.Combine(publicDir, "Documents");

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%APPDATA%"] = Path.Combine(profile, "AppData", "Roaming"),
            ["%LOCALAPPDATA%"] = Path.Combine(profile, "AppData", "Local"),
            ["%LOCALLOW%"] = Path.Combine(profile, "AppData", "LocalLow"),
            ["%DOCUMENTS%"] = documents,
            ["%DESKTOP%"] = desktop,
            ["%DOWNLOADS%"] = downloads,
            ["%PICTURES%"] = pictures,
            ["%VIDEOS%"] = videos,
            ["%SAVEDGAMES%"] = savedGames,
            ["%PUBLICDOCUMENTS%"] = publicDocs,
            ["%PUBLIC%"] = publicDir,
            ["%PROGRAMFILESX86%"] = Path.Combine(normalizedRoot, "Program Files (x86)"),
            ["%PROGRAMFILES%"] = Path.Combine(normalizedRoot, "Program Files"),
            ["%PROGRAMDATA%"] = Path.Combine(normalizedRoot, "ProgramData"),
            ["%USERPROFILE%"] = profile,
            ["%SYSTEMDRIVE%"] = driveLetter
        };
    }

    /// <summary>
    /// Probes conventional relocated profile folders on a non-Windows data drive (e.g. D:\Downloads,
    /// D:\Documents, D:\Users\<user>\Downloads). Never maps %SYSTEMDRIVE% or C:\ paths on a data drive.
    /// </summary>
    public static Dictionary<string, string> ProbeConventionalFoldersOnDataDrive(string driveRoot, string? preferredUserName = null)
    {
        var root = EnsureTrailingSlash(driveRoot);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var probeSpecs = new (string Token, string[] CandidateNames)[]
        {
            ("%DOWNLOADS%", ["Downloads", "Download"]),
            ("%DOCUMENTS%", ["Documents", "My Documents"]),
            ("%DESKTOP%", ["Desktop"]),
            ("%PICTURES%", ["Pictures", "Photos"]),
            ("%VIDEOS%", ["Videos"]),
            ("%SAVEDGAMES%", ["Saved Games"])
        };

        var userRoots = new List<string>();
        var usersDir = Path.Combine(root, "Users");
        if (Directory.Exists(usersDir))
        {
            if (!string.IsNullOrWhiteSpace(preferredUserName))
            {
                var preferredDir = Path.Combine(usersDir, preferredUserName);
                if (Directory.Exists(preferredDir))
                {
                    userRoots.Add(preferredDir);
                }
            }

            foreach (var dir in EnumerateUserProfileDirs(usersDir))
            {
                if (!userRoots.Contains(dir, StringComparer.OrdinalIgnoreCase))
                {
                    userRoots.Add(dir);
                }
            }
        }

        foreach (var (token, names) in probeSpecs)
        {
            string? found = null;

            // 1. Check direct top-level folder on the drive (e.g. D:\Downloads)
            foreach (var name in names)
            {
                var direct = Path.Combine(root, name);
                if (Directory.Exists(direct))
                {
                    found = direct;
                    break;
                }
            }

            // 2. Check D:\Users\<user>\<Folder> if a user relocated folders there
            if (found is null)
            {
                foreach (var uRoot in userRoots)
                {
                    foreach (var name in names)
                    {
                        var candidate = Path.Combine(uRoot, name);
                        if (Directory.Exists(candidate))
                        {
                            found = candidate;
                            break;
                        }
                    }

                    if (found is not null)
                    {
                        break;
                    }
                }
            }

            if (found is not null)
            {
                tokens[token] = PathTokenizer.NormalizePath(found);
            }
        }

        return tokens;
    }

    public static string BuildInstanceId(string driveLetterNoColon, string userName)
    {
        var safeDrive = SanitizeSlug(driveLetterNoColon);
        var safeUser = SanitizeSlug(userName);
        return $"win_{safeDrive}_{safeUser}";
    }

    public static string BuildInstanceFolderName(SourceDriveContext context)
    {
        var driveChar = context.DriveRoot.TrimEnd('\\', '/', ':').ToUpperInvariant();
        if (context.Kind is DriveContextKind.ActiveWindows or DriveContextKind.SecondaryWindows &&
            !string.IsNullOrWhiteSpace(context.UserName))
        {
            var cleanUser = SanitizeFolderSegment(context.UserName);
            return $"Win_{driveChar}_{cleanUser}";
        }

        return $"Drive_{driveChar}";
    }

    public static IReadOnlyList<string> EnumerateReadyDriveRoots()
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
                .Select(d => d.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [@"C:\"];
        }
    }

    private static Dictionary<string, string> ReadVolumeLabelsSafe()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady)
                {
                    continue;
                }

                try
                {
                    var label = d.VolumeLabel?.Trim();
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        map[EnsureTrailingSlash(d.Name)] = label;
                    }
                }
                catch
                {
                    // Ignore volume label access error
                }
            }
        }
        catch
        {
            // Ignore drive enumeration error
        }

        return map;
    }

    private static IEnumerable<string> EnumerateUserProfileDirs(string usersDir)
    {
        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(usersDir, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });
        }
        catch
        {
            yield break;
        }

        foreach (var dir in dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(name) ||
                ExcludedUserDirectories.Contains(name) ||
                name.StartsWith("TEMP", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (LooksLikeRealUserProfile(dir))
            {
                yield return dir;
            }
        }
    }

    private static bool LooksLikeRealUserProfile(string profileDir)
    {
        foreach (var marker in ProfileMarkers)
        {
            var path = Path.Combine(profileDir, marker);
            if (Directory.Exists(path) || File.Exists(path))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveWithOneDriveFallback(string profileDir, string folderName)
    {
        var standard = Path.Combine(profileDir, folderName);
        if (Directory.Exists(standard))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(standard).Any())
                {
                    return standard;
                }
            }
            catch
            {
                return standard;
            }
        }

        var oneDrive = Path.Combine(profileDir, "OneDrive", folderName);
        if (Directory.Exists(oneDrive))
        {
            return oneDrive;
        }

        return standard;
    }

    private static Dictionary<string, string> GetOverridesForContext(
        IReadOnlyDictionary<string, Dictionary<string, string>>? persistedOverrides,
        string contextId)
    {
        if (persistedOverrides is not null &&
            persistedOverrides.TryGetValue(contextId, out var found) &&
            found is not null)
        {
            return new Dictionary<string, string>(found, StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSlash(string drive)
    {
        var trimmed = drive.Trim();
        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        return trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar;
    }

    private static string SanitizeSlug(string value)
    {
        var chars = value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var s = new string(chars);
        while (s.Contains("__", StringComparison.Ordinal))
        {
            s = s.Replace("__", "_", StringComparison.Ordinal);
        }
        return s.Trim('_');
    }

    private static string SanitizeFolderSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "User" : cleaned.Trim('_');
    }
}
