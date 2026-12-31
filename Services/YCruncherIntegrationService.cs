using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class YCruncherPresetOption
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string ArgumentsTemplate { get; init; }
    public required string Description { get; init; }
    public override string ToString() => DisplayName;
}

public sealed class YCruncherInstallResult
{
    public bool Success { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 1-Click Guided y-cruncher Integration Service (CoreCycler-class per-core CO certification).
/// Auto-detects installed y-cruncher.exe, provides curated VT3/BBP/N63/KAG presets with zero CLI guesswork,
/// safely extracts downloaded archives (Zip-Slip protected), and supports 1-click official release fetching.
/// </summary>
public sealed class YCruncherIntegrationService
{
    public const string OfficialHomepageUrl = "https://www.numberworld.org/y-cruncher/";
    public const string GitHubReleasesApiUrl = "https://api.github.com/repos/Mysticial/y-cruncher/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RyzenTuner/{AutoUpdateService.GetCurrentAppVersion()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static IReadOnlyList<YCruncherPresetOption> Presets { get; } = new List<YCruncherPresetOption>
    {
        new()
        {
            Id = "vt3",
            DisplayName = "VT3 — IMC / Cache / Transients (Consigliato CoreCycler)",
            ArgumentsTemplate = "skip-warnings stress -TL:{seconds} VT3",
            Description = "Test ad altissima sensibilità per Curve Optimizer negativo, cache L3 e IMC (standard CoreCycler)."
        },
        new()
        {
            Id = "n63",
            DisplayName = "N63 — Heavy FFT + Cache (stile Prime95)",
            ArgumentsTemplate = "skip-warnings stress -TL:{seconds} N63",
            Description = "FFT estremo a singola precisione/doppia precisione: cattura errori silenti FP/FMA in pochi secondi."
        },
        new()
        {
            Id = "bbp",
            DisplayName = "BBP — AVX2 / FMA3 Peak Power & Clock Stretch",
            ArgumentsTemplate = "skip-warnings stress -TL:{seconds} BBP",
            Description = "Satura la pipeline AVX2/FMA3 portando al limite la curva V/F e scoprendo il Clock Stretching."
        },
        new()
        {
            Id = "kag",
            DisplayName = "KAG — Kaguya Extreme (Zen 4 / Zen 5)",
            ArgumentsTemplate = "skip-warnings stress -TL:{seconds} KAG",
            Description = "Carico misto estremo particolarmente severo su Ryzen 7000 e Ryzen 9000."
        },
        new()
        {
            Id = "cycle247",
            DisplayName = "Mix 24/7 — BKT + VT3 + N63 (Certificazione Completa)",
            ArgumentsTemplate = "skip-warnings stress -TL:{seconds} BKT VT3 N63",
            Description = "Alterna automaticamente transitori, cache/IMC e FFT per certificazione 24/7 totale."
        }
    };

    public string ManagedToolsDirectory { get; }

    public YCruncherIntegrationService(string? customToolsDir = null)
    {
        ManagedToolsDirectory = customToolsDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RyzenTuner",
            "Tools",
            "y-cruncher");
    }

    public string? DetectInstalledExecutable()
    {
        var searchRoots = new List<string>
        {
            ManagedToolsDirectory,
            Path.Combine(AppContext.BaseDirectory, "Modules", "y-cruncher"),
            Path.Combine(AppContext.BaseDirectory, "Tools", "y-cruncher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "y-cruncher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };

        foreach (string root in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                string direct = Path.Combine(root, "y-cruncher.exe");
                if (File.Exists(direct)) return direct;

                foreach (string sub in Directory.EnumerateDirectories(root, "*y-cruncher*", SearchOption.TopDirectoryOnly))
                {
                    string nested = Path.Combine(sub, "y-cruncher.exe");
                    if (File.Exists(nested)) return nested;
                }
            }
            catch
            {
                // Ignore inaccessible paths
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts a downloaded official y-cruncher .zip archive safely into ManagedToolsDirectory
    /// with strict Zip-Slip canonical path validation.
    /// </summary>
    public YCruncherInstallResult InstallFromLocalZip(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new YCruncherInstallResult { Success = false, Message = "Archivio ZIP y-cruncher non trovato." };
        }

        try
        {
            Directory.CreateDirectory(ManagedToolsDirectory);
            string fullDestRoot = Path.GetFullPath(ManagedToolsDirectory);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar)) fullDestRoot += Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            bool foundExe = false;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                string safeTarget = Path.GetFullPath(Path.Combine(fullDestRoot, entry.FullName));
                if (!safeTarget.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return new YCruncherInstallResult { Success = false, Message = "⚠ Archivio rifiutato: rilevato percorso Zip-Slip non sicuro." };
                }

                string? parent = Path.GetDirectoryName(safeTarget);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(safeTarget, overwrite: true);
                if (entry.Name.Equals("y-cruncher.exe", StringComparison.OrdinalIgnoreCase))
                    foundExe = true;
            }

            string? exe = DetectInstalledExecutable();
            if (!foundExe || string.IsNullOrWhiteSpace(exe))
            {
                return new YCruncherInstallResult { Success = false, Message = "L'archivio ZIP selezionato non contiene y-cruncher.exe." };
            }

            return new YCruncherInstallResult
            {
                Success = true,
                ExecutablePath = exe,
                Message = $"✓ y-cruncher installato e pronto in {exe}"
            };
        }
        catch (Exception ex)
        {
            return new YCruncherInstallResult { Success = false, Message = $"Errore estrazione y-cruncher: {ex.Message}" };
        }
    }

