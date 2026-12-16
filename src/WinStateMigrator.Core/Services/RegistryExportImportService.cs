using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Exports HKCU registry subtrees into structured manifest models (plus human-readable .reg files),
/// computes dry-run diffs, and imports values back into HKCU with automatic user-path rewriting.
/// </summary>
public sealed class RegistryExportImportService
{
    public List<ManifestRegistryKey> ExportKeyTrees(IEnumerable<DiscoveredRegistryTarget> targets)
    {
        var exported = new List<ManifestRegistryKey>();
        if (!OperatingSystem.IsWindows())
        {
            return exported;
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var subPath = DiscoveryScanner.TrimHkcuPrefix(target.KeyPath);
            if (!seenPaths.Add(subPath))
            {
                continue;
            }

            try
            {
                using var baseKey = Registry.CurrentUser.OpenSubKey(subPath, writable: false);
                if (baseKey is null)
                {
                    continue;
                }

                ExportSubKeyRecursive(baseKey, $"HKCU\\{subPath}", target.SignatureId, exported);
            }
            catch
            {
                // Ignore inaccessible registry subtree
            }
        }

        return exported;
    }

    public static void WriteRegBackupFile(string outputFilePath, IReadOnlyList<ManifestRegistryKey> keys)
    {
        if (keys.Count == 0)
        {
            return;
        }

        var dir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();

        foreach (var key in keys)
        {
            var fullKeyName = "HKEY_CURRENT_USER\\" + DiscoveryScanner.TrimHkcuPrefix(key.KeyPath);
            sb.Append('[').Append(fullKeyName).AppendLine("]");

            foreach (var val in key.Values)
            {
                var valueHeader = string.IsNullOrEmpty(val.Name)
                    ? "@"
                    : $"\"{EscapeRegString(val.Name)}\"";

                switch (val.Kind)
                {
                    case "String":
                        sb.Append(valueHeader).Append("=\"").Append(EscapeRegString(val.Data)).AppendLine("\"");
                        break;
                    case "DWord":
                        if (uint.TryParse(val.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dw))
                        {
                            sb.Append(valueHeader).AppendFormat(CultureInfo.InvariantCulture, "=dword:{0:x8}", dw).AppendLine();
                        }
                        break;
                    default:
                        sb.Append("; ").Append(valueHeader).Append(" (").Append(val.Kind).Append("): ").AppendLine(val.Data);
                        break;
                }
            }

            sb.AppendLine();
        }

        var tmpPath = outputFilePath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmpPath, sb.ToString(), Encoding.Unicode);
        File.Move(tmpPath, outputFilePath, overwrite: true);
    }

    /// <summary>
    /// Captures the current live HKCU state for every key about to be modified and writes
    /// a timestamped pre-restore undo .reg file so the user can double-click to roll back.
    /// </summary>
    public string? ExportPreRestoreUndoReg(
        IReadOnlyList<ManifestRegistryKey> keysToImport,
        string? undoDirectory = null)
    {
        if (!OperatingSystem.IsWindows() || keysToImport.Count == 0)
        {
            return null;
        }

        try
        {
            var targets = keysToImport
                .Select(k => new DiscoveredRegistryTarget(k.KeyPath, k.SignatureId, k.Values.Count))
                .ToList();
            var existingSnapshot = ExportKeyTrees(targets);
            if (existingSnapshot.Count == 0)
            {
                return null;
            }

            var dir = string.IsNullOrWhiteSpace(undoDirectory)
                ? Path.Combine(AppSettingsService.GetAppDataRoot(), "undo")
                : undoDirectory;
            Directory.CreateDirectory(dir);

            var undoPath = Path.Combine(dir, $"restore_hkcu_undo_{DateTime.Now:yyyyMMdd_HHmmss}.reg");
            WriteRegBackupFile(undoPath, existingSnapshot);
            return undoPath;
        }
        catch
        {
            return null;
        }
    }

    public List<DryRunRegistryItem> PreviewImport(
        IReadOnlyList<ManifestRegistryKey> keys,
        ContentRepather? repather,
        ConflictResolutionMode conflictMode = ConflictResolutionMode.BackupExistingToBak)
    {
        var results = new List<DryRunRegistryItem>();
        if (!OperatingSystem.IsWindows())
        {
            return results;
        }

        foreach (var entry in keys)
        {
            var subPath = DiscoveryScanner.TrimHkcuPrefix(entry.KeyPath);
            using var existingKey = Registry.CurrentUser.OpenSubKey(subPath, writable: false);

            var previewLines = new List<string>();
            var repathedCount = 0;
            var changedCount = 0;

            foreach (var val in entry.Values)
            {
                var (transformedData, wasRepathed) = TransformRegistryValueData(val, repather);
                if (wasRepathed)
                {
                    repathedCount++;
                }

                var displayName = string.IsNullOrEmpty(val.Name) ? "(Default)" : val.Name;
                if (existingKey is null)
                {
                    changedCount++;
                    previewLines.Add(wasRepathed
                        ? $"[Create + Re-path] {displayName} ({val.Kind}) -> {TruncatePreview(transformedData)}"
                        : $"[Create] {displayName} ({val.Kind})");
                }
                else
                {
                    var currentRaw = existingKey.GetValue(val.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (currentRaw is null)
                    {
                        changedCount++;
                        previewLines.Add(wasRepathed
                            ? $"[Add + Re-path] {displayName} ({val.Kind}) -> {TruncatePreview(transformedData)}"
                            : $"[Add] {displayName} ({val.Kind})");
                    }
                    else if (conflictMode == ConflictResolutionMode.SkipIfExists)
                    {
                        previewLines.Add($"[Skip (Exists)] {displayName} ({val.Kind})");
                    }
                    else
                    {
                        var existingKind = existingKey.GetValueKind(val.Name);
                        var serializedCurrent = SerializeRegistryValue(existingKind, currentRaw);
                        if (serializedCurrent is null ||
                            !string.Equals(serializedCurrent.Value.Kind, val.Kind, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(serializedCurrent.Value.Data, transformedData, StringComparison.Ordinal))
                        {
                            changedCount++;
                            previewLines.Add(wasRepathed
                                ? $"[Modify + Re-path] {displayName} ({val.Kind}) -> {TruncatePreview(transformedData)}"
                                : $"[Modify] {displayName} ({val.Kind})");
                        }
                    }
                }
            }

            var action = existingKey is null
                ? DryRunRegistryActionKind.CreateKeyOrValues
                : changedCount > 0
                    ? DryRunRegistryActionKind.UpdateExistingValues
                    : DryRunRegistryActionKind.Unchanged;

            results.Add(new DryRunRegistryItem(
                KeyPath: entry.KeyPath,
                SignatureId: entry.SignatureId,
                Action: action,
                ValueCount: entry.Values.Count,
                RepathedValueCount: repathedCount,
                PreviewChanges: previewLines));
        }

        return results;
    }

    public (int KeysRestored, int ValuesRepathed) ImportKeys(
        IReadOnlyList<ManifestRegistryKey> keys,
        ContentRepather? repather,
        Action<AuditLogEntry>? onAudit = null,
        ConflictResolutionMode conflictMode = ConflictResolutionMode.BackupExistingToBak,
        string? undoDirectory = null)
    {
        if (!OperatingSystem.IsWindows() || keys.Count == 0)
        {
            return (0, 0);
        }

        // Always export a pre-restore undo .reg snapshot of any existing keys before mutating HKCU
        var undoPath = ExportPreRestoreUndoReg(keys, undoDirectory);
        if (!string.IsNullOrWhiteSpace(undoPath))
        {
            onAudit?.Invoke(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Info,
                "Registry",
                $"Saved pre-restore HKCU undo snapshot to '{undoPath}'.",
                undoPath));
        }

        var keysRestored = 0;
        var valuesRepathed = 0;

        foreach (var entry in keys)
        {
            var subPath = DiscoveryScanner.TrimHkcuPrefix(entry.KeyPath);
            try
            {
                using var targetKey = Registry.CurrentUser.CreateSubKey(subPath, writable: true);
                if (targetKey is null)
                {
                    continue;
                }

                var writtenInKey = 0;
                var skippedInKey = 0;
                foreach (var val in entry.Values)
                {
                    if (conflictMode == ConflictResolutionMode.SkipIfExists &&
                        targetKey.GetValue(val.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not null)
                    {
                        skippedInKey++;
                        continue;
                    }

                    var (transformedData, wasRepathed) = TransformRegistryValueData(val, repather);
                    if (wasRepathed)
                    {
                        valuesRepathed++;
                    }

                    var (kind, netObj) = DeserializeRegistryValue(val.Kind, transformedData);
                    targetKey.SetValue(val.Name, netObj, kind);
                    writtenInKey++;
                }

                if (writtenInKey > 0)
                {
                    keysRestored++;
                }

                var skipSuffix = skippedInKey > 0 ? $" ({skippedInKey} skipped — already existed)" : string.Empty;
                onAudit?.Invoke(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    valuesRepathed > 0 ? AuditSeverity.Repathed : AuditSeverity.Success,
                    "Registry",
                    $"Imported {writtenInKey} value(s) into {entry.KeyPath}{skipSuffix}",
                    entry.KeyPath));
            }
            catch (Exception ex)
            {
                onAudit?.Invoke(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Warning,
                    "Registry",
                    $"Failed to import registry key {entry.KeyPath}: {ex.Message}",
                    entry.KeyPath));
            }
        }

        return (keysRestored, valuesRepathed);
    }

    private static void ExportSubKeyRecursive(
        RegistryKey key,
        string displayKeyPath,
        string? signatureId,
        List<ManifestRegistryKey> accumulator)
    {
        var values = new List<ManifestRegistryValue>();
        foreach (var valueName in key.GetValueNames())
        {
            try
            {
                var kind = key.GetValueKind(valueName);
                var rawData = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (rawData is null)
                {
                    continue;
                }

                var serialized = SerializeRegistryValue(kind, rawData);
                if (serialized is not null)
                {
                    values.Add(new ManifestRegistryValue(valueName, serialized.Value.Kind, serialized.Value.Data));
                }
            }
            catch
            {
                // Skip unreadable value
            }
        }

        // Always record the key even if empty when at leaf, or when it has values
        if (values.Count > 0 || key.SubKeyCount == 0)
        {
            accumulator.Add(new ManifestRegistryKey(displayKeyPath, signatureId, values));
        }

        foreach (var subName in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(subName, writable: false);
                if (child is not null)
                {
                    ExportSubKeyRecursive(child, $"{displayKeyPath}\\{subName}", signatureId, accumulator);
                }
            }
            catch
            {
                // Skip inaccessible subkey
            }
        }
    }

    private static (string Kind, string Data)? SerializeRegistryValue(RegistryValueKind kind, object rawData)
    {
        return kind switch
        {
            RegistryValueKind.String => ("String", rawData.ToString() ?? string.Empty),
            RegistryValueKind.ExpandString => ("ExpandString", rawData.ToString() ?? string.Empty),
            RegistryValueKind.DWord => ("DWord", unchecked((uint)Convert.ToInt32(rawData, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => ("QWord", unchecked((ulong)Convert.ToInt64(rawData, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.Binary when rawData is byte[] bytes => ("Binary", Convert.ToBase64String(bytes)),
            RegistryValueKind.MultiString when rawData is string[] arr => ("MultiString", JsonSerializer.Serialize(arr)),
            _ => null
        };
    }

    private static (RegistryValueKind Kind, object Value) DeserializeRegistryValue(string kindStr, string data)
    {
        return kindStr switch
        {
            "String" => (RegistryValueKind.String, data),
            "ExpandString" => (RegistryValueKind.ExpandString, data),
            "DWord" => (RegistryValueKind.DWord, unchecked((int)uint.Parse(data, CultureInfo.InvariantCulture))),
            "QWord" => (RegistryValueKind.QWord, unchecked((long)ulong.Parse(data, CultureInfo.InvariantCulture))),
            "Binary" => (RegistryValueKind.Binary, Convert.FromBase64String(data)),
            "MultiString" => (RegistryValueKind.MultiString, JsonSerializer.Deserialize<string[]>(data) ?? []),
            _ => (RegistryValueKind.String, data)
        };
    }

    private static (string Data, bool WasRepathed) TransformRegistryValueData(
        ManifestRegistryValue val,
        ContentRepather? repather)
    {
        if (repather is null || !repather.HasMappings)
        {
            return (val.Data, false);
        }

        if (val.Kind is "String" or "ExpandString")
        {
            return repather.RewriteRegistryString(val.Data);
        }

        if (val.Kind == "MultiString")
        {
            var items = JsonSerializer.Deserialize<string[]>(val.Data) ?? [];
            var anyChanged = false;
            for (var i = 0; i < items.Length; i++)
            {
                var (rewritten, changed) = repather.RewriteRegistryString(items[i]);
                if (changed)
                {
                    items[i] = rewritten;
                    anyChanged = true;
                }
            }

            return anyChanged ? (JsonSerializer.Serialize(items), true) : (val.Data, false);
        }

        return (val.Data, false);
    }

    private static string EscapeRegString(string input) =>
        input.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string TruncatePreview(string input) =>
        input.Length <= 80 ? input : input[..77] + "...";
}
