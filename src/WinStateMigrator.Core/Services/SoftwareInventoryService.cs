using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Exports installed software inventory (winget, scoop, chocolatey, and non-store Win32 Uninstall entries)
/// and supports explicit user-initiated winget batch reinstallation on a fresh Windows OS.
/// </summary>
public sealed class SoftwareInventoryService
{
    public async Task<InstalledAppsInventory> CaptureInventoryAsync(CancellationToken cancellationToken = default)
    {
        var packages = new List<PackageManagerEntry>();

        var wingetPackages = await TryExportWingetPackagesAsync(cancellationToken);
        packages.AddRange(wingetPackages);

        packages.AddRange(ScanScoopPackages());
        packages.AddRange(ScanChocolateyPackages());

        var standaloneApps = ScanUninstallRegistryEntries();

        return new InstalledAppsInventory(
            ExportedUtc: DateTimeOffset.UtcNow,
            SourceMachineName: Environment.MachineName,
            SourceUserName: Environment.UserName,
            Packages: packages
                .OrderBy(p => p.Manager, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            StandaloneApps: standaloneApps
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    public async Task<(int InstalledCount, int FailedCount)> BatchInstallWingetPackagesAsync(
        IReadOnlyList<PackageManagerEntry> selectedPackages,
        IProgress<AuditLogEntry>? auditProgress = null,
        CancellationToken cancellationToken = default)
    {
        var installed = 0;
        var failed = 0;

        foreach (var pkg in selectedPackages.Where(p => p.Manager.Equals("winget", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            auditProgress?.Report(new AuditLogEntry(
                DateTimeOffset.UtcNow,
                AuditSeverity.Info,
                "Winget",
                $"Installing {pkg.Name} ({pkg.PackageId})...",
                pkg.PackageId));

            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = $"install --id \"{pkg.PackageId}\" --exact --accept-package-agreements --accept-source-agreements --disable-interactivity",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using var process = Process.Start(psi);
                if (process is null)
                {
                    failed++;
                    auditProgress?.Report(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Error,
                        "Winget",
                        $"Failed to start winget for {pkg.PackageId}."));
                    continue;
                }

                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode == 0)
                {
                    installed++;
                    auditProgress?.Report(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Success,
                        "Winget",
                        $"Installed {pkg.Name} ({pkg.PackageId}).",
                        pkg.PackageId));
                }
                else
                {
                    failed++;
                    var err = await process.StandardError.ReadToEndAsync(cancellationToken);
                    auditProgress?.Report(new AuditLogEntry(
                        DateTimeOffset.UtcNow,
                        AuditSeverity.Warning,
                        "Winget",
                        $"winget exited with code {process.ExitCode} for {pkg.PackageId}. {err.Trim()}",
                        pkg.PackageId));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                auditProgress?.Report(new AuditLogEntry(
                    DateTimeOffset.UtcNow,
                    AuditSeverity.Error,
                    "Winget",
                    $"Error running winget for {pkg.PackageId}: {ex.Message}",
                    pkg.PackageId));
            }
        }

        return (installed, failed);
    }

    private static async Task<List<PackageManagerEntry>> TryExportWingetPackagesAsync(CancellationToken cancellationToken)
    {
        var results = new List<PackageManagerEntry>();
        var tempFile = Path.Combine(Path.GetTempPath(), $"wsm_winget_{Guid.NewGuid():N}.json");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = $"export -o \"{tempFile}\" --include-versions --accept-source-agreements --disable-interactivity",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return results;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            await proc.WaitForExitAsync(timeoutCts.Token);
            if (!File.Exists(tempFile))
            {
                return results;
            }

            await using var stream = File.OpenRead(tempFile);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (doc.RootElement.TryGetProperty("Sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
            {
                foreach (var sourceObj in sources.EnumerateArray())
                {
                    var sourceName = sourceObj.TryGetProperty("SourceDetails", out var details) &&
                                     details.TryGetProperty("Name", out var sName)
                        ? sName.GetString()
                        : "winget";

                    if (!sourceObj.TryGetProperty("Packages", out var pkgs) || pkgs.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var pkg in pkgs.EnumerateArray())
                    {
                        var id = pkg.TryGetProperty("PackageIdentifier", out var pId) ? pId.GetString() : null;
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            continue;
                        }

                        var ver = pkg.TryGetProperty("Version", out var pVer) ? pVer.GetString() ?? "" : "";
                        results.Add(new PackageManagerEntry("winget", id, id, ver, sourceName));
                    }
                }
            }
        }
        catch
        {
            // winget not installed or timed out; continue cleanly
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }

        return results;
    }

    private static List<PackageManagerEntry> ScanScoopPackages()
    {
        var results = new List<PackageManagerEntry>();
        var scoopAppsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps");
        if (!Directory.Exists(scoopAppsDir))
        {
            return results;
        }

        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(scoopAppsDir))
            {
                var appName = Path.GetFileName(appDir);
                if (appName.Equals("scoop", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var manifestPath = Path.Combine(appDir, "current", "manifest.json");
                var version = string.Empty;
                if (File.Exists(manifestPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                        if (doc.RootElement.TryGetProperty("version", out var v))
                        {
                            version = v.GetString() ?? string.Empty;
                        }
                    }
                    catch
                    {
                        // Ignore malformed manifest
                    }
                }

                results.Add(new PackageManagerEntry("scoop", appName, appName, version, "scoop"));
            }
        }
        catch
        {
            // Ignore inaccessible scoop folder
        }

        return results;
    }

    private static List<PackageManagerEntry> ScanChocolateyPackages()
    {
        var results = new List<PackageManagerEntry>();
        var chocoLib = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "lib");
        if (!Directory.Exists(chocoLib))
        {
            return results;
        }

        try
        {
            foreach (var pkgDir in Directory.EnumerateDirectories(chocoLib))
            {
                var id = Path.GetFileName(pkgDir);
                var nuspec = Directory.EnumerateFiles(pkgDir, "*.nuspec").FirstOrDefault();
                var version = string.Empty;
                var title = id;

                if (nuspec is not null)
                {
                    try
                    {
                        var xdoc = XDocument.Load(nuspec);
                        version = xdoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "version")?.Value ?? string.Empty;
                        title = xdoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value ?? id;
                    }
                    catch
                    {
                        // Ignore XML parse failure
                    }
                }

                results.Add(new PackageManagerEntry("choco", id, title, version, "chocolatey"));
            }
        }
        catch
        {
            // Ignore inaccessible choco lib
        }

        return results;
    }

