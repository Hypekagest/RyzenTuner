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
    public string AppVersion { get; set; } = "4.0.3";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Opt-in anonymous Cloud Fleet service ("Tesla Autopilot"-style collective silicon learning).
/// Downloads global CPU fleet priors from a live Cloudflare Worker or GitHub fallback and uploads
/// strictly anonymized tuning telemetry (zero PII, zero usernames, zero serial numbers, zero IP tracking).
/// </summary>
public sealed class CloudFleetService
{
    public const string DefaultCollectorUrl =
        "https://bold-lake-684b.andrea-sponchiado95.workers.dev";

    public const string DefaultPriorsUrl =
        "https://raw.githubusercontent.com/Hypekagest/RyzenTuner/main/cloud/fleet_priors.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner-Fleet/4.0");
        return c;
    }

    public static string? ResolveSubmitUrl(string? collectorUrl) => ResolveWorkerEndpoint(collectorUrl, "/submit");

    public static string? ResolvePriorsUrl(string? collectorUrl) => ResolveWorkerEndpoint(collectorUrl, "/priors");

    private static string? ResolveWorkerEndpoint(string? collectorUrl, string endpointPath)
    {
        if (string.IsNullOrWhiteSpace(collectorUrl)) return null;
        if (!Uri.TryCreate(collectorUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        string baseUri = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/submit", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/submit".Length];
        else if (path.EndsWith("/priors", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/priors".Length];

        return $"{baseUri}{path}{endpointPath}";
    }

    public async Task<(bool Success, int ModelsMerged, int TotalSamples, string Message)> DownloadAndMergeFleetPriorsAsync(
        SiliconMlEngine mlEngine,
        string? customPriorsUrl = null)
    {
        string? workerPriorsUrl = string.IsNullOrWhiteSpace(customPriorsUrl) ? null : customPriorsUrl.Trim();

        if (workerPriorsUrl != null)
        {
            var workerAttempt = await TryFetchPriorsAsync(workerPriorsUrl);
            if (workerAttempt != null && workerAttempt.Models.Count > 0)
            {
                mlEngine.MergeCloudPriors(workerAttempt.Models);
                int totalSamples = workerAttempt.Models.Sum(m => m.SampleCount);
                string host = Uri.TryCreate(workerPriorsUrl, UriKind.Absolute, out var u) ? u.Host : "Cloudflare Worker";
                return (true, workerAttempt.Models.Count, totalSamples,
                    $"Cloud Fleet sincronizzato da {host}! Uniti {workerAttempt.Models.Count} modelli Ryzen ({totalSamples:N0} campioni live).");
            }
        }

        try
        {
            string json = await Http.GetStringAsync(DefaultPriorsUrl);
            var doc = JsonSerializer.Deserialize<FleetPriorsDocument>(json, ReadOptions);
            if (doc == null || doc.Models.Count == 0)
            {
                return (false, 0, 0, "Il file fleet_priors.json scaricato è vuoto o non valido.");
            }

            mlEngine.MergeCloudPriors(doc.Models);
            int totalSamples = doc.Models.Sum(m => m.SampleCount);
            string extraNote = workerPriorsUrl != null ? " (Worker vuoto/non raggiungibile, usato fallback GitHub)" : "";
            return (true, doc.Models.Count, totalSamples,
                $"Cloud Fleet sincronizzato! Uniti {doc.Models.Count} modelli Ryzen ({totalSamples:N0} campioni globali){extraNote} nel modello AI locale.");
        }
        catch (Exception ex)
        {
            return (false, 0, 0, $"Sincronizzazione Cloud non riuscita ({ex.Message}). Il modello AI locale continua comunque a imparare offline.");
        }
    }

    private static async Task<FleetPriorsDocument?> TryFetchPriorsAsync(string url)
    {
        try
        {
            string json = await Http.GetStringAsync(url);
            return JsonSerializer.Deserialize<FleetPriorsDocument>(json, ReadOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Success, string Message)> UploadAnonymousSessionAsync(
        AnonymousFleetSubmission payload,
        string? collectorUrl,
        string fallbackDirectory,
        bool allowLocalFallback = true)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string? submitUrl = ResolveSubmitUrl(collectorUrl);

        if (submitUrl != null && Uri.TryCreate(submitUrl, UriKind.Absolute, out var uri))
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

        if (!allowLocalFallback)
        {
            return (false, "Nessun Cloud Collector URL HTTPS configurato (upload automatico in attesa di URL Cloudflare Worker).");
        }

        // Local anonymized snapshot export when user manually exports without an HTTPS collector URL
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
