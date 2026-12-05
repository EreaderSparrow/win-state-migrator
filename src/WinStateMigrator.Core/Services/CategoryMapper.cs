namespace WinStateMigrator.Core.Services;

/// <summary>
/// Canonical 5-category taxonomy for WinState Migrator:
/// Gaming, Software, Downloads, Profile, User Data.
/// Also normalizes legacy 7/9-category manifest names so older snapshots restore cleanly.
/// </summary>
public static class CategoryMapper
{
    public const string Gaming = "Gaming";
    public const string Software = "Software";
    public const string Downloads = "Downloads";
    public const string Profile = "Profile";
    public const string UserData = "User Data";

    public static readonly IReadOnlyList<string> OrderedCategories =
    [
        Gaming,
        Software,
        Downloads,
        Profile,
        UserData
    ];

    public static string Normalize(string? rawCategory)
    {
        if (string.IsNullOrWhiteSpace(rawCategory))
        {
            return UserData;
        }

        return rawCategory.Trim().ToLowerInvariant() switch
        {
            "gaming" or "game saves" or "emulators" or "mods & gaming tools" or "mods & games" => Gaming,
            "software" or "developer tools" or "browsers & comms" or "creative & utilities"
                or "creative & streaming" or "windows utilities" or "appdata configs" => Software,
            "downloads" => Downloads,
            "profile" or "user profile folders" => Profile,
            "user data" or "root & custom folders" or "appdata & profile" => UserData,
            _ => rawCategory.Trim()
        };
    }
}
