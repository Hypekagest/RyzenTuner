using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class ModuleInstallResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 1-Click official downloader & installer helper for:
/// 1. Microsoft-signed PawnIO driver (github.com/namazso/PawnIO.Setup)
/// 2. Open-source ZenStates-Core.dll (github.com/irusanov/ZenTimings / ZenStates-Core)
/// </summary>
public sealed class ModuleInstallerService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner/3.1");
        return c;
    }

    public async Task<ModuleInstallResult> DownloadAndLaunchPawnIoInstallerAsync(string modulesDir, IProgress<string>? progress = null)
    {
        try
        {
            Directory.CreateDirectory(modulesDir);
            progress?.Report("Ricerca ultima versione ufficiale di PawnIO su GitHub...");

            string? setupUrl = await FindLatestGitHubAssetUrlAsync("namazso/PawnIO.Setup", ".exe");
            setupUrl ??= "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";
            if (!SecurityHelper.IsTrustedGitHubHttpsUrl(setupUrl))
            {
                return new ModuleInstallResult { Success = false, Message = "Download bloccato: URL installer PawnIO non proviene da GitHub HTTPS." };
            }

            string stageDir = SecurityHelper.EnsureAdminOnlyStagingDirectory("ModulesDownload");
            string stagedExe = Path.Combine(stageDir, "PawnIO_setup.exe");
            progress?.Report("Download di PawnIO_setup.exe (driver firmato Microsoft)...");
            byte[] data = await Http.GetByteArrayAsync(setupUrl);
            await File.WriteAllBytesAsync(stagedExe, data);

            progress?.Report("Verifica firma digitale Authenticode di PawnIO_setup.exe...");
            if (!SecurityHelper.VerifyAuthenticodeSignature(stagedExe))
            {
                try { File.Delete(stagedExe); } catch { }
                return new ModuleInstallResult { Success = false, Message = "Sicurezza: firma digitale Authenticode di PawnIO_setup.exe non valida. Esecuzione bloccata." };
            }

            string targetExe = Path.Combine(modulesDir, "PawnIO_setup.exe");
            File.Copy(stagedExe, targetExe, overwrite: true);

            progress?.Report("Avvio installer ufficiale PawnIO (firma verificata)...");
            Process.Start(new ProcessStartInfo
            {
                FileName = stagedExe,
                UseShellExecute = true
            });

            return new ModuleInstallResult
            {
                Success = true,
                Message = "Installer PawnIO scaricato e avviato! Completa l'installazione guidata, poi clicca 'Ricarica SMU'."
            };
        }
        catch (Exception ex)
        {
            return new ModuleInstallResult
            {
                Success = false,
                Message = $"Download PawnIO non riuscito ({ex.Message}). Puoi scaricarlo manualmente da https://pawnio.eu/"
            };
        }
    }

    public async Task<ModuleInstallResult> DownloadZenStatesCoreAsync(string modulesDir, IProgress<string>? progress = null)
    {
        try
        {
            Directory.CreateDirectory(modulesDir);
            progress?.Report("Ricerca ultima release ufficiale di ZenTimings / ZenStates-Core...");

            // ZenTimings official release bundles the latest PawnIO-ready ZenStates-Core.dll
            string? zipUrl = await FindLatestGitHubAssetUrlAsync("irusanov/ZenTimings", ".zip")
                          ?? await FindLatestGitHubAssetUrlAsync("irusanov/ZenStates-Core", ".zip");

            if (string.IsNullOrEmpty(zipUrl) || !SecurityHelper.IsTrustedGitHubHttpsUrl(zipUrl))
            {
                return new ModuleInstallResult
                {
                    Success = false,
                    Message = "Impossibile trovare l'archivio release su GitHub HTTPS. Scarica ZenTimings da github.com/irusanov/ZenTimings/releases e copia ZenStates-Core.dll in Modules\\."
                };
            }

            string stageDir = SecurityHelper.EnsureAdminOnlyStagingDirectory("ModulesDownload");
            string tempZip = Path.Combine(stageDir, $"ZenStatesCore_{Guid.NewGuid():N}.zip");
            try
            {
                progress?.Report("Download archivio ufficiale ZenStates-Core...");
                byte[] bytes = await Http.GetByteArrayAsync(zipUrl);
                await File.WriteAllBytesAsync(tempZip, bytes);

                progress?.Report("Estrazione ZenStates-Core.dll nella cartella Modules\\...");
                int extracted = 0;
                using var archive = ZipFile.OpenRead(tempZip);
                foreach (var entry in archive.Entries)
                {
                    if (entry.Name.Equals("ZenStates-Core.dll", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.Equals("PawnIOLib.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        string dest = Path.Combine(modulesDir, entry.Name);
                        entry.ExtractToFile(dest, overwrite: true);
                        extracted++;
                    }
                }

                if (extracted == 0)
                {
                    return new ModuleInstallResult
                    {
                        Success = false,
                        Message = "ZenStates-Core.dll non trovato nell'archivio scaricato. Puoi scaricarlo manualmente da github.com/irusanov/ZenStates-Core."
                    };
                }

                return new ModuleInstallResult
                {
                    Success = true,
                    Message = $"ZenStates-Core.dll installato correttamente in {modulesDir}! Clicca 'Ricarica SMU' (o riavvia l'app dopo aver installato PawnIO)."
                };
            }
            finally
            {
                if (File.Exists(tempZip)) try { File.Delete(tempZip); } catch { }
            }
        }
        catch (Exception ex)
        {
            return new ModuleInstallResult
            {
                Success = false,
                Message = $"Download ZenStates-Core non riuscito ({ex.Message}). Scaricalo da github.com/irusanov/ZenTimings/releases e copia ZenStates-Core.dll in Modules\\."
            };
        }
    }

    private static async Task<string?> FindLatestGitHubAssetUrlAsync(string repo, string extension)
    {
        try
        {
            string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
            string json = await Http.GetStringAsync(apiUrl);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString() ?? string.Empty;
                    string url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
                    if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && SecurityHelper.IsTrustedGitHubHttpsUrl(url))
                    {
                        return url;
                    }
                }
            }
        }
        catch
        {
            // Fallback handled by caller
        }
        return null;
    }
}