    /// <summary>
    /// Attempts 1-click HTTPS download of the official Windows x64 y-cruncher archive from GitHub Releases;
    /// if upstream only provides downloads via numberworld.org, opens the official page cleanly so the user
    /// can download the ZIP and import it in 1 click.
    /// </summary>
    public async Task<YCruncherInstallResult> TryDownloadOfficialAsync(IProgress<string>? progress, CancellationToken ct)
    {
        try
        {
            progress?.Report("Verifica ultima release ufficiale di y-cruncher...");
            using var resp = await Http.GetAsync(GitHubReleasesApiUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                string? zipUrl = null;
                if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                        string url = a.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                            name.Contains("win", StringComparison.OrdinalIgnoreCase) &&
                            url.StartsWith("https://github.com/Mysticial/y-cruncher/", StringComparison.OrdinalIgnoreCase))
                        {
                            zipUrl = url;
                            break;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(zipUrl))
                {
                    progress?.Report("Download archivio ufficiale y-cruncher Windows...");
                    string tmpZip = Path.Combine(Path.GetTempPath(), $"ycruncher_{Guid.NewGuid():N}.zip");
                    try
                    {
                        byte[] bytes = await Http.GetByteArrayAsync(zipUrl, ct).ConfigureAwait(false);
                        await File.WriteAllBytesAsync(tmpZip, bytes, ct).ConfigureAwait(false);
                        progress?.Report("Estrazione e verifica integrità y-cruncher...");
                        return InstallFromLocalZip(tmpZip);
                    }
                    finally
                    {
                        try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    }
                }
            }

            // Upstream official binaries are hosted on numberworld.org — open official HTTPS page safely
            SecurityHelper.OpenHttpsUrlDeElevated(OfficialHomepageUrl);
            return new YCruncherInstallResult
            {
                Success = false,
                Message = "Aperta la pagina ufficiale numberworld.org/y-cruncher: scarica lo ZIP Windows e clicca '📦 Importa ZIP y-cruncher' per configurarlo in 1 click."
            };
        }
        catch (OperationCanceledException)
        {
            return new YCruncherInstallResult { Success = false, Message = "Download y-cruncher annullato." };
        }
        catch (Exception ex)
        {
            SecurityHelper.OpenHttpsUrlDeElevated(OfficialHomepageUrl);
            return new YCruncherInstallResult
            {
                Success = false,
                Message = $"Download diretto non disponibile ({ex.Message}). Aperta la pagina ufficiale per scaricare lo ZIP."
            };
        }
    }
}