    private static List<StandaloneAppEntry> ScanUninstallRegistryEntries()
    {
        var results = new Dictionary<string, StandaloneAppEntry>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var hives = new (RegistryKey Root, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (root, subKeyPath) in hives)
        {
            try
            {
                using var uninstallKey = root.OpenSubKey(subKeyPath, writable: false);
                if (uninstallKey is null)
                {
                    continue;
                }

                foreach (var childName in uninstallKey.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = uninstallKey.OpenSubKey(childName, writable: false);
                        if (appKey is null)
                        {
                            continue;
                        }

                        var systemComponent = appKey.GetValue("SystemComponent") as int?;
                        if (systemComponent == 1)
                        {
                            continue;
                        }

                        var displayName = (appKey.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            continue;
                        }

                        if (!results.ContainsKey(displayName))
                        {
                            results[displayName] = new StandaloneAppEntry(
                                DisplayName: displayName,
                                Publisher: (appKey.GetValue("Publisher") as string)?.Trim(),
                                DisplayVersion: (appKey.GetValue("DisplayVersion") as string)?.Trim(),
                                InstallLocation: (appKey.GetValue("InstallLocation") as string)?.Trim(),
                                ExecutablePath: (appKey.GetValue("DisplayIcon") as string)?.Trim('"', ' '));
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible subkey
                    }
                }
            }
            catch
            {
                // Ignore inaccessible hive
            }
        }

        return results.Values.ToList();
    }
}
