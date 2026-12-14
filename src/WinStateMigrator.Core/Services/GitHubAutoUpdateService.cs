using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.Core.Services;

/// <summary>
/// Checks GitHub Releases (EreaderSparrow/win-state-migrator) on launch, downloads newer standalone .exe builds,
/// verifies SHA-256 digest &amp; PE header integrity, and atomically swaps + restarts into the new version.
/// </summary>
public static class GitHubAutoUpdateService
{
    public static Version GetCurrentVersion()
    {
        var entryVer = Assembly.GetEntryAssembly()?.GetName().Version;
        if (entryVer is not null && (entryVer.Major > 1 || entryVer.Minor > 0 || entryVer.Build > 0))
        {
            return new Version(entryVer.Major, entryVer.Minor, Math.Max(0, entryVer.Build));
        }

        return new Version(2, 2, 0);
    }

    public static string GetCurrentVersionText()
    {
        var v = GetCurrentVersion();
        return $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    public static Version? TryParseTagVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var cleaned = tag.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0) cleaned = cleaned[..dashIdx];

        if (Version.TryParse(cleaned, out var parsed))
        {
            return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        }

        return null;
    }

    public static async Task<GitHubReleaseCheckResult> CheckForUpdatesAsync(
        string repository = "EreaderSparrow/win-state-migrator",
        CancellationToken cancellationToken = default)
    {
        var current = GetCurrentVersion();
        var currentText = $"v{current.Major}.{current.Minor}.{current.Build}";
        var apiUrl = $"https://api.github.com/repos/{repository.Trim('/')}/releases/latest";

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"WAOM/{current.Major}.{current.Minor}.{current.Build}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            LiveTerminalBus.Command($"GET {apiUrl}");
            using var resp = await http.GetAsync(apiUrl, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                return new GitHubReleaseCheckResult(
                    false, currentText, currentText, "", "", null, 0, null,
                    $"GitHub update check returned HTTP {(int)resp.StatusCode}.");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var releaseTitle = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tagName : tagName;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";

            var latestVer = TryParseTagVersion(tagName);
            if (latestVer is null)
            {
                return new GitHubReleaseCheckResult(
                    false, currentText, tagName, releaseTitle, htmlUrl, null, 0, null,
                    "No valid semantic release tag found on GitHub.");
            }

            string? downloadUrl = null;
            long assetBytes = 0;
            string? expectedSha256 = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                string? fallbackExeUrl = null;
                long fallbackBytes = 0;
                string? fallbackSha256 = null;

                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var assetName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    if (!assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                    var candidateUrl = asset.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() : null;
                    var candidateBytes = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
                    string? candidateSha256 = null;

                    if (asset.TryGetProperty("digest", out var digEl) && digEl.GetString() is string dig &&
                        dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateSha256 = dig["sha256:".Length..].Trim();
                    }

                    bool isInstaller = assetName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
                                       assetName.Contains("Installer", StringComparison.OrdinalIgnoreCase) ||
                                       assetName.Contains("Uninstall", StringComparison.OrdinalIgnoreCase);

                    if (!isInstaller)
                    {
                        downloadUrl = candidateUrl;
                        assetBytes = candidateBytes;
                        expectedSha256 = candidateSha256;
                        break;
                    }

                    fallbackExeUrl ??= candidateUrl;
                    if (fallbackBytes == 0) fallbackBytes = candidateBytes;
                    fallbackSha256 ??= candidateSha256;
                }

                if (string.IsNullOrWhiteSpace(downloadUrl))
                {
                    downloadUrl = fallbackExeUrl;
                    assetBytes = fallbackBytes;
                    expectedSha256 = fallbackSha256;
                }
            }

            var isNewer = latestVer > current && !string.IsNullOrWhiteSpace(downloadUrl);
            var latestText = $"v{latestVer.Major}.{latestVer.Minor}.{latestVer.Build}";

            var msg = isNewer
                ? $"New version {latestText} is available on GitHub (installed: {currentText})."
                : $"WAOM is up to date ({currentText}).";

            LiveTerminalBus.Info($"GitHub Auto-Update: {msg}");
            return new GitHubReleaseCheckResult(
                isNewer,
                currentText,
                latestText,
                releaseTitle,
                htmlUrl,
                downloadUrl,
                assetBytes,
                expectedSha256,
                msg);
        }
        catch (Exception ex)
        {
            var errMsg = $"GitHub update check skipped: {ex.Message}";
            LiveTerminalBus.Warn(errMsg);
            return new GitHubReleaseCheckResult(false, currentText, currentText, "", "", null, 0, null, errMsg);
        }
    }

    public static async Task<(bool Ok, string StagedFilePath, string Message)> DownloadAndVerifyUpdateAsync(
        GitHubReleaseCheckResult release,
        string? targetExePath = null,
        IProgress<double>? percentProgress = null,
        CancellationToken cancellationToken = default)
    {
        var currentExe = string.IsNullOrWhiteSpace(targetExePath) ? Environment.ProcessPath : targetExePath;
        if (string.IsNullOrWhiteSpace(currentExe) || string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
        {
            return (false, string.Empty, "Missing executable path or GitHub release asset URL.");
        }

        var stagedPath = currentExe + ".update.tmp";
        try
        {
            LiveTerminalBus.Command($"GET {release.AssetDownloadUrl}");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WinStateMigrator-AutoUpdater/1.5");

            using var resp = await http.GetAsync(release.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? release.AssetSizeBytes;
            await using (var src = await resp.Content.ReadAsStreamAsync(cancellationToken))
            await using (var dst = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int lastLoggedBucket = -1;

                while (true)
                {
                    var read = await src.ReadAsync(buffer, cancellationToken);
                    if (read <= 0) break;

                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;

                    if (totalBytes > 0)
                    {
                        var pct = (downloaded * 100.0) / totalBytes;
                        percentProgress?.Report(pct);
                        var bucket = (int)(pct / 25);
                        if (bucket > lastLoggedBucket)
                        {
                            lastLoggedBucket = bucket;
                            LiveTerminalBus.Info($"Downloading update {release.LatestVersionText}: {pct:0}% ({downloaded / (1024.0 * 1024.0):0.1} MB / {totalBytes / (1024.0 * 1024.0):0.1} MB)");
                        }
                    }
                }
            }

            // Sanity check PE header ('MZ') & minimum standalone size (> 5 MB)
            var fileInfo = new FileInfo(stagedPath);
            if (!fileInfo.Exists || fileInfo.Length < 5 * 1024 * 1024)
            {
                try { File.Delete(stagedPath); } catch { }
                return (false, string.Empty, "Downloaded update file was smaller than expected; aborted for safety.");
            }

            byte[] mz = new byte[2];
            await using (var checkFs = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                _ = await checkFs.ReadAsync(mz.AsMemory(0, 2), cancellationToken);
            }
            if (mz[0] != (byte)'M' || mz[1] != (byte)'Z')
            {
                try { File.Delete(stagedPath); } catch { }
                return (false, string.Empty, "Downloaded file did not have a valid Windows PE header; aborted.");
            }

            // Verify SHA-256 against GitHub's official asset digest when present
            if (!string.IsNullOrWhiteSpace(release.ExpectedSha256Hex))
            {
                await using var hashStream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var hashBytes = await SHA256.HashDataAsync(hashStream, cancellationToken);
                var actualHex = Convert.ToHexString(hashBytes);

                if (!actualHex.Equals(release.ExpectedSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(stagedPath); } catch { }
                    return (false, string.Empty, $"SHA-256 mismatch on downloaded update (expected {release.ExpectedSha256Hex[..12]}..., got {actualHex[..12]}...).");
                }
                LiveTerminalBus.Success($"Verified SHA-256 checksum for {release.LatestVersionText} ({actualHex[..16]}...).");
            }

            return (true, stagedPath, $"Downloaded and verified {release.LatestVersionText}.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
            return (false, string.Empty, $"Update download failed: {ex.Message}");
        }
    }

    public static bool LaunchAtomicSwapAndExit(string stagedFilePath, string? currentExeOverride = null)
    {
        var currentExe = string.IsNullOrWhiteSpace(currentExeOverride) ? Environment.ProcessPath : currentExeOverride;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(stagedFilePath))
        {
            return false;
        }

        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(Path.GetTempPath(), $"wsm_autoupdate_{pid}.ps1");

        var escapedCurrent = currentExe.Replace("'", "''");
        var escapedStaged = stagedFilePath.Replace("'", "''");
        var escapedScript = scriptPath.Replace("'", "''");

        var psScript = new StringBuilder();
        psScript.AppendLine($"Wait-Process -Id {pid} -Timeout 20 -ErrorAction SilentlyContinue");
        psScript.AppendLine("Start-Sleep -Milliseconds 400");
        psScript.AppendLine($"for ($i = 0; $i -lt 10; $i++) {{");
        psScript.AppendLine($"    try {{ Move-Item -LiteralPath '{escapedStaged}' -Destination '{escapedCurrent}' -Force -ErrorAction Stop; break }} catch {{ Start-Sleep -Milliseconds 500 }}");
        psScript.AppendLine("}");
        psScript.AppendLine($"Start-Process -FilePath '{escapedCurrent}'");
        psScript.AppendLine($"Remove-Item -LiteralPath '{escapedScript}' -Force -ErrorAction SilentlyContinue");

        File.WriteAllText(scriptPath, psScript.ToString(), Encoding.UTF8);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);

        Process.Start(psi);
        return true;
    }
}
