using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed class QaSuiteRowViewModel : ObservableObject
{
    private readonly Func<QaSuiteRowViewModel, Task> _runAction;
    private readonly Action<QaSuiteRowViewModel> _stopAction;
    private QaSuiteStatus _status = QaSuiteStatus.Idle;
    private string _summaryText = "Ready — click Run to execute live end-to-end checks inside sandbox.";
    private string _durationText = "—";
    private string _dataWrittenText = "0 B";

    public QaSuiteRowViewModel(
        QaSuiteDefinition definition,
        Func<QaSuiteRowViewModel, Task> runAction,
        Action<QaSuiteRowViewModel> stopAction)
    {
        Definition = definition;
        _runAction = runAction;
        _stopAction = stopAction;

        RunCommand = new AsyncRelayCommand(() => _runAction(this), () => Status != QaSuiteStatus.Running);
        StopCommand = new RelayCommand(() => _stopAction(this), () => Status == QaSuiteStatus.Running);
    }

    public QaSuiteDefinition Definition { get; }
    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public string Category => Definition.Category;
    public string Description => Definition.Description;

    public AsyncRelayCommand RunCommand { get; }
    public RelayCommand StopCommand { get; }

    public QaSuiteStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusBadgeBg));
                OnPropertyChanged(nameof(StatusBadgeFg));
                OnPropertyChanged(nameof(IsRunning));
                RunCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsRunning => Status == QaSuiteStatus.Running;

    public string StatusLabel => Status switch
    {
        QaSuiteStatus.Running => "RUNNING",
        QaSuiteStatus.Passed => "PASS",
        QaSuiteStatus.Failed => "FAIL",
        QaSuiteStatus.Stopped => "STOPPED",
        _ => "IDLE"
    };

    public string StatusBadgeBg => Status switch
    {
        QaSuiteStatus.Running => "#1E3A8A",
        QaSuiteStatus.Passed => "#163829",
        QaSuiteStatus.Failed => "#451A1A",
        QaSuiteStatus.Stopped => "#3F2E12",
        _ => "#252A36"
    };

    public string StatusBadgeFg => Status switch
    {
        QaSuiteStatus.Running => "#93C5FD",
        QaSuiteStatus.Passed => "#34D399",
        QaSuiteStatus.Failed => "#FCA5A5",
        QaSuiteStatus.Stopped => "#FCD34D",
        _ => "#9CA3AF"
    };

    public string SummaryText
    {
        get => _summaryText;
        set => SetProperty(ref _summaryText, value);
    }

    public string DurationText
    {
        get => _durationText;
        set => SetProperty(ref _durationText, value);
    }

    public string DataWrittenText
    {
        get => _dataWrittenText;
        set => SetProperty(ref _dataWrittenText, value);
    }

    public QaSuiteResult? LastResult { get; set; }
}

