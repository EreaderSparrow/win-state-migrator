namespace WinStateMigrator.Core.Services;

/// <summary>
/// Canonical 7-category taxonomy for WinState Migrator:
/// Gaming, Software, Downloads, Documents, Desktop, Pictures, Videos.
/// Also normalizes legacy manifest category names (Profile, User Data, etc.) so older snapshots restore cleanly.
/// </summary>
public static class CategoryMapper
{
    public const string Gaming = "Gaming";
    public const string Software = "Software";
    public const string Downloads = "Downloads";
    public const string Documents = "Documents";
    public const string Desktop = "Desktop";
    public const string Pictures = "Pictures";
    public const string Videos = "Videos";

    public static readonly IReadOnlyList<string> OrderedCategories =
    [
        Gaming,
        Software,
        Downloads,
        Documents,
        Desktop,
        Pictures,
        Videos
    ];

    public static readonly IReadOnlyList<string> UserFolderCategories =
    [
        Downloads,
        Documents,
        Desktop,
        Pictures,
        Videos
    ];

    public static bool IsUserFolderCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        return category.Trim().ToLowerInvariant() switch
        {
            "downloads" or "documents" or "my documents" or "desktop" or "pictures" or "photos" or "videos" => true,
            _ => false
        };
    }

    public static bool TryGetFolderToken(string? category, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        switch (Normalize(category))
        {
            case Downloads:
                token = "%DOWNLOADS%";
                return true;
            case Documents:
                token = "%DOCUMENTS%";
                return true;
            case Desktop:
                token = "%DESKTOP%";
                return true;
            case Pictures:
                token = "%PICTURES%";
                return true;
            case Videos:
                token = "%VIDEOS%";
                return true;
            default:
                return false;
        }
    }

    public static string Normalize(string? rawCategory) => Normalize(rawCategory, tokenizedPath: null);

    public static string Normalize(string? rawCategory, string? tokenizedPath)
    {
        if (string.IsNullOrWhiteSpace(rawCategory))
        {
            return InferFromTokenizedPath(tokenizedPath) ?? Documents;
        }

        return rawCategory.Trim().ToLowerInvariant() switch
        {
            "gaming" or "game saves" or "emulators" or "mods & gaming tools" or "mods & games" => Gaming,
            "software" or "developer tools" or "browsers & comms" or "creative & utilities"
                or "creative & streaming" or "windows utilities" or "appdata configs" => Software,
            "downloads" => Downloads,
            "documents" or "my documents" => Documents,
            "desktop" => Desktop,
            "pictures" or "photos" => Pictures,
            "videos" => Videos,
            "profile" or "user profile folders" or "user data" or "root & custom folders" or "appdata & profile"
                => InferFromTokenizedPath(tokenizedPath) ?? Documents,
            _ => rawCategory.Trim()
        };
    }

    public static string? InferFromTokenizedPath(string? tokenizedPath)
    {
        if (string.IsNullOrWhiteSpace(tokenizedPath))
        {
            return null;
        }

        var trimmed = tokenizedPath.Trim();
        if (trimmed.StartsWith("%DOWNLOADS%", StringComparison.OrdinalIgnoreCase)) return Downloads;
        if (trimmed.StartsWith("%DOCUMENTS%", StringComparison.OrdinalIgnoreCase)) return Documents;
        if (trimmed.StartsWith("%DESKTOP%", StringComparison.OrdinalIgnoreCase)) return Desktop;
        if (trimmed.StartsWith("%PICTURES%", StringComparison.OrdinalIgnoreCase)) return Pictures;
        if (trimmed.StartsWith("%VIDEOS%", StringComparison.OrdinalIgnoreCase)) return Videos;
        if (trimmed.StartsWith("%SAVEDGAMES%", StringComparison.OrdinalIgnoreCase)) return Gaming;
        return null;
    }
}
