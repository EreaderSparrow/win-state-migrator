using System.Collections.Concurrent;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// In-session directory watcher ("Watch & Auto-Restore While Open").
/// Monitors parent folders for newly installed target app directories from a loaded snapshot
/// and automatically applies their Config-Only Overlay + HKCU registry settings once detected.
/// Leaves zero background services behind when stopped or disposed.
/// </summary>
public sealed class DeferredRestoreWatcher : IDisposable
{
    private readonly SmartRestoreEngine _restoreEngine;
    private readonly TimeSpan _settleDelay;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, byte> _pendingOrCompletedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string ExpectedFullPath, string GroupKey, string DisplayName)> _targetsByExpectedPath = new(StringComparer.OrdinalIgnoreCase);

    private BackupManifest? _manifest;
    private RestoreOptions? _baseOptions;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public DeferredRestoreWatcher(
        SmartRestoreEngine? restoreEngine = null,
        TimeSpan? settleDelay = null)
    {
        _restoreEngine = restoreEngine ?? new SmartRestoreEngine();
        _settleDelay = settleDelay ?? TimeSpan.FromSeconds(2.5);
    }

    public event Action<AuditLogEntry>? AuditEvent;
    public event Action<string, RestoreSummary>? GroupAutoRestored;

    public bool IsWatching => _watchers.Count > 0;
    public int StagedTargetCount => _targetsByExpectedPath.Count;

    public int StartWatching(
        BackupManifest manifest,
        RestoreOptions baseOptions,
        IReadOnlyCollection<string> stagedGroupKeys,
        SignatureDatabase? signatureDb = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopWatching();

        _manifest = manifest;
        _baseOptions = baseOptions;
        _cts = new CancellationTokenSource();

        signatureDb ??= SignatureDatabaseLoader.Load();
        var sigById = signatureDb.Signatures.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var tokenizer = new PathTokenizer(baseOptions.CustomTargetTokens);

        var parentDirsToWatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var groupKey in stagedGroupKeys)
        {
            if (!groupKey.StartsWith("sig:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sigId = groupKey["sig:".Length..];
            if (!sigById.TryGetValue(sigId, out var sig))
            {
                continue;
            }

            foreach (var rawPath in sig.Paths)
            {
                var resolved = PathTokenizer.NormalizePath(tokenizer.Detokenize(rawPath));
                if (Directory.Exists(resolved) || File.Exists(resolved))
                {
                    continue;
                }

                // Walk upward to the closest existing ancestor directory so FileSystemWatcher can attach
                var watchRoot = FindNearestExistingAncestor(resolved);
                if (watchRoot is null)
                {
                    continue;
                }

                _targetsByExpectedPath[resolved] = (resolved, groupKey, sig.Name);
                parentDirsToWatch.Add(watchRoot);
            }
        }

        foreach (var watchDir in parentDirsToWatch)
        {
            try
            {
                var watcher = new FileSystemWatcher(watchDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName,
                    EnableRaisingEvents = true
                };

                watcher.Created += OnFileSystemEntryCreatedOrRenamed;
                watcher.Renamed += OnFileSystemEntryCreatedOrRenamed;
                _watchers.Add(watcher);
            }
            catch (Exception ex)
            {
                AuditEvent?.Invoke(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Warning,
                    "WatchMode",
                    $"Could not watch '{watchDir}': {ex.Message}",
                    watchDir));
            }
        }

        if (_targetsByExpectedPath.Count > 0)
        {
            AuditEvent?.Invoke(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Info,
                "WatchMode",
                $"Armed Watch & Auto-Restore for {_targetsByExpectedPath.Count} pending target path(s) across {_watchers.Count} parent folder(s)."));
        }

        return _targetsByExpectedPath.Count;
    }

    public void StopWatching()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Created -= OnFileSystemEntryCreatedOrRenamed;
            w.Renamed -= OnFileSystemEntryCreatedOrRenamed;
            w.Dispose();
        }

        _watchers.Clear();
        _targetsByExpectedPath.Clear();
        _pendingOrCompletedGroups.Clear();
    }

    private void OnFileSystemEntryCreatedOrRenamed(object sender, FileSystemEventArgs e)
    {
        if (_manifest is null || _baseOptions is null || _cts is null || _cts.IsCancellationRequested)
        {
            return;
        }

        string normalizedEventPath;
        try
        {
            normalizedEventPath = PathTokenizer.NormalizePath(e.FullPath);
        }
        catch
        {
            return;
        }

        foreach (var (expectedPath, target) in _targetsByExpectedPath)
        {
            if (normalizedEventPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase) ||
                normalizedEventPath.StartsWith(expectedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                if (_pendingOrCompletedGroups.TryAdd(target.GroupKey, 1))
                {
                    _ = TriggerDebouncedRestoreAsync(target.GroupKey, target.DisplayName, expectedPath, _cts.Token);
                }
            }
        }
    }

    private async Task TriggerDebouncedRestoreAsync(
        string groupKey,
        string displayName,
        string detectedPath,
        CancellationToken cancellationToken)
    {
        try
        {
            AuditEvent?.Invoke(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Info,
                "WatchMode",
                $"Detected newly installed target folder for '{displayName}'. Waiting {_settleDelay.TotalSeconds:F1}s for installer to settle...",
                detectedPath));

            await Task.Delay(_settleDelay, cancellationToken);

            if (_manifest is null || _baseOptions is null)
            {
                return;
            }

            var scopedOptions = _baseOptions with
            {
                ConfigOnlyOverlay = true,
                SelectedItemKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { groupKey }
            };

            var summary = await _restoreEngine.ExecuteRestoreAsync(_manifest, scopedOptions, null, cancellationToken);
            AuditEvent?.Invoke(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                summary.Succeeded ? AuditSeverity.Success : AuditSeverity.Warning,
                "WatchMode",
                $"Auto-restored '{displayName}' ({summary.FilesRestored} file(s), {summary.RegistryKeysRestored} registry key(s)).",
                detectedPath));

            GroupAutoRestored?.Invoke(groupKey, summary);
        }
        catch (OperationCanceledException)
        {
            // Watcher stopped
        }
        catch (Exception ex)
        {
            AuditEvent?.Invoke(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Error,
                "WatchMode",
                $"Auto-restore failed for '{displayName}': {ex.Message}",
                detectedPath));
        }
    }

    private static string? FindNearestExistingAncestor(string path)
    {
        var current = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopWatching();
    }
}
