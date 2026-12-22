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
    public string AppVersion { get; set; } = "5.1.32";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Opt-in anonymous Cloud Fleet service ("Tesla Autopilot"-style collective silicon learning).
/// Downloads global CPU fleet priors from a live Cloudflare Worker or GitHub fallback and uploads
/// strictly anonymized tuning telemetry (zero PII, zero usernames, zero serial numbers, zero IP tracking).
/// </summary>
public sealed class CloudFleetService
{
    internal const string DefaultCollectorUrl =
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

    public static string? ResolveSubmitUrl(string? collectorUrl) =>
        ResolveWorkerEndpoint(string.IsNullOrWhiteSpace(collectorUrl) ? DefaultCollectorUrl : collectorUrl, "/submit");

    public static string? ResolvePriorsUrl(string? collectorUrl) =>
        ResolveWorkerEndpoint(string.IsNullOrWhiteSpace(collectorUrl) ? DefaultCollectorUrl : collectorUrl, "/priors");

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

        var workerTask = workerPriorsUrl != null ? TryFetchPriorsAsync(workerPriorsUrl) : Task.FromResult<FleetPriorsDocument?>(null);
        var baselineTask = TryFetchPriorsAsync(DefaultPriorsUrl);
        await Task.WhenAll(workerTask, baselineTask);

        var workerDoc = workerTask.Result;
        var baselineDoc = baselineTask.Result;

        var combined = new Dictionary<string, CpuFleetPrior>(StringComparer.OrdinalIgnoreCase);

        if (baselineDoc != null)
        {
            foreach (var m in baselineDoc.Models)
            {
                if (string.IsNullOrWhiteSpace(m.CpuKey) || m.SampleCount <= 0) continue;
                combined[m.CpuKey] = new CpuFleetPrior
                {
                    CpuKey = m.CpuKey,
                    SampleCount = m.SampleCount,
                    MeanStableCo = m.MeanStableCo,
                    StdDevCo = m.StdDevCo,
                    MeanAllCoreMHz = m.MeanAllCoreMHz,
                    MeanGamingPeakMHz = m.MeanGamingPeakMHz,
                    MeanVoltageV = m.MeanVoltageV,
                    MeanBenchSc = m.MeanBenchSc,
                    MeanBenchMc = m.MeanBenchMc
                };
            }
        }

        int liveCommunitySamples = 0;
        if (workerDoc != null)
        {
            foreach (var live in workerDoc.Models)
            {
                if (string.IsNullOrWhiteSpace(live.CpuKey) || live.SampleCount <= 0) continue;
                liveCommunitySamples += live.SampleCount;

                if (combined.TryGetValue(live.CpuKey, out var basePrior))
                {
                    // Blend live community observations on top of baseline priors and sum sample counts
                    double baseW = Math.Min(basePrior.SampleCount, 100);
                    double liveW = live.SampleCount * 5.0;
                    double sumW = Math.Max(1.0, baseW + liveW);

                    basePrior.MeanStableCo = Math.Round((basePrior.MeanStableCo * baseW + live.MeanStableCo * liveW) / sumW, 2);
                    if (live.MeanAllCoreMHz > 1000)
                        basePrior.MeanAllCoreMHz = (int)Math.Round((basePrior.MeanAllCoreMHz * baseW + live.MeanAllCoreMHz * liveW) / sumW);
                    if (live.MeanGamingPeakMHz > 1000)
                        basePrior.MeanGamingPeakMHz = (int)Math.Round((basePrior.MeanGamingPeakMHz * baseW + live.MeanGamingPeakMHz * liveW) / sumW);
                    if (live.MeanVoltageV >= 0.70 && live.MeanVoltageV <= 1.55)
                        basePrior.MeanVoltageV = Math.Round((basePrior.MeanVoltageV * baseW + live.MeanVoltageV * liveW) / sumW, 3);
                    if (live.MeanBenchSc > 0) basePrior.MeanBenchSc = live.MeanBenchSc;
                    if (live.MeanBenchMc > 0) basePrior.MeanBenchMc = live.MeanBenchMc;
                    basePrior.SampleCount += live.SampleCount;
                }
                else
                {
                    combined[live.CpuKey] = live;
                }
            }
        }

        if (combined.Count == 0)
        {
            return (false, 0, 0, LocalizationService.IsEnglishGlobal
                ? "Cloud Fleet sync temporarily unavailable. Local AI model continues learning offline."
                : "Sincronizzazione Cloud Fleet temporaneamente non disponibile. Il modello AI locale continua a imparare offline.");
        }

        var mergedList = combined.Values.ToList();
        mlEngine.MergeCloudPriors(mergedList);
        int totalSamples = mergedList.Sum(m => m.SampleCount);
        string liveText = liveCommunitySamples > 0 ? $" (di cui {liveCommunitySamples:N0} live community)" : "";
        return (true, mergedList.Count, totalSamples,
            $"Cloud Fleet sincronizzato! Uniti {mergedList.Count} modelli Ryzen ({totalSamples:N0} campioni totali{liveText}).");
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
                    return (true, "Telemetria anonima sincronizzata con RyzenPilot Cloud Fleet.");
                }
                return (false, $"Servizio Cloud Fleet temporaneamente occupato (HTTP {(int)resp.StatusCode}).");
            }
            catch
            {
                return (false, LocalizationService.IsEnglishGlobal
                    ? "Cloud Fleet sync failed (will retry automatically on next test)."
                    : "Sincronizzazione Cloud Fleet non riuscita (riproverà automaticamente al prossimo test).");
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
