using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class FleetPriorsDocument
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<CpuFleetPrior> Models { get; set; } = new();
}

public sealed class AnonymousFleetSubmission
{
    public string CpuModel { get; set; } = string.Empty;
    public string Generation { get; set; } = string.Empty;
    public bool IsX3D { get; set; }
    public int PhysicalCores { get; set; }
    public Dictionary<int, int> StablePerCoreCo { get; set; } = new();
    public Dictionary<int, int> MeasuredPerCorePeakMHz { get; set; } = new();
    public int StableAllCoreMHz { get; set; }
    public double StableVoltageV { get; set; }
    public int WheaCount { get; set; }
    public int BenchmarkSc { get; set; }
    public int BenchmarkMc { get; set; }
    public string AppVersion { get; set; } = "4.0.1";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Opt-in anonymous Cloud Fleet service ("Tesla Autopilot"-style collective silicon learning).
/// Downloads global CPU fleet priors from GitHub and uploads strictly anonymized tuning telemetry
/// (zero PII, zero usernames, zero serial numbers, zero IP tracking).
/// </summary>
public sealed class CloudFleetService
{
    public const string DefaultPriorsUrl =
        "https://raw.githubusercontent.com/Hypekagest/RyzenTuner/main/cloud/fleet_priors.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner-Fleet/4.0");
        return c;
    }

    public async Task<(bool Success, int ModelsMerged, int TotalSamples, string Message)> DownloadAndMergeFleetPriorsAsync(
        SiliconMlEngine mlEngine,
        string? customPriorsUrl = null)
    {
        string url = string.IsNullOrWhiteSpace(customPriorsUrl) ? DefaultPriorsUrl : customPriorsUrl;
        try
        {
            string json = await Http.GetStringAsync(url);
            var doc = JsonSerializer.Deserialize<FleetPriorsDocument>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (doc == null || doc.Models.Count == 0)
            {
                return (false, 0, 0, "Il file fleet_priors.json scaricato è vuoto o non valido.");
            }

            mlEngine.MergeCloudPriors(doc.Models);
            int totalSamples = doc.Models.Sum(m => m.SampleCount);
            return (true, doc.Models.Count, totalSamples,
                $"Cloud Fleet sincronizzato! Uniti {doc.Models.Count} modelli Ryzen ({totalSamples:N0} campioni globali) nel modello AI locale.");
        }
        catch (Exception ex)
        {
            return (false, 0, 0, $"Sincronizzazione Cloud non riuscita ({ex.Message}). Il modello AI locale continua comunque a imparare offline.");
        }
    }

    public async Task<(bool Success, string Message)> UploadAnonymousSessionAsync(
        AnonymousFleetSubmission payload,
        string? collectorUrl,
        string fallbackDirectory)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);

        if (!string.IsNullOrWhiteSpace(collectorUrl) &&
            Uri.TryCreate(collectorUrl.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps)
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(uri, content);
                if (resp.IsSuccessStatusCode)
                {
                    return (true, $"Telemetria anonima caricata con successo su {uri.Host}! Grazie per contribuire al Cloud Fleet.");
                }
                return (false, $"Il server Cloud Collector ha risposto HTTP {(int)resp.StatusCode}.");
            }
            catch (Exception ex)
            {
                return (false, $"Errore upload Cloud ({ex.Message}).");
            }
        }

        // Local anonymized snapshot export when no custom HTTPS collector URL is configured yet
        try
        {
            Directory.CreateDirectory(fallbackDirectory);
            string file = Path.Combine(fallbackDirectory, $"fleet_submission_{payload.CpuModel}_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            await File.WriteAllTextAsync(file, json);
            return (true,
                $"Pacchetto anonimo pronto salvato in {file}. Inserisci l'URL HTTPS del tuo Cloudflare Worker (vedi cloud/cloudflare-worker.js) per l'invio automatico diretto.");
        }
        catch (Exception ex)
        {
            return (false, $"Errore salvataggio snapshot anonimo: {ex.Message}");
        }
    }
}
