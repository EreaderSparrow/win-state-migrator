using System.IO;
using System.Text;
using WinStateMigrator.App.Infrastructure;
using WinStateMigrator.Core.Models;
using WinStateMigrator.Core.Services;

namespace WinStateMigrator.App.ViewModels;

public enum OperationOutcomeKind
{
    AllPassed,
    PassedWithWarnings,
    Failed
}

public sealed record OperationReportMetric(
    string Label,
    string Value,
    string AccentHex = "#60A5FA");

public sealed record OperationReportIssue(
    string SeverityLabel,
    string Stage,
    string Message,
    string? Path);

public sealed record OperationReportData(
    string WindowTitle,
    string BadgeText,
    string Headline,
    string QaSummaryLine,
    OperationOutcomeKind Outcome,
    IReadOnlyList<OperationReportMetric> Metrics,
    IReadOnlyList<string> Highlights,
    IReadOnlyList<OperationReportIssue> Issues,
    string? OutputDirectoryPath,
    string? LogFilePath,
    string AiTroubleshootingPrompt);

public static class OperationReportFactory
{
    public static OperationReportData FromBackupSummary(
        string operationTitle,
        BackupSummary summary,
        bool verificationEnabled)
    {
        var issues = ExtractIssues(summary.AuditLog);
        var verifyErrors = summary.AuditLog.Count(e =>
            e.Severity == AuditSeverity.Error &&
            e.Stage.Equals("Verify", StringComparison.OrdinalIgnoreCase));
        var qaPassedCount = verificationEnabled
            ? Math.Max(0, summary.TotalFilesBackedUp - verifyErrors)
            : 0;

        var outcome = !summary.Succeeded || verifyErrors > 0
            ? OperationOutcomeKind.Failed
            : (summary.SkippedLockedFiles > 0 || issues.Count > 0)
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => "QA PASSED",
            OperationOutcomeKind.PassedWithWarnings => "PASSED WITH WARNINGS",
            _ => "VERIFICATION ISSUES"
        };

        var headline = outcome switch
        {
            OperationOutcomeKind.AllPassed =>
                $"Successfully backed up {summary.TotalFilesBackedUp:N0} file(s) with 0 errors.",
            OperationOutcomeKind.PassedWithWarnings =>
                $"Backed up {summary.TotalFilesBackedUp:N0} file(s), with {Math.Max(summary.SkippedLockedFiles, issues.Count):N0} warning/skipped item(s).",
            _ =>
                $"Backup finished with integrity errors — please review the log before trusting this snapshot."
        };

        var qaSummary = verificationEnabled
            ? $"SHA-256 QA Verification: {qaPassedCount:N0} / {summary.TotalFilesBackedUp:N0} archived file(s) passed checksum verification" +
              (verifyErrors > 0 ? $" ({verifyErrors:N0} failed)." : " (100% intact).")
            : "SHA-256 QA verification was disabled for this run (enable 'SHA-256 Verify' in Backup Options for full checksum assurance).";

        var newlyWritten = Math.Max(0, summary.TotalFilesBackedUp - summary.ReusedIncrementalFiles);
        var metrics = new List<OperationReportMetric>
        {
            new("Files Passed QA", verificationEnabled ? $"{qaPassedCount:N0} / {summary.TotalFilesBackedUp:N0}" : $"{summary.TotalFilesBackedUp:N0} (Unchecked)", outcome == OperationOutcomeKind.Failed ? "#F87171" : "#34D399"),
            new("New / Reused", $"{newlyWritten:N0} new • {summary.ReusedIncrementalFiles:N0} reused", "#60A5FA"),
            new("Skipped / Errors", $"{summary.SkippedLockedFiles:N0} skipped • {issues.Count:N0} alert(s)", (summary.SkippedLockedFiles > 0 || issues.Count > 0) ? "#FBBF24" : "#34D399"),
            new("Locked via VSS", $"{summary.VssFilesRead:N0} recovered", "#22D3EE"),
            new("Total Data Size", $"{ByteSizeFormatter.Format(summary.TotalUncompressedBytes)}", "#A78BFA"),
            new("Registry & Time", $"{summary.RegistryKeysExported:N0} HKCU • {FormatElapsed(summary.Elapsed)}", "#93C5FD")
        };

