namespace WinStateMigrator.Core.Services;

public enum TerminalLineKind
{
    Info,
    Command,
    Output,
    Success,
    Warning,
    Error
}

public sealed record TerminalLogLine(
    DateTimeOffset Timestamp,
    TerminalLineKind Kind,
    string Tag,
    string Text)
{
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string FormattedLine => $"[{TimeText}] [{Tag}] {Text}";
}

/// <summary>
/// Thread-safe global live terminal event bus so Core engines, external CLI processes (pnputil, winget, wuapi),
/// and ViewModels stream real-time CMD/PowerShell-style output directly to the bottom Terminal panel.
/// </summary>
public static class LiveTerminalBus
{
    public static event Action<TerminalLogLine>? LineWritten;

    public static void Write(TerminalLineKind kind, string tag, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        foreach (var rawLine in message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            LineWritten?.Invoke(new TerminalLogLine(DateTimeOffset.UtcNow, kind, tag, trimmed));
        }
    }

    public static void Command(string commandText) => Write(TerminalLineKind.Command, "CMD", $"> {commandText}");
    public static void Info(string message) => Write(TerminalLineKind.Info, "INFO", message);
    public static void Output(string stdoutLine) => Write(TerminalLineKind.Output, "OUT", stdoutLine);
    public static void Success(string message) => Write(TerminalLineKind.Success, "OK", message);
    public static void Warn(string message) => Write(TerminalLineKind.Warning, "WARN", message);
    public static void Error(string message) => Write(TerminalLineKind.Error, "ERR", message);
}
