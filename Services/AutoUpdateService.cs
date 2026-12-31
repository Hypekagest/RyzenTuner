using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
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
    public string ChecksumsUrl { get; init; } = string.Empty;
    public string SignatureUrl { get; init; } = string.Empty;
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

    /// <summary>
    /// Maintainer's offline ECDSA P-256 public key (uncompressed SEC1 65-byte point 0x04 || X || Y, Base64).
    /// Used to verify checksums.txt.sig before installing any auto-update (protects users even against GitHub account compromise).
    /// </summary>
    public const string ReleaseSigningPublicKeyBase64 =
        "BEinc/vOv0InqikhCk+0H+Y3u/1j1slYrLHq0hUaHPpRsq3vcnQ9RjrAOuaSmeQmjDOjlpfQsJqJ9uM2A2iZEE8=";

    /// <summary>
    /// Trusted signing public keys (primary + optional future backup/rotation key).
    /// </summary>
    public static readonly string[] TrustedReleaseSigningPublicKeysBase64 =
    {
        ReleaseSigningPublicKeyBase64
    };

    private static readonly HttpClient Http = CreateHttpClient();
    private string? _lastReleaseEtag;
    private UpdateCheckResult? _lastCachedCheck;
    private DateTime _lastCheckUtc = DateTime.MinValue;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RyzenTuner-AutoUpdater/{GetCurrentAppVersion()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string FormatVersion(Version v)
    {
        if (v == null) return "0.0.0";
        int build = Math.Max(0, v.Build);
        return v.Revision > 0
            ? $"{v.Major}.{v.Minor}.{build}.{v.Revision}"
            : $"{v.Major}.{v.Minor}.{build}";
    }

    public static string GetCurrentAppVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plus = infoVer.IndexOf('+');
            string clean = plus >= 0 ? infoVer[..plus] : infoVer;
            var parsed = ParseVersion(clean);
            if (parsed.Major > 0) return FormatVersion(parsed);
        }
        var ver = asm.GetName().Version;
        if (ver != null && ver.Major > 0)
            return FormatVersion(ver);
        return "0.0.0";
    }

    public static Version ParseVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new Version(0, 0, 0, 0);
        string clean = raw.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = parts.Length > 0 && int.TryParse(parts[0], out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int n) ? n : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;
        int rev = parts.Length > 3 && int.TryParse(parts[3], out int r) ? r : 0;
        return new Version(major, minor, patch, rev);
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
            string rawHtmlUrl = root.TryGetProperty("html_url", out var hEl) ? (hEl.GetString() ?? string.Empty) : string.Empty;
            string htmlUrl = SecurityHelper.IsTrustedRyzenTunerReleaseUrl(rawHtmlUrl, RepoOwner, RepoName)
                ? rawHtmlUrl
                : $"https://github.com/{RepoOwner}/{RepoName}/releases";

            string dlUrl = string.Empty;
            string assetName = string.Empty;
            long assetSize = 0;
            string checksumsUrl = string.Empty;
            string signatureUrl = string.Empty;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string aName = a.TryGetProperty("name", out var an) ? (an.GetString() ?? string.Empty) : string.Empty;
                    string aUrl = a.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? string.Empty) : string.Empty;
                    long aSize = a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long sz) ? sz : 0;

                    if (!SecurityHelper.IsTrustedRyzenTunerReleaseUrl(aUrl, RepoOwner, RepoName)) continue;

                    if (aName.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = aUrl;
                    }
                    else if (aName.Equals("checksums.txt.sig", StringComparison.OrdinalIgnoreCase))
                    {
                        signatureUrl = aUrl;
                    }
                    else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(dlUrl) || aName.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                        {
                            dlUrl = aUrl;
                            assetName = aName;
                            assetSize = aSize;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                return new UpdateCheckResult { Success = false, CurrentVersion = currentVersion, StatusMessage = "Nessuna release trovata su GitHub." };
            }

            string latestClean = FormatVersion(ParseVersion(tag));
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
                ChecksumsUrl = checksumsUrl,
                SignatureUrl = signatureUrl,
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

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        string current = GetCurrentAppVersion();
        if (!forceRefresh && _lastCachedCheck != null && (DateTime.UtcNow - _lastCheckUtc).TotalSeconds < 60)
        {
            return _lastCachedCheck;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            if (!string.IsNullOrEmpty(_lastReleaseEtag))
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", _lastReleaseEtag);
            }

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified && _lastCachedCheck != null)
            {
                _lastCheckUtc = DateTime.UtcNow;
                return _lastCachedCheck;
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    StatusMessage = $"Controllo aggiornamenti non riuscito (HTTP {(int)resp.StatusCode})."
                };
            }

            if (resp.Headers.ETag != null) _lastReleaseEtag = resp.Headers.ETag.Tag;
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseReleaseJson(json, current);
            _lastCachedCheck = parsed;
            _lastCheckUtc = DateTime.UtcNow;
            return parsed;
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

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies an offline ECDSA P-256 SHA-256 signature (Base64 IEEE P1363 64-byte or ASN.1 DER)
    /// over the exact bytes of checksums.txt against the embedded maintainer public key(s).
    /// </summary>
    public static bool VerifyManifestSignature(byte[] manifestBytes, string signatureBase64, string? publicKeyBase64Override = null)
    {
        if (manifestBytes == null || manifestBytes.Length == 0 || string.IsNullOrWhiteSpace(signatureBase64))
            return false;
        try
        {
            byte[] sigBytes = Convert.FromBase64String(signatureBase64.Trim());
            if (sigBytes.Length < 64 || sigBytes.Length > 80) return false;

            IEnumerable<string> keysToTry = !string.IsNullOrWhiteSpace(publicKeyBase64Override)
                ? new[] { publicKeyBase64Override }
                : TrustedReleaseSigningPublicKeysBase64;

            foreach (string keyB64 in keysToTry)
            {
                if (string.IsNullOrWhiteSpace(keyB64)) continue;
                byte[] pubRaw = Convert.FromBase64String(keyB64.Trim());
                if (pubRaw.Length != 65 || pubRaw[0] != 0x04) continue;

                var ecParams = new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint
                    {
                        X = pubRaw[1..33],
                        Y = pubRaw[33..65]
                    }
                };

                using var ecdsa = ECDsa.Create(ecParams);
                if (sigBytes.Length == 64 &&
                    ecdsa.VerifyData(manifestBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return true;
                }
                if (ecdsa.VerifyData(manifestBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Anti-downgrade / anti-retag protection: requires a signed 'version=X.Y.Z' header inside checksums.txt
    /// and verifies it matches the GitHub release tag AND is strictly newer than the installed version.
    /// </summary>
    public static bool VerifyManifestVersionBinding(
        string checksumsManifestContent,
        string expectedReleaseTag,
        string currentInstalledVersion,
        out string signedVersion,
        out string errorMessage)
    {
        signedVersion = string.Empty;
        errorMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(checksumsManifestContent))
        {
            errorMessage = "Manifesto checksums.txt vuoto.";
            return false;
        }

        foreach (string rawLine in checksumsManifestContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("version=", StringComparison.OrdinalIgnoreCase))
            {
                signedVersion = line.Substring(8).Trim().TrimStart('v', 'V');
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(signedVersion))
        {
            errorMessage = "Manifesto firmato privo di intestazione anti-downgrade 'version=X.Y.Z'.";
            return false;
        }

        var vSigned = ParseVersion(signedVersion);
        var vTag = ParseVersion(expectedReleaseTag);
        var vCurrent = ParseVersion(currentInstalledVersion);

        if (vSigned.Major == 0 || vSigned != vTag)
        {
            errorMessage = $"Versione firmata ({vSigned}) diversa dal tag release ({vTag}) — possibile tentativo di re-tag/downgrade!";
            return false;
        }

        if (vSigned <= vCurrent)
        {
            errorMessage = $"Downgrade bloccato: versione firmata ({vSigned}) <= versione installata ({vCurrent}).";
            return false;
        }

        return true;
    }

    public static bool VerifySha256AgainstManifest(string filePath, string assetFileName, string checksumsManifestContent, out string computedHash, out string? expectedHash)
    {
        computedHash = ComputeFileSha256(filePath);
        expectedHash = null;
        if (string.IsNullOrWhiteSpace(checksumsManifestContent)) return false;

        foreach (string rawLine in checksumsManifestContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 65 || line.StartsWith("#")) continue;
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                string h = parts[0].Trim().ToLowerInvariant();
                string f = parts[^1].Trim().TrimStart('*');
                if (f.Equals(assetFileName, StringComparison.OrdinalIgnoreCase) && h.Length == 64)
                {
                    expectedHash = h;
                    return string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        return false;
    }

    public static string BuildApplyUpdateScript(
        int parentPid,
        string payloadDir,
        string targetInstallDir,
        string exeName = "RyzenTuner.exe",
        string newVersion = "",
        string cleanupRootDir = "",
        string cleanupZipPath = "",
        int? childSmuHostPid = null,
        string lockFilePath = "")
    {
        string safePayload = payloadDir.Replace("'", "''");
        string safeTarget = targetInstallDir.TrimEnd('\\').Replace("'", "''");
        string safeExe = exeName.Replace("'", "''");
        string safeVer = (newVersion ?? string.Empty).Replace("'", "''");
        string safeCleanupStage = (string.IsNullOrWhiteSpace(cleanupRootDir) ? payloadDir : cleanupRootDir).Replace("'", "''");
        string safeCleanupZip = (cleanupZipPath ?? string.Empty).Replace("'", "''");
        string safeLockPath = (string.IsNullOrWhiteSpace(lockFilePath)
            ? Path.Combine(Path.GetDirectoryName(string.IsNullOrWhiteSpace(cleanupRootDir) ? payloadDir : cleanupRootDir) ?? targetInstallDir, "_autoupdate_apply.lock")
            : lockFilePath).Replace("'", "''");
        int smuPid = childSmuHostPid ?? 0;

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$parentPid = {parentPid}");
        sb.AppendLine($"$smuHostPid = {smuPid}");
        sb.AppendLine($"$payload = '{safePayload}'");
        sb.AppendLine($"$target = '{safeTarget}'");
        sb.AppendLine($"$cleanupStage = '{safeCleanupStage}'");
        sb.AppendLine($"$cleanupZip = '{safeCleanupZip}'");
        sb.AppendLine($"$applyLockPath = '{safeLockPath}'");
        sb.AppendLine("$logPath = Join-Path (Split-Path $cleanupStage -Parent) 'update_error.log'");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(20)");
        sb.AppendLine("while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("    $mainAlive = Get-Process -Id $parentPid -ErrorAction SilentlyContinue");
        sb.AppendLine("    $smuAlive = if ($smuHostPid -gt 0) { Get-Process -Id $smuHostPid -ErrorAction SilentlyContinue } else { $null }");
        sb.AppendLine("    if (-not $mainAlive -and -not $smuAlive) { break }");
        sb.AppendLine("    if (-not $mainAlive -and $smuAlive) { $smuAlive | Stop-Process -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("    Start-Sleep -Milliseconds 300");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        // P2-09: Acquire exclusive FileStream lock inside the updater process across the ENTIRE copy/verify/rollback cycle!
        sb.AppendLine("$lockStream = $null");
        sb.AppendLine("try {");
        sb.AppendLine("    $lockDir = Split-Path $applyLockPath -Parent");
        sb.AppendLine("    if ($lockDir -and -not (Test-Path $lockDir)) { New-Item -ItemType Directory -Force -Path $lockDir | Out-Null }");
        sb.AppendLine("    $lockStream = [System.IO.File]::Open($applyLockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)");
        sb.AppendLine("} catch {");
        sb.AppendLine("    Add-Content -Path $logPath -Value \"[Lock] Concurrent update blocked: $($_.Exception.Message)\" -ErrorAction SilentlyContinue");
        sb.AppendLine("    exit 2");
        sb.AppendLine("}");
        sb.AppendLine("$backupDir = Join-Path (Split-Path $cleanupStage -Parent) ('backup_' + [Guid]::NewGuid().ToString('N'))");
        sb.AppendLine("New-Item -ItemType Directory -Force -Path $backupDir | Out-Null");
        sb.AppendLine("$copiedOk = $false");
        sb.AppendLine("$rollbackErrors = 0");
        sb.AppendLine("try {");
        sb.AppendLine("    for ($try = 1; $try -le 3; $try++) {");
        sb.AppendLine("        $addedFiles = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("        $replacedFiles = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("        try {");
        sb.AppendLine("            if (-not (Test-Path $payload)) { throw 'Payload directory missing' }");
        sb.AppendLine("            $payloadRoot = (Resolve-Path -LiteralPath $payload).Path.TrimEnd('\\') + '\\'");
        sb.AppendLine("            $allPayloadFiles = Get-ChildItem -LiteralPath $payload -Recurse -File -Force");
        sb.AppendLine("            # Phase 1: Snapshot every existing file that will be replaced into immutable backupDir");
        sb.AppendLine("            foreach ($f in $allPayloadFiles) {");
        sb.AppendLine("                $rel = $f.FullName.Substring($payloadRoot.Length)");
        sb.AppendLine("                $dest = Join-Path $target $rel");
        sb.AppendLine("                if (Test-Path -LiteralPath $dest) {");
        sb.AppendLine("                    $bak = Join-Path $backupDir $rel");
        sb.AppendLine("                    $bakParent = Split-Path $bak -Parent");
        sb.AppendLine("                    if (-not (Test-Path -LiteralPath $bakParent)) { New-Item -ItemType Directory -Force -Path $bakParent | Out-Null }");
        sb.AppendLine("                    Copy-Item -LiteralPath $dest -Destination $bak -Force");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("            # Phase 2: Copy payload files tracking addedFiles vs replacedFiles individually");
        sb.AppendLine("            foreach ($f in $allPayloadFiles) {");
        sb.AppendLine("                $rel = $f.FullName.Substring($payloadRoot.Length)");
        sb.AppendLine("                $dest = Join-Path $target $rel");
        sb.AppendLine("                $destParent = Split-Path $dest -Parent");
        sb.AppendLine("                if (-not (Test-Path -LiteralPath $destParent)) { New-Item -ItemType Directory -Force -Path $destParent | Out-Null }");
        sb.AppendLine("                $existed = Test-Path -LiteralPath $dest");
        sb.AppendLine("                Copy-Item -LiteralPath $f.FullName -Destination $dest -Force");
        sb.AppendLine("                if ($existed) { $replacedFiles.Add($rel) } else { $addedFiles.Add($rel) }");
        sb.AppendLine("            }");
        sb.AppendLine("            # Phase 3: Synchronize _install_manifest.txt ONLY after full copy verified");
        sb.AppendLine("            $manifestPath = Join-Path $target '_install_manifest.txt'");
        sb.AppendLine("            if (Test-Path -LiteralPath $manifestPath) {");
        sb.AppendLine("                $existingLines = @(Get-Content -LiteralPath $manifestPath -Encoding UTF8 -ErrorAction SilentlyContinue)");
        sb.AppendLine("                $merged = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)");
        sb.AppendLine("                foreach ($ln in $existingLines) { if ($ln) { [void]$merged.Add($ln) } }");
        sb.AppendLine("                foreach ($f in $allPayloadFiles) { [void]$merged.Add($f.FullName.Substring($payloadRoot.Length)) }");
        sb.AppendLine("                Set-Content -LiteralPath $manifestPath -Value @($merged) -Encoding UTF8");
        sb.AppendLine("            }");
        sb.AppendLine("            $copiedOk = $true; break");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            Add-Content -Path $logPath -Value \"[Try $try] Update copy failed: $($_.Exception.Message)\" -ErrorAction SilentlyContinue");
        sb.AppendLine("            # P2-09 Full Transactional Rollback: delete EVERY added file AND restore EVERY replaced file checking errors!");
        sb.AppendLine("            $rollbackErrors = 0");
        sb.AppendLine("            foreach ($rel in $addedFiles) {");
        sb.AppendLine("                try {");
        sb.AppendLine("                    $p = Join-Path $target $rel");
        sb.AppendLine("                    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }");
        sb.AppendLine("                } catch {");
        sb.AppendLine("                    $rollbackErrors++");
        sb.AppendLine("                    Add-Content -Path $logPath -Value \"[RollbackAddErr] ${rel}: $($_.Exception.Message)\" -ErrorAction SilentlyContinue");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("            foreach ($rel in $replacedFiles) {");
        sb.AppendLine("                try {");
        sb.AppendLine("                    $bak = Join-Path $backupDir $rel");
        sb.AppendLine("                    $dst = Join-Path $target $rel");
        sb.AppendLine("                    if (Test-Path -LiteralPath $bak) { Copy-Item -LiteralPath $bak -Destination $dst -Force }");
        sb.AppendLine("                } catch {");
        sb.AppendLine("                    $rollbackErrors++");
        sb.AppendLine("                    Add-Content -Path $logPath -Value \"[RollbackRestoreErr] ${rel}: $($_.Exception.Message)\" -ErrorAction SilentlyContinue");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("            if ($rollbackErrors -gt 0) { break }");
        sb.AppendLine("            Start-Sleep -Milliseconds 600");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    if ($copiedOk) {");
        sb.AppendLine("        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("        Remove-Item -LiteralPath $cleanupStage -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("        if ($cleanupZip -and (Test-Path -LiteralPath $cleanupZip)) { Remove-Item -LiteralPath $cleanupZip -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("        Remove-Item -LiteralPath $logPath -Force -ErrorAction SilentlyContinue");
        if (!string.IsNullOrWhiteSpace(safeVer))
        {
            sb.AppendLine("        $uninstKey = 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\RyzenTuner_Hypekagest'");
            sb.AppendLine($"        if (Test-Path $uninstKey) {{ Set-ItemProperty -Path $uninstKey -Name 'DisplayVersion' -Value '{safeVer}' -ErrorAction SilentlyContinue }}");
        }
        sb.AppendLine($"        $exePath = Join-Path $target '{safeExe}'");
        sb.AppendLine("        if (Test-Path -LiteralPath $exePath) { Start-Process -FilePath $exePath -WorkingDirectory $target }");
        sb.AppendLine("    } else {");
        sb.AppendLine("        # P2-09: KEEP $backupDir and $logPath INTACT on failed update/rollback so user & support can recover!");
        sb.AppendLine("        Add-Content -Path $logPath -Value \"[ABORT] Update failed (rollbackErrors=$rollbackErrors). Backup preserved at: $backupDir\" -ErrorAction SilentlyContinue");
        sb.AppendLine("    }");
        sb.AppendLine("} finally {");
        sb.AppendLine("    if ($lockStream) { $lockStream.Dispose() }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    public async Task<(bool ReadyToRestart, string Message)> DownloadAndLaunchSelfUpdateAsync(
        UpdateCheckResult update,
        IProgress<double>? progress = null,
        Action<string>? onStatus = null,
        CancellationToken ct = default,
        int? childSmuHostPid = null)
    {
        if (!update.IsUpdateAvailable || !SecurityHelper.IsTrustedRyzenTunerReleaseUrl(update.DownloadUrl, RepoOwner, RepoName))
        {
            return (false, "Nessun aggiornamento verificato dal repository ufficiale Hypekagest/RyzenTuner disponibile.");
        }

        if (!SecurityHelper.IsTrustedRyzenTunerReleaseUrl(update.ChecksumsUrl, RepoOwner, RepoName))
        {
            return (false, "Aggiornamento bloccato per sicurezza: checksums.txt SHA-256 non presente nella release ufficiale GitHub.");
        }

        if (!SecurityHelper.IsTrustedRyzenTunerReleaseUrl(update.SignatureUrl, RepoOwner, RepoName))
        {
            return (false, "Aggiornamento bloccato per sicurezza: firma crittografica offline checksums.txt.sig mancante nella release.");
        }

        // Stage inside an Admin-only ACL directory (%ProgramData%\RyzenTuner\Updates) with unique GUID nonce!
        string updatesRoot;
        try
        {
            updatesRoot = SecurityHelper.EnsureAdminOnlyStagingDirectory("Updates", requireAdminProtection: true);
        }
        catch (Exception ex)
        {
            return (false, $"Aggiornamento bloccato: la cartella di staging protetta richiede privilegi Amministratore ({ex.Message}).");
        }

        // P2-09: Async-safe cross-process exclusive FileStream lock (NO thread-affine Mutex across await ConfigureAwait(false)!)
        FileStream? updateLockStream = null;
        try
        {
            string lockPath = Path.Combine(updatesRoot, "_autoupdate.lock");
            updateLockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return (false, "Un altro aggiornamento RyzenTuner è già in corso.");
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "Impossibile acquisire il lock di aggiornamento nella cartella di staging.");
        }

        string safeTag = string.Concat(update.TagName.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'));
        if (string.IsNullOrWhiteSpace(safeTag)) safeTag = "latest";
        string nonce = Guid.NewGuid().ToString("N")[..12];
        string zipPath = Path.Combine(updatesRoot, $"RyzenTuner-{safeTag}-{nonce}.zip");
        string stageDir = Path.Combine(updatesRoot, $"staging_{safeTag}_{nonce}");

        try
        {
            onStatus?.Invoke($"Download RyzenTuner {update.TagName} in corso...");
            using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"RyzenTuner-AutoUpdater/{GetCurrentAppVersion()}");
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

            onStatus?.Invoke("Verifica firma crittografica ECDSA P-256, anti-downgrade & SHA-256...");
            // STRICT ORDER: verify offline ECDSA P-256 signature + signed version binding + SHA-256 BEFORE opening the ZIP!
            using (var sumClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
            {
                sumClient.DefaultRequestHeaders.UserAgent.ParseAdd($"RyzenTuner-AutoUpdater/{GetCurrentAppVersion()}");
                byte[] manifestBytes = await sumClient.GetByteArrayAsync(update.ChecksumsUrl, ct).ConfigureAwait(false);
                string sigBase64 = await sumClient.GetStringAsync(update.SignatureUrl, ct).ConfigureAwait(false);
                if (!VerifyManifestSignature(manifestBytes, sigBase64))
                {
                    try { File.Delete(zipPath); } catch { }
                    return (false, "Verifica firma crittografica ECDSA P-256 fallita! La release potrebbe essere stata manomessa. Aggiornamento bloccato per sicurezza.");
                }

                string manifest = Encoding.UTF8.GetString(manifestBytes);
                if (!VerifyManifestVersionBinding(manifest, update.TagName, GetCurrentAppVersion(), out _, out string verErr))
                {
                    try { File.Delete(zipPath); } catch { }
                    return (false, $"Aggiornamento bloccato (anti-downgrade): {verErr}");
                }

                if (!VerifySha256AgainstManifest(zipPath, update.AssetFileName, manifest, out string got, out string? exp))
                {
                    try { File.Delete(zipPath); } catch { }
                    return (false, $"Verifica SHA-256 fallita! Atteso: {exp ?? "non trovato"} • Calcolato: {got}. Aggiornamento annullato per sicurezza.");
                }
            }

            onStatus?.Invoke("Verifica struttura archivio ZIP verificato...");
            if (!ValidateUpdateArchive(zipPath))
            {
                try { File.Delete(zipPath); } catch { }
                return (false, "Pacchetto aggiornamento non valido o danneggiato (manca RyzenTuner.exe/dll).");
            }

            onStatus?.Invoke("Estrazione sicura file aggiornamento...");
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            Directory.CreateDirectory(stageDir);
            string fullStageRoot = Path.GetFullPath(stageDir);
            if (!fullStageRoot.EndsWith(Path.DirectorySeparatorChar)) fullStageRoot += Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    string destPath = Path.GetFullPath(Path.Combine(stageDir, entry.FullName));
                    if (!destPath.StartsWith(fullStageRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Zip-Slip rilevato nell'aggiornamento: {entry.FullName}");
                    }
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destPath);
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        entry.ExtractToFile(destPath, overwrite: true);
                    }
                }
            }

            // Handle single top-level folder inside ZIP if present
            string payloadDir = stageDir;
            if (!File.Exists(Path.Combine(stageDir, "RyzenTuner.exe")))
            {
                var sub = Directory.GetDirectories(stageDir).FirstOrDefault(d => File.Exists(Path.Combine(d, "RyzenTuner.exe")));
                if (sub != null) payloadDir = sub;
            }

            string targetDir = AppContext.BaseDirectory;
            string applyLockPath = Path.Combine(updatesRoot, "_autoupdate_apply.lock");
            string psScript = BuildApplyUpdateScript(Environment.ProcessId, payloadDir, targetDir, "RyzenTuner.exe", update.LatestVersion, stageDir, zipPath, childSmuHostPid: childSmuHostPid, lockFilePath: applyLockPath);
            string encodedPs = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

            onStatus?.Invoke($"Avvio installazione automatica v{update.LatestVersion} e riavvio...");
            Process.Start(new ProcessStartInfo
            {
                FileName = SecurityHelper.PowerShellExePath,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encodedPs}",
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
        finally
        {
            try { updateLockStream?.Dispose(); } catch { }
        }
    }
}