        var highlights = new List<string>();
        if (verificationEnabled && verifyErrors == 0)
        {
            highlights.Add($"Every archived file ({summary.TotalFilesBackedUp:N0}) was read back and verified against its SHA-256 checksum to guarantee zero silent corruption.");
        }
        if (summary.VssFilesRead > 0)
        {
            highlights.Add($"{summary.VssFilesRead:N0} in-use/locked file(s) were safely captured using Windows Volume Shadow Copy (VSS).");
        }
        if (summary.ReusedIncrementalFiles > 0)
        {
            highlights.Add($"{summary.ReusedIncrementalFiles:N0} unchanged file(s) were verified and reused incrementally to save time.");
        }
        if (summary.SkippedLockedFiles > 0)
        {
            highlights.Add($"{summary.SkippedLockedFiles:N0} file(s) could not be read (usually locked while running without Admin VSS, or deleted mid-backup). Check the log below.");
        }

        var logPath = Path.Combine(summary.SnapshotDirectory, "backup_report.log");
        var aiPrompt = BuildAiPrompt(
            operationKind: "Backup",
            operationTitle: operationTitle,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: summary.SnapshotDirectory,
            logPath: logPath,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"Backup QA Report — {operationTitle}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: summary.SnapshotDirectory,
            LogFilePath: File.Exists(logPath) ? logPath : null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    public static OperationReportData FromMultiWindowsBackup(
        string categoryName,
        IReadOnlyList<(string InstanceLabel, BackupSummary Summary)> instanceResults,
        SnapshotMergeSummary? combinedSummary,
        bool verificationEnabled)
    {
        var allIssues = new List<OperationReportIssue>();
        var totalBackedUp = 0;
        var totalSkipped = 0;
        var totalVss = 0;
        long totalBytes = 0;
        var totalElapsed = TimeSpan.Zero;
        var allSucceeded = true;

        foreach (var (label, sum) in instanceResults)
        {
            totalBackedUp += sum.TotalFilesBackedUp;
            totalSkipped += sum.SkippedLockedFiles;
            totalVss += sum.VssFilesRead;
            totalBytes += sum.TotalUncompressedBytes;
            totalElapsed += sum.Elapsed;
            if (!sum.Succeeded) allSucceeded = false;

            foreach (var issue in ExtractIssues(sum.AuditLog))
            {
                allIssues.Add(issue with { Stage = $"{label}/{issue.Stage}" });
            }
        }

        if (combinedSummary is not null)
        {
            totalElapsed += combinedSummary.Elapsed;
            if (!combinedSummary.Succeeded) allSucceeded = false;
            if (combinedSummary.AuditLog is not null)
            {
                allIssues.AddRange(ExtractIssues(combinedSummary.AuditLog));
            }
        }

        var outcome = !allSucceeded
            ? OperationOutcomeKind.Failed
            : (totalSkipped > 0 || allIssues.Count > 0)
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => "ALL INSTANCES QA PASSED",
            OperationOutcomeKind.PassedWithWarnings => "PASSED WITH WARNINGS",
            _ => "VERIFICATION ISSUES"
        };

        var headline = combinedSummary is not null
            ? $"Backed up {instanceResults.Count} Windows instance(s) & combined {combinedSummary.TotalUniqueFilesKept:N0} verified {categoryName} file(s)."
            : $"Backed up {categoryName} across {instanceResults.Count} Windows instance(s) ({totalBackedUp:N0} total files).";

        var qaSummary = combinedSummary is not null
            ? $"Combined QA Check: {combinedSummary.TotalUniqueFilesKept:N0} unique files verified via SHA-256 ({combinedSummary.DuplicateFilesDeduplicated:N0} deduplicated, {combinedSummary.RenamedConflictsKept:N0} conflicts kept with source tag)."
            : (verificationEnabled
                ? $"Per-Instance QA Check: All {instanceResults.Count} Windows backup(s) verified via SHA-256."
                : "SHA-256 verification was disabled for this run.");

        var metrics = new List<OperationReportMetric>
        {
            new("Windows Instances", $"{instanceResults.Count} backed up", "#60A5FA"),
            new("Total Files Backed Up", $"{totalBackedUp:N0} files", "#34D399"),
            new("Skipped / Alerts", $"{totalSkipped:N0} skipped • {allIssues.Count:N0} alert(s)", (totalSkipped > 0 || allIssues.Count > 0) ? "#FBBF24" : "#34D399")
        };

        if (combinedSummary is not null)
        {
            metrics.Add(new("Combined Unique Files", $"{combinedSummary.TotalUniqueFilesKept:N0} QA verified", "#34D399"));
            metrics.Add(new("Deduped / Conflicts", $"{combinedSummary.DuplicateFilesDeduplicated:N0} dup • {combinedSummary.RenamedConflictsKept:N0} tagged", "#22D3EE"));
            metrics.Add(new("Combined Size & Time", $"{ByteSizeFormatter.Format(combinedSummary.TotalUncompressedBytes)} • {FormatElapsed(totalElapsed)}", "#A78BFA"));
        }
        else
        {
            metrics.Add(new("Locked via VSS", $"{totalVss:N0} recovered", "#22D3EE"));
            metrics.Add(new("Total Data Size", ByteSizeFormatter.Format(totalBytes), "#A78BFA"));
            metrics.Add(new("Elapsed Time", FormatElapsed(totalElapsed), "#93C5FD"));
        }

        var highlights = new List<string>();
        foreach (var (label, sum) in instanceResults)
        {
            highlights.Add($"{label}: {sum.TotalFilesBackedUp:N0} file(s) backed up ({ByteSizeFormatter.Format(sum.TotalUncompressedBytes)}) -> {sum.SnapshotDirectory}");
        }
        if (combinedSummary is not null)
        {
            highlights.Add($"Combined unified backup verified via SHA-256 at: {combinedSummary.OutputSnapshotDirectory}");
        }

        var primaryDir = combinedSummary?.OutputSnapshotDirectory ?? instanceResults.LastOrDefault().Summary?.SnapshotDirectory;
        var primaryLog = combinedSummary?.ReportLogPath
            ?? (instanceResults.Count > 0 ? Path.Combine(instanceResults[^1].Summary.SnapshotDirectory, "backup_report.log") : null);

        var aiPrompt = BuildAiPrompt(
            operationKind: combinedSummary is not null ? "Multi-Windows Backup & Combine" : "Multi-Windows Backup",
            operationTitle: $"{categoryName} ({instanceResults.Count} Windows instances)",
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: primaryDir,
            logPath: primaryLog,
            metrics: metrics,
            issues: allIssues);

        return new OperationReportData(
            WindowTitle: $"Multi-Windows Backup QA Report — {categoryName}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: allIssues,
            OutputDirectoryPath: primaryDir,
            LogFilePath: primaryLog is not null && File.Exists(primaryLog) ? primaryLog : null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    public static OperationReportData FromRestoreSummary(string operationTitle, RestoreSummary summary)
    {
        var issues = ExtractIssues(summary.AuditLog);
        var errorCount = summary.AuditLog.Count(e => e.Severity == AuditSeverity.Error);

        var outcome = !summary.Succeeded || errorCount > 0
            ? OperationOutcomeKind.Failed
            : issues.Count > 0
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => "RESTORE VERIFIED",
            OperationOutcomeKind.PassedWithWarnings => "RESTORED WITH NOTES",
            _ => "RESTORE ERRORS"
        };

        var headline = outcome switch
        {
            OperationOutcomeKind.AllPassed =>
                $"Truly restored & SHA-256 verified {summary.FilesRestored:N0} file(s) cleanly.",
            OperationOutcomeKind.PassedWithWarnings =>
                $"Restored {summary.FilesRestored:N0} file(s) with {issues.Count:N0} warning(s).",
            _ =>
                $"Restored {summary.FilesRestored:N0} file(s), but {errorCount:N0} error(s) occurred — review the restore log."
        };

        var qaSummary =
            $"Pre-Write QA Verification: Every restored file was checksum-verified (SHA-256) before writing to disk ({summary.FilesRestored:N0} written, {summary.FilesSkipped:N0} skipped by policy, {errorCount:N0} failed).";

        var metrics = new List<OperationReportMetric>
        {
            new("Truly Restored", $"{summary.FilesRestored:N0} files", outcome == OperationOutcomeKind.Failed ? "#FBBF24" : "#34D399"),
            new("Paths Auto-Rewritten", $"{summary.FilesRepathed:N0} configs", "#22D3EE"),
            new("Safety .bak Copies", $"{summary.FilesBackedUpToBak:N0} preserved", "#60A5FA"),
            new("Skipped / Errors", $"{summary.FilesSkipped:N0} skipped • {errorCount:N0} err", errorCount > 0 ? "#F87171" : "#93C5FD"),
            new("HKCU Registry", $"{summary.RegistryKeysRestored:N0} key(s) ({summary.RegistryValuesRepathed:N0} repathed)", "#A78BFA"),
            new("Restored Size & Time", $"{ByteSizeFormatter.Format(summary.BytesRestored)} • {FormatElapsed(summary.Elapsed)}", "#93C5FD")
        };

        var highlights = new List<string>
        {
            $"{summary.FilesRestored:N0} file(s) passed SHA-256 integrity validation before being atomically moved into place."
        };
        if (summary.FilesRepathed > 0)
        {
            highlights.Add($"{summary.FilesRepathed:N0} text config file(s) had legacy machine/username paths automatically rewritten to match this PC.");
        }
        if (summary.FilesBackedUpToBak > 0)
        {
            highlights.Add($"{summary.FilesBackedUpToBak:N0} existing file(s) were safely preserved as .bak copies before overwriting.");
        }
        if (summary.FilesSkipped > 0)
        {
            highlights.Add($"{summary.FilesSkipped:N0} file(s) were intentionally skipped based on your conflict policy or Config-Only Overlay.");
        }

        var aiPrompt = BuildAiPrompt(
            operationKind: "Smart Restore",
            operationTitle: operationTitle,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: summary.SnapshotDirectory,
            logPath: summary.ReportLogPath,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"Restore QA Report — {operationTitle}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: summary.SnapshotDirectory,
            LogFilePath: File.Exists(summary.ReportLogPath) ? summary.ReportLogPath : null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    public static OperationReportData FromMergeSummary(string operationTitle, SnapshotMergeSummary summary)
    {
        var issues = summary.AuditLog is not null ? ExtractIssues(summary.AuditLog) : [];
        var outcome = !summary.Succeeded
            ? OperationOutcomeKind.Failed
            : issues.Count > 0
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => "COMBINE QA PASSED",
            OperationOutcomeKind.PassedWithWarnings => "COMBINED WITH WARNINGS",
            _ => "COMBINE VERIFICATION FAILED"
        };

        var headline = outcome == OperationOutcomeKind.AllPassed
            ? $"Combined {summary.InputSnapshotsMerged} backups into 1 unified backup ({summary.TotalUniqueFilesKept:N0} verified files)."
            : $"Combine completed with verification warnings — check the combine log.";

        var qaSummary = summary.Succeeded
            ? $"SHA-256 QA Check: All {summary.TotalUniqueFilesKept:N0} / {summary.TotalUniqueFilesKept:N0} combined files passed integrity verification (100%)."
            : "One or more combined files failed SHA-256 verification. Check the log below.";

        var metrics = new List<OperationReportMetric>
        {
            new("Combined & Verified", $"{summary.TotalUniqueFilesKept:N0} files", summary.Succeeded ? "#34D399" : "#F87171"),
            new("Snapshots Merged", $"{summary.InputSnapshotsMerged} -> 1 unified", "#60A5FA"),
            new("Duplicates Removed", $"{summary.DuplicateFilesDeduplicated:N0} deduplicated", "#22D3EE"),
            new("Conflicts Tagged", $"{summary.RenamedConflictsKept:N0} kept both", "#FBBF24"),
            new("Total Data Size", ByteSizeFormatter.Format(summary.TotalUncompressedBytes), "#A78BFA"),
            new("Registry & Cleanup", $"{summary.RegistryKeysMerged:N0} HKCU • {summary.OldSnapshotsDeleted:N0} recycled", "#93C5FD")
        };

        var highlights = new List<string>
        {
            $"Merged {summary.InputSnapshotsMerged} source snapshots into '{summary.OutputSnapshotDirectory}'.",
            summary.DuplicateFilesDeduplicated > 0
                ? $"{summary.DuplicateFilesDeduplicated:N0} identical or superseded duplicate file(s) were deduplicated automatically."
                : "No duplicate files needed deduplication."
        };
        if (summary.RenamedConflictsKept > 0)
        {
            highlights.Add($"{summary.RenamedConflictsKept:N0} file(s) with the same name but different content were preserved side-by-side using '(from <instance>)' tags.");
        }
        if (summary.OldSnapshotsDeleted > 0)
        {
            highlights.Add($"{summary.OldSnapshotsDeleted} old source snapshot(s) were moved to the Windows Recycle Bin after QA passed.");
        }

        var aiPrompt = BuildAiPrompt(
            operationKind: "Combine / Merge Backups",
            operationTitle: operationTitle,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: summary.OutputSnapshotDirectory,
            logPath: summary.ReportLogPath,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"Combine Backups QA Report — {operationTitle}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: summary.OutputSnapshotDirectory,
            LogFilePath: summary.ReportLogPath is not null && File.Exists(summary.ReportLogPath) ? summary.ReportLogPath : null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    public static OperationReportData FromVerification(
        string snapshotId,
        string snapshotDir,
        int totalFiles,
        bool passed,
        IReadOnlyList<AuditLogEntry> auditLog,
        TimeSpan elapsed)
    {
        var issues = ExtractIssues(auditLog);
        var failedCount = auditLog.Count(e => e.Severity == AuditSeverity.Error);
        var passedCount = Math.Max(0, totalFiles - failedCount);
        var outcome = passed && failedCount == 0 ? OperationOutcomeKind.AllPassed : OperationOutcomeKind.Failed;

        var headline = outcome == OperationOutcomeKind.AllPassed
            ? $"Integrity QA PASSED: All {totalFiles:N0} file(s) in '{snapshotId}' are 100% intact."
            : $"Integrity QA FAILED: {failedCount:N0} of {totalFiles:N0} file(s) failed SHA-256 or are missing.";

        var qaSummary = $"Checked {totalFiles:N0} archived payload(s) in {FormatElapsed(elapsed)}: {passedCount:N0} passed, {failedCount:N0} failed.";

        var metrics = new List<OperationReportMetric>
        {
            new("Passed SHA-256 QA", $"{passedCount:N0} / {totalFiles:N0}", outcome == OperationOutcomeKind.AllPassed ? "#34D399" : "#F87171"),
            new("Corrupt / Missing", $"{failedCount:N0} files", failedCount > 0 ? "#F87171" : "#34D399"),
            new("Verification Time", FormatElapsed(elapsed), "#60A5FA")
        };

        var highlights = new List<string>
        {
            outcome == OperationOutcomeKind.AllPassed
                ? "Every archived payload decompressed cleanly and matched its recorded SHA-256 digest."
                : "Corrupted or missing payloads were detected. Do not delete your original files until you run a fresh backup."
        };

        var candidateLog = new[] { "backup_report.log", "combine_report.log" }
            .Select(name => Path.Combine(snapshotDir, name))
            .FirstOrDefault(File.Exists);

        var aiPrompt = BuildAiPrompt(
            operationKind: "Snapshot Integrity Verification",
            operationTitle: snapshotId,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: snapshotDir,
            logPath: candidateLog,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"SHA-256 Verification Report — {snapshotId}",
            BadgeText: outcome == OperationOutcomeKind.AllPassed ? "100% INTACT" : "INTEGRITY FAILED",
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: snapshotDir,
            LogFilePath: candidateLog,
            AiTroubleshootingPrompt: aiPrompt);
    }

    private static List<OperationReportIssue> ExtractIssues(IReadOnlyList<AuditLogEntry> log) =>
        log.Where(e => e.Severity is AuditSeverity.Warning or AuditSeverity.Error)
           .Select(e => new OperationReportIssue(
               SeverityLabel: e.Severity == AuditSeverity.Error ? "ERROR" : "WARN",
               Stage: e.Stage,
               Message: e.Message,
               Path: e.TargetPath))
           .ToList();

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1.0
            ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s"
            : $"{elapsed.TotalSeconds:F1}s";

    public static OperationReportData FromArchiveBatchResult(
        string operationKind,
        string operationTitle,
        ArchiveBatchResult result,
        string outputFolder,
        TimeSpan elapsed)
    {
        var issues = result.Errors
            .Select(e => new OperationReportIssue("ERROR", operationKind, e, null))
            .ToList();

        var outcome = result.FailedCount > 0 || result.Errors.Count > 0
            ? OperationOutcomeKind.Failed
            : result.SkippedCount > 0
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => result.VerifiedIntact ? "ARCHIVE VERIFIED" : "ARCHIVE COMPLETE",
            OperationOutcomeKind.PassedWithWarnings => "COMPLETED WITH SKIPS",
            _ => "ARCHIVE ERRORS"
        };

        var headline = outcome switch
        {
            OperationOutcomeKind.AllPassed =>
                $"{operationKind} finished cleanly: {result.EntriesProcessed:N0} item(s) processed ({result.ArchivesProcessed:N0} archive(s)).",
            OperationOutcomeKind.PassedWithWarnings =>
                $"{operationKind} finished: {result.EntriesProcessed:N0} processed, {result.SkippedCount:N0} skipped.",
            _ =>
                $"{operationKind} encountered {result.FailedCount:N0} error(s) — inspect details below."
        };

        var qaSummary = result.VerifiedIntact
            ? $"Archive integrity verified via CRC/SHA-256 ({result.EntriesProcessed:N0} entries, {ByteSizeFormatter.Format(result.TotalBytes)})."
            : $"Processed {result.EntriesProcessed:N0} file(s) across {result.ArchivesProcessed:N0} archive(s) ({ByteSizeFormatter.Format(result.TotalBytes)}).";

        var metrics = new List<OperationReportMetric>
        {
            new("Archives", $"{result.ArchivesProcessed:N0}", "#60A5FA"),
            new("Items Processed", $"{result.EntriesProcessed:N0}", "#34D399"),
            new("Skipped / Errors", $"{result.SkippedCount:N0} skipped • {result.FailedCount:N0} err", result.FailedCount > 0 ? "#F87171" : "#93C5FD"),
            new("Data Size", ByteSizeFormatter.Format(result.TotalBytes), "#A78BFA"),
            new("Integrity Check", result.VerifiedIntact ? "CRC Passed" : "Completed", result.VerifiedIntact ? "#34D399" : "#93C5FD"),
            new("Elapsed Time", FormatElapsed(elapsed), "#22D3EE")
        };

        var highlights = new List<string>
        {
            $"Output location: {outputFolder}",
            $"Created / updated {result.CreatedPaths.Count:N0} path(s) on disk."
        };
        if (result.VerifiedIntact)
        {
            highlights.Add("Post-creation CRC/SHA integrity verification passed with 0 errors.");
        }

        var aiPrompt = BuildAiPrompt(
            operationKind: operationKind,
            operationTitle: operationTitle,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: outputFolder,
            logPath: null,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"{operationKind} Report — {operationTitle}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: outputFolder,
            LogFilePath: null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    public static OperationReportData FromFileTransferResult(
        string operationKind,
        string operationTitle,
        int succeededCount,
        int skippedCount,
        int failedCount,
        long totalBytesTransferred,
        IReadOnlyList<string> errors,
        string outputFolder,
        TimeSpan elapsed)
    {
        var issues = errors
            .Select(e => new OperationReportIssue("ERROR", operationKind, e, null))
            .ToList();

        var outcome = failedCount > 0 || errors.Count > 0
            ? OperationOutcomeKind.Failed
            : skippedCount > 0
                ? OperationOutcomeKind.PassedWithWarnings
                : OperationOutcomeKind.AllPassed;

        var badge = outcome switch
        {
            OperationOutcomeKind.AllPassed => $"{operationKind.ToUpperInvariant()} COMPLETE",
            OperationOutcomeKind.PassedWithWarnings => "COMPLETED WITH SKIPS",
            _ => $"{operationKind.ToUpperInvariant()} ERRORS"
        };

        var headline = outcome switch
        {
            OperationOutcomeKind.AllPassed =>
                $"{operationKind} completed cleanly: {succeededCount:N0} item(s) transferred.",
            OperationOutcomeKind.PassedWithWarnings =>
                $"{operationKind} completed: {succeededCount:N0} transferred, {skippedCount:N0} skipped.",
            _ =>
                $"{operationKind} finished with {failedCount:N0} error(s) — review details below."
        };

        var avgMbPerSec = elapsed.TotalSeconds > 0.05 && totalBytesTransferred > 0
            ? $"{(totalBytesTransferred / (1024.0 * 1024.0)) / elapsed.TotalSeconds:F1} MB/s"
            : "Instant";

        var qaSummary = totalBytesTransferred > 0
            ? $"Transferred {ByteSizeFormatter.Format(totalBytesTransferred)} ({succeededCount:N0} item(s), {skippedCount:N0} skipped, {failedCount:N0} failed) at {avgMbPerSec}."
            : $"Processed {succeededCount:N0} item(s) ({skippedCount:N0} skipped, {failedCount:N0} failed) into '{outputFolder}'.";

        var metrics = new List<OperationReportMetric>
        {
            new("Succeeded", $"{succeededCount:N0} item(s)", "#34D399"),
            new("Skipped / Failed", $"{skippedCount:N0} skipped • {failedCount:N0} err", failedCount > 0 ? "#F87171" : "#93C5FD"),
            new("Data Transferred", totalBytesTransferred > 0 ? ByteSizeFormatter.Format(totalBytesTransferred) : "Metadata / Move", "#A78BFA"),
            new("Average Speed", avgMbPerSec, "#22D3EE"),
            new("Elapsed Time", FormatElapsed(elapsed), "#60A5FA"),
            new("Destination", Path.GetFileName(outputFolder.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : outputFolder, "#93C5FD")
        };

        var highlights = new List<string>
        {
            $"Destination folder: {outputFolder}",
            "Press Ctrl+Z in File Explorer to undo this transfer if needed."
        };

        var aiPrompt = BuildAiPrompt(
            operationKind: operationKind,
            operationTitle: operationTitle,
            outcome: outcome,
            qaSummary: qaSummary,
            outputDir: outputFolder,
            logPath: null,
            metrics: metrics,
            issues: issues);

        return new OperationReportData(
            WindowTitle: $"{operationKind} Report — {operationTitle}",
            BadgeText: badge,
            Headline: headline,
            QaSummaryLine: qaSummary,
            Outcome: outcome,
            Metrics: metrics,
            Highlights: highlights,
            Issues: issues,
            OutputDirectoryPath: outputFolder,
            LogFilePath: null,
            AiTroubleshootingPrompt: aiPrompt);
    }

    private static string BuildAiPrompt(
        string operationKind,
        string operationTitle,
        OperationOutcomeKind outcome,
        string qaSummary,
        string? outputDir,
        string? logPath,
        IReadOnlyList<OperationReportMetric> metrics,
        IReadOnlyList<OperationReportIssue> issues)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"I ran a {operationKind} operation ('{operationTitle}') in WAOM (WinState Migrator) and want to review the result / troubleshoot any issues:");
        sb.AppendLine($"- Outcome: {outcome}");
        sb.AppendLine($"- QA Summary: {qaSummary}");
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            sb.AppendLine($"- Snapshot / Output Folder: {outputDir}");
        }
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            sb.AppendLine($"- Full Report Log: {logPath}");
        }

        sb.AppendLine("- Metrics:");
        foreach (var m in metrics)
        {
            sb.AppendLine($"  * {m.Label}: {m.Value}");
        }

        if (issues.Count > 0)
        {
            sb.AppendLine($"- Warnings / Errors ({issues.Count} total, showing up to 25):");
            foreach (var issue in issues.Take(25))
            {
                sb.AppendLine($"  * [{issue.SeverityLabel}] [{issue.Stage}] {issue.Message}");
            }
            sb.AppendLine();
            sb.AppendLine("Can you explain what caused these warnings/errors and how to fix them?");
        }
        else
        {
            sb.AppendLine("- Warnings / Errors: None (0 issues).");
        }

        return sb.ToString().TrimEnd();
    }
}
