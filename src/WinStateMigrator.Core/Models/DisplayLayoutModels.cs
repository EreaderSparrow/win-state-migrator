namespace WinStateMigrator.Core.Models;

public enum IconPlacementMode
{
    ExactSavedPositions,
    ArrangeOnTargetMonitor
}

public sealed record DisplayMonitorInfo(
    int Index,
    string DeviceName,
    bool IsPrimary,
    int Left,
    int Top,
    int Width,
    int Height,
    int WorkLeft,
    int WorkTop,
    int WorkWidth,
    int WorkHeight)
{
    public string DisplayLabel => IsPrimary
        ? $"Monitor {Index} (Primary • {Width}×{Height})"
        : $"Monitor {Index} ({Width}×{Height} @ {Left},{Top})";
}

public sealed record DesktopIconPosition(
    string Name,
    int ScreenX,
    int ScreenY);

public sealed record AppWindowLayoutEntry(
    string ProcessName,
    string WindowTitle,
    int NormalLeft,
    int NormalTop,
    int NormalRight,
    int NormalBottom,
    int ShowCmd);

public sealed record DisplayLayoutProfile(
    string Id,
    string Name,
    int MonitorCount,
    string ExactTopologySignature,
    string ResolutionSignature,
    IconPlacementMode IconPlacementMode,
    int TargetMonitorIndex,
    bool RestoreIcons,
    bool RestoreWindows,
    IReadOnlyList<DesktopIconPosition> Icons,
    IReadOnlyList<AppWindowLayoutEntry> Windows,
    DateTimeOffset SavedUtc,
    DateTimeOffset? LastAppliedUtc = null);

public sealed record DisplayLayoutApplyResult(
    bool Succeeded,
    int IconsMoved,
    int TotalIconsMatched,
    int WindowsRestored,
    int TotalWindowsMatched,
    string Message);
