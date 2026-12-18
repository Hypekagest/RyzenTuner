using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string TagName { get; init; } = string.Empty;
    public string ReleaseTitle { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string ReleasePageUrl { get; init; } = "https://github.com/Hypekagest/RyzenTuner/releases";
    public string DownloadUrl { get; init; } = string.Empty;
    public string AssetFileName { get; init; } = string.Empty;
    public long AssetSizeBytes { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
}

/// <summary>
/// Safe Automatic Updater backed by GitHub Releases (Hypekagest/RyzenTuner).
/// Checks latest release on startup or on demand, verifies ZIP integrity, extracts to staging,
/// replaces installed binaries cleanly via a detached PowerShell handoff after exit,
/// preserves all user profiles/settings, and automatically relaunches the new version.
/// </summary>
public sealed class AutoUpdateService
{
    public const string RepoOwner = "Hypekagest";
    public const string RepoName = "RyzenTuner";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner-AutoUpdater/5.1.10");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string GetCurrentAppVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver != null && ver.Major > 0)
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        return "5.1.10";
    }

    public static Version ParseVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new Version(0, 0, 0);
        string clean = raw.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = parts.Length > 0 && int.TryParse(parts[0], out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int n) ? n : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;
        return new Version(major, minor, patch);
    }

    public static bool IsRemoteNewer(string currentVersion, string remoteTagOrVersion)
        => ParseVersion(remoteTagOrVersion) > ParseVersion(currentVersion);

    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? string.Empty) : string.Empty;
            string name = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? tag) : tag;
            string body = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? string.Empty) : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out var hEl) ? (hEl.GetString() ?? string.Empty) : $"https://github.com/{RepoOwner}/{RepoName}/releases";

            string dlUrl = string.Empty;
            string assetName = string.Empty;
            long assetSize = 0;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string aName = a.TryGetProperty("name", out var an) ? (an.GetString() ?? string.Empty) : string.Empty;
                    string aUrl = a.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? string.Empty) : string.Empty;
                    long aSize = a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long sz) ? sz : 0;

                    if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        aUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        dlUrl = aUrl;
                        assetName = aName;
                        assetSize = aSize;
                        if (aName.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                return new UpdateCheckResult { Success = false, CurrentVersion = currentVersion, StatusMessage = "Nessuna release trovata su GitHub." };
            }

            string latestClean = ParseVersion(tag).ToString(3);
            bool newer = IsRemoteNewer(currentVersion, tag);

            return new UpdateCheckResult
            {
                Success = true,
                IsUpdateAvailable = newer && !string.IsNullOrWhiteSpace(dlUrl),
                CurrentVersion = currentVersion,
                LatestVersion = latestClean,
                TagName = tag,
                ReleaseTitle = string.IsNullOrWhiteSpace(name) ? $"RyzenTuner {tag}" : name,
                ReleaseNotes = body,
                ReleasePageUrl = htmlUrl,
                DownloadUrl = dlUrl,
                AssetFileName = assetName,
                AssetSizeBytes = assetSize,
                StatusMessage = newer
                    ? (!string.IsNullOrWhiteSpace(dlUrl)
                        ? $"🚀 Nuovo aggiornamento disponibile: v{latestClean} (installata: v{currentVersion})!"
                        : $"Nuova release v{latestClean} trovata su GitHub, ma pacchetto .zip non allegato.")
                    : $"✓ RyzenTuner è aggiornato all'ultima versione (v{currentVersion})."
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = currentVersion,
                StatusMessage = $"Errore parsing release GitHub: {ex.Message}"
            };
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        string current = GetCurrentAppVersion();
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    StatusMessage = $"Controllo aggiornamenti non riuscito (HTTP {(int)resp.StatusCode})."
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseReleaseJson(json, current);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult { Success = false, CurrentVersion = current, StatusMessage = "Controllo aggiornamenti annullato." };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                StatusMessage = $"Impossibile contattare GitHub (offline o firewall): {ex.Message}"
            };
        }
    }

    public static bool ValidateUpdateArchive(string zipPath)
    {
        if (!File.Exists(zipPath)) return false;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            bool hasExe = archive.Entries.Any(e => e.Name.Equals("RyzenTuner.exe", StringComparison.OrdinalIgnoreCase));
            bool hasDll = archive.Entries.Any(e => e.Name.Equals("RyzenTuner.dll", StringComparison.OrdinalIgnoreCase));
            return hasExe && hasDll;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildApplyUpdateScript(int parentPid, string stagingDir, string targetInstallDir, string exeName = "RyzenTuner.exe", string newVersion = "")
    {
        string safeStage = stagingDir.Replace("'", "''");
        string safeTarget = targetInstallDir.TrimEnd('\\').Replace("'", "''");
        string safeExe = exeName.Replace("'", "''");
        string safeVer = (newVersion ?? string.Empty).Replace("'", "''");

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$parentPid = {parentPid}");
        sb.AppendLine($"$stage = '{safeStage}'");
        sb.AppendLine($"$target = '{safeTarget}'");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(20)");
        sb.AppendLine("while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("    if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 300");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        sb.AppendLine("if (Test-Path $stage) {");
        sb.AppendLine("    Get-ChildItem -Path $stage -Force | ForEach-Object {");
        sb.AppendLine("        $dest = Join-Path $target $_.Name");
        sb.AppendLine("        if ($_.PSIsContainer) {");
        sb.AppendLine("            Copy-Item -Path $_.FullName -Destination $target -Recurse -Force");
        sb.AppendLine("        } else {");
        sb.AppendLine("            Copy-Item -Path $_.FullName -Destination $dest -Force");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -Path $stage -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        if (!string.IsNullOrWhiteSpace(safeVer))
        {
            sb.AppendLine("$uninstKey = 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\RyzenTuner_Hypekagest'");
            sb.AppendLine($"if (Test-Path $uninstKey) {{ Set-ItemProperty -Path $uninstKey -Name 'DisplayVersion' -Value '{safeVer}' }}");
        }
        sb.AppendLine($"$exePath = Join-Path $target '{safeExe}'");
        sb.AppendLine("if (Test-Path $exePath) { Start-Process -FilePath $exePath -WorkingDirectory $target }");
        return sb.ToString();
    }

    public async Task<(bool ReadyToRestart, string Message)> DownloadAndLaunchSelfUpdateAsync(
        UpdateCheckResult update,
        IProgress<double>? progress = null,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        if (!update.IsUpdateAvailable || string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            return (false, "Nessun aggiornamento scaricabile disponibile.");
        }

        string updatesRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RyzenTuner",
            "Updates");
        Directory.CreateDirectory(updatesRoot);

        string safeTag = string.Concat(update.TagName.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'));
        if (string.IsNullOrWhiteSpace(safeTag)) safeTag = "latest";
        string zipPath = Path.Combine(updatesRoot, $"RyzenTuner-{safeTag}.zip");
        string stageDir = Path.Combine(updatesRoot, $"staging_{safeTag}");
        string scriptPath = Path.Combine(updatesRoot, "apply_update.ps1");

        try
        {
            onStatus?.Invoke($"Download RyzenTuner {update.TagName} in corso...");
            using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner-AutoUpdater/5.1.6");
                using var resp = await dlClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long total = resp.Content.Headers.ContentLength ?? update.AssetSizeBytes;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = File.Create(zipPath);

                byte[] buffer = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (total > 0)
                    {
                        progress?.Report(Math.Clamp(readTotal * 100.0 / total, 0, 100));
                    }
                }
            }

            onStatus?.Invoke("Verifica integrità pacchetto ZIP...");
            if (!ValidateUpdateArchive(zipPath))
            {
                return (false, "Pacchetto aggiornamento non valido o danneggiato (manca RyzenTuner.exe/dll).");
            }

            onStatus?.Invoke("Estrazione file aggiornamento...");
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            ZipFile.ExtractToDirectory(zipPath, stageDir);

            // Handle single top-level folder inside ZIP if present
            string payloadDir = stageDir;
            if (!File.Exists(Path.Combine(stageDir, "RyzenTuner.exe")))
            {
                var sub = Directory.GetDirectories(stageDir).FirstOrDefault(d => File.Exists(Path.Combine(d, "RyzenTuner.exe")));
                if (sub != null) payloadDir = sub;
            }

            string targetDir = AppContext.BaseDirectory;
            string psScript = BuildApplyUpdateScript(Environment.ProcessId, payloadDir, targetDir, "RyzenTuner.exe", update.LatestVersion);
            File.WriteAllText(scriptPath, psScript, new UTF8Encoding(false));

            onStatus?.Invoke($"Avvio installazione automatica v{update.LatestVersion} e riavvio...");
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            return (true, $"Aggiornamento v{update.LatestVersion} scaricato! RyzenTuner si chiuderà per applicare i file e si riavvierà automaticamente.");
        }
        catch (OperationCanceledException)
        {
            return (false, "Download aggiornamento annullato.");
        }
        catch (Exception ex)
        {
            return (false, $"Errore durante l'aggiornamento automatico: {ex.Message}");
        }
    }
}