public sealed class DevQaDiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _shell;
    private readonly DevQaDiagnosticsEngine _engine = new();
    private CancellationTokenSource? _activeRunCts;
    private bool _isAnyRunning;
    private string _quotaText = "Write Budget Used: 0 B / 10.0 GB max cap (auto-cleaned after every test)";
    private double _quotaPercent;
    private string _overallBannerText = "DEV QA Diagnostics ready — run any suite individually or Run All Waves 1–6.";
    private string _lastSavedLogPath = string.Empty;

    public DevQaDiagnosticsViewModel(MainViewModel shell)
    {
        _shell = shell;
        Suites = [];
        TerminalLines = [];

        foreach (var def in DevQaDiagnosticsEngine.AllSuites)
        {
            Suites.Add(new QaSuiteRowViewModel(def, RunSingleSuiteAsync, StopSuite));
        }

        RunAllCommand = new AsyncRelayCommand(RunAllSuitesAsync, () => !IsAnyRunning, _shell.HandleUnhandledError);
        StopAllCommand = new RelayCommand(StopActiveRun, () => IsAnyRunning);
        CleanSandboxCommand = new RelayCommand(CleanSandboxNow, () => !IsAnyRunning);
        SaveAndCopyLogCommand = new RelayCommand(SaveAndCopyDiagnosticLog, () => TerminalLines.Count > 0);
        OpenLastLogCommand = new RelayCommand(OpenLastLog, () => !string.IsNullOrWhiteSpace(LastSavedLogPath) && File.Exists(LastSavedLogPath));
        ClearTerminalCommand = new RelayCommand(() =>
        {
            TerminalLines.Clear();
            SaveAndCopyLogCommand.RaiseCanExecuteChanged();
        }, () => !IsAnyRunning);

        AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] WAOM Dev QA Diagnostics initialized (Sandbox: {_engine.SandboxRoot} | Hard Cap: 10.0 GB).");
    }

    public ObservableCollection<QaSuiteRowViewModel> Suites { get; }
    public ObservableCollection<string> TerminalLines { get; }

    public AsyncRelayCommand RunAllCommand { get; }
    public RelayCommand StopAllCommand { get; }
    public RelayCommand CleanSandboxCommand { get; }
    public RelayCommand SaveAndCopyLogCommand { get; }
    public RelayCommand OpenLastLogCommand { get; }
    public RelayCommand ClearTerminalCommand { get; }

    public bool IsAnyRunning
    {
        get => _isAnyRunning;
        private set
        {
            if (SetProperty(ref _isAnyRunning, value))
            {
                RunAllCommand.RaiseCanExecuteChanged();
                StopAllCommand.RaiseCanExecuteChanged();
                CleanSandboxCommand.RaiseCanExecuteChanged();
                ClearTerminalCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string QuotaText
    {
        get => _quotaText;
        private set => SetProperty(ref _quotaText, value);
    }

    public double QuotaPercent
    {
        get => _quotaPercent;
        private set => SetProperty(ref _quotaPercent, value);
    }

    public string OverallBannerText
    {
        get => _overallBannerText;
        private set => SetProperty(ref _overallBannerText, value);
    }

    public string LastSavedLogPath
    {
        get => _lastSavedLogPath;
        private set
        {
            if (SetProperty(ref _lastSavedLogPath, value))
            {
                OpenLastLogCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task RunAllSuitesAsync()
    {
        if (IsAnyRunning) return;
        IsAnyRunning = true;
        _activeRunCts?.Dispose();
        _activeRunCts = new CancellationTokenSource();
        var ct = _activeRunCts.Token;

        OverallBannerText = "Running ALL QA Suites (Waves 1–6 + Storage Benchmark)...";
        AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] ═══ STARTING FULL QA RUN ({Suites.Count} suites, 10 GB hard cap) ═══");

        var results = new List<QaSuiteResult>();
        try
        {
            foreach (var row in Suites)
            {
                if (ct.IsCancellationRequested) break;
                var res = await ExecuteRowCoreAsync(row, ct);
                results.Add(res);
            }
        }
        finally
        {
            IsAnyRunning = false;
            RefreshQuotaDisplay();

            var passCount = Suites.Count(s => s.Status == QaSuiteStatus.Passed);
            var failCount = Suites.Count(s => s.Status == QaSuiteStatus.Failed);
            var stopCount = Suites.Count(s => s.Status == QaSuiteStatus.Stopped);

            if (results.Count > 0)
            {
                var logPath = DevQaDiagnosticsEngine.SaveDiagnosticReportLog(results, _engine.CumulativeBytesWritten);
                LastSavedLogPath = logPath;
                AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] Saved QA diagnostic report log: {logPath}");
            }

            OverallBannerText = failCount == 0 && stopCount == 0
                ? $"ALL {passCount}/{Suites.Count} QA SUITES PASSED — 0 errors! Report log saved."
                : $"QA Run finished: {passCount} passed, {failCount} failed, {stopCount} stopped — inspect terminal / log.";
        }
    }

    private async Task RunSingleSuiteAsync(QaSuiteRowViewModel row)
    {
        if (IsAnyRunning) return;
        IsAnyRunning = true;
        _activeRunCts?.Dispose();
        _activeRunCts = new CancellationTokenSource();
        var ct = _activeRunCts.Token;

        OverallBannerText = $"Running: {row.Name}...";
        try
        {
            var res = await ExecuteRowCoreAsync(row, ct);
            var allResults = Suites.Where(s => s.LastResult is not null).Select(s => s.LastResult!).ToList();
            if (allResults.Count > 0)
            {
                LastSavedLogPath = DevQaDiagnosticsEngine.SaveDiagnosticReportLog(allResults, _engine.CumulativeBytesWritten);
            }
            OverallBannerText = $"{row.Category}: {res.Status} — {res.Summary}";
        }
        finally
        {
            IsAnyRunning = false;
            RefreshQuotaDisplay();
        }
    }

    private async Task<QaSuiteResult> ExecuteRowCoreAsync(QaSuiteRowViewModel row, CancellationToken ct)
    {
        row.Status = QaSuiteStatus.Running;
        row.SummaryText = "Running live checks...";
        row.DurationText = "…";

        var result = await Task.Run(
            () => _engine.RunSuiteAsync(row.Id, line => _shell.RunOnUiThread(() => AppendTerminalLine(line)), ct),
            CancellationToken.None);

        row.LastResult = result;
        row.Status = result.Status;
        row.SummaryText = result.Summary;
        row.DurationText = $"{result.Elapsed.TotalSeconds:F2}s";
        row.DataWrittenText = DiskSpacePreflightService.FormatBytes(result.BytesWritten);
        RefreshQuotaDisplay();
        return result;
    }

    private void StopSuite(QaSuiteRowViewModel _) => StopActiveRun();

    private void StopActiveRun()
    {
        try
        {
            _activeRunCts?.Cancel();
            AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] ■ Stop requested — cancelling active QA suite & cleaning sandbox...");
        }
        catch { }
    }

    private void CleanSandboxNow()
    {
        var (files, bytes) = _engine.CleanSandbox();
        _engine.ResetQuotaCounter();
        RefreshQuotaDisplay();
        var msg = $"Cleaned QA sandbox ({files} file(s), {DiskSpacePreflightService.FormatBytes(bytes)} freed) & reset 10 GB session counter.";
        AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] 🧹 {msg}");
        OverallBannerText = msg;
    }

    private void SaveAndCopyDiagnosticLog()
    {
        var results = Suites.Where(s => s.LastResult is not null).Select(s => s.LastResult!).ToList();
        string logPath;
        if (results.Count > 0)
        {
            logPath = DevQaDiagnosticsEngine.SaveDiagnosticReportLog(results, _engine.CumulativeBytesWritten);
        }
        else
        {
            var logsDir = Path.Combine(AppSettingsService.GetAppDataRoot(), "logs");
            Directory.CreateDirectory(logsDir);
            logPath = Path.Combine(logsDir, $"waom_qa_terminal_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            File.WriteAllText(logPath, string.Join(Environment.NewLine, TerminalLines), Encoding.UTF8);
        }

        LastSavedLogPath = logPath;
        try
        {
            var content = File.ReadAllText(logPath, Encoding.UTF8);
            Clipboard.SetText(content);
            OverallBannerText = $"Saved & copied full QA report to clipboard: {Path.GetFileName(logPath)}";
            AppendTerminalLine($"[{DateTime.Now:HH:mm:ss}] 📄 Saved & copied report to clipboard ({logPath}).");
        }
        catch (Exception ex)
        {
            OverallBannerText = $"Saved report to {logPath} (clipboard unavailable: {ex.Message})";
        }
    }

    private void OpenLastLog()
    {
        try
        {
            if (File.Exists(LastSavedLogPath))
            {
                Process.Start(new ProcessStartInfo(LastSavedLogPath) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void RefreshQuotaDisplay()
    {
        var used = _engine.CumulativeBytesWritten;
        QuotaPercent = Math.Clamp((used * 100.0) / DevQaDiagnosticsEngine.MaxWriteQuotaBytes, 0, 100);
        QuotaText = $"Write Budget Used: {DiskSpacePreflightService.FormatBytes(used)} / 10.0 GB max cap (auto-cleaned after every test)";
    }

    private void AppendTerminalLine(string line)
    {
        TerminalLines.Add(line);
        if (TerminalLines.Count > 3000)
        {
            TerminalLines.RemoveAt(0);
        }
        SaveAndCopyLogCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        try { _activeRunCts?.Cancel(); _activeRunCts?.Dispose(); } catch { }
        try { _engine.CleanSandbox(); } catch { }
    }
}
