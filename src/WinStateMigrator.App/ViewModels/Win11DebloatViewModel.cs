using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public sealed record DebloatHighlightItem(string Title, string Description);

public sealed class Win11DebloatViewModel : ObservableObject
{
    private readonly MainViewModel _shell;
    private string _statusBanner = "Ready — click the big Debloat button below to apply the standard, safe Windows 11 optimizations in 1 click.";

    public Win11DebloatViewModel(MainViewModel shell)
    {
        _shell = shell;
        Highlights = new ObservableCollection<DebloatHighlightItem>(
            Win11DebloatService.StandardDebloatHighlights.Select(h => new DebloatHighlightItem(h.Title, h.Description)));
        StepResults = [];

        RunDebloatCommand = new AsyncRelayCommand(RunDebloatAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        UndoDebloatCommand = new AsyncRelayCommand(UndoDebloatAsync, () => !_shell.IsBusy, _shell.HandleUnhandledError);
        OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);
    }

    public ObservableCollection<DebloatHighlightItem> Highlights { get; }
    public ObservableCollection<DebloatStepResult> StepResults { get; }

    public AsyncRelayCommand RunDebloatCommand { get; }
    public AsyncRelayCommand UndoDebloatCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }

    public bool IsElevated => _shell.IsElevated;

    public string StatusBanner
    {
        get => _statusBanner;
        private set => SetProperty(ref _statusBanner, value);
    }

    public void RefreshCommandStates()
    {
        RunDebloatCommand.RaiseCanExecuteChanged();
        UndoDebloatCommand.RaiseCanExecuteChanged();
    }

    private async Task RunDebloatAsync()
    {
        var adminNote = IsElevated
            ? "Running as Administrator — all system & user optimizations will be applied."
            : "Tip: You are running as Standard User. User-level tweaks & bloatware removal will run now; click 'Admin' in the sidebar first if you also want machine-wide policies (Telemetry service / HKLM).";

        var confirm = MessageBox.Show(
            $"Apply 1-Click Standard Windows 11 Debloat?\n\n" +
            "• Disables Copilot & Recall AI\n" +
            "• Disables Telemetry, Ads & Bing Start Search\n" +
            "• Disables OneDrive bloat (keeps your local files safe)\n" +
            "• Reduces background apps, Widgets & GameDVR to free RAM\n" +
            "• Removes common preinstalled bloatware apps\n\n" +
            $"{adminNote}\n\nProceed?",
            "Confirm 1-Click Win11 Debloat",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        StepResults.Clear();
        await _shell.ExecuteManagedOperationAsync("Debloating Windows 11", async token =>
        {
            var progress = new Progress<DebloatStepResult>(step =>
            {
                _shell.RunOnUiThread(() =>
                {
                    StepResults.Add(step);
                    _shell.AppendLog(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        step.Succeeded ? AuditSeverity.Success : AuditSeverity.Warning,
                        "Win11Debloat",
                        $"{step.StepName}: {step.Detail}"));
                });
            });

            var summary = await Win11DebloatService.RunOneClickDebloatAsync(progress, token);
            _shell.RunOnUiThread(() =>
            {
                StatusBanner = summary.StepsWithWarnings == 0
                    ? $"Debloat complete! {summary.StepsCompleted} optimization(s) applied cleanly & Explorer refreshed. Log saved to {summary.LogFilePath}"
                    : $"Debloat finished: {summary.StepsCompleted} succeeded, {summary.StepsWithWarnings} skipped/warning. Log saved to {summary.LogFilePath}";
            });
        });
    }

    private async Task UndoDebloatAsync()
    {
        var confirm = MessageBox.Show(
            "Revert Copilot, OneDrive, Telemetry, Widgets, Background Apps, and GameDVR policies back to Windows defaults?",
            "Undo Debloat Policies",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        StepResults.Clear();
        await _shell.ExecuteManagedOperationAsync("Restoring Windows Policy Defaults", async token =>
        {
            var progress = new Progress<DebloatStepResult>(step =>
            {
                _shell.RunOnUiThread(() => StepResults.Add(step));
            });

            var summary = await Win11DebloatService.UndoDebloatDefaultsAsync(progress, token);
            _shell.RunOnUiThread(() =>
            {
                StatusBanner = summary.Succeeded
                    ? $"Windows policy defaults restored & Explorer refreshed. Log saved to {summary.LogFilePath}"
                    : "Some machine-wide policies require Administrator privileges to revert.";
            });
        });
    }

    private static void OpenLogsFolder()
    {
        try
        {
            var dir = Win11DebloatService.GetLogsDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LiveTerminalBus.Warn($"Could not open logs folder: {ex.Message}");
        }
    }
}
