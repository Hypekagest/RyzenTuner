using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    public string AppVersion { get; set; } = AutoUpdateService.GetCurrentAppVersion();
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
        var baselineDoc = baselineTask.Result ?? TryLoadLocalBundledPriors();

        var combined = MergeSanitizedPriors(baselineDoc?.Models, workerDoc?.Models, out int liveCommunitySamples);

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

    private static readonly Regex ShortRyzenSkuRegex = new(
        @"^[1-9]\d{3}(X3D|XT|X|G|GE|GT|F|H|HS|HX|U|PRO)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsValidRyzenCpuKey(string cleanKey)
    {
        if (string.IsNullOrWhiteSpace(cleanKey) || cleanKey.Length > 80) return false;
        foreach (char c in cleanKey)
        {
            if (char.IsControl(c) || c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\u202E' || c == '\uFEFF')
                return false;
        }
        return cleanKey.Contains("RYZEN", StringComparison.OrdinalIgnoreCase) ||
               cleanKey.Contains("THREADRIPPER", StringComparison.OrdinalIgnoreCase) ||
               cleanKey.Contains("EPYC", StringComparison.OrdinalIgnoreCase) ||
               ShortRyzenSkuRegex.IsMatch(cleanKey);
    }

    private static FleetPriorsDocument? TryLoadLocalBundledPriors()
    {
        try
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "cloud", "fleet_priors.json"),
                Path.Combine(AppContext.BaseDirectory, "..", "cloud", "fleet_priors.json")
            };
            foreach (string path in candidates)
            {
                if (File.Exists(path))
                {
                    return JsonSerializer.Deserialize<FleetPriorsDocument>(File.ReadAllText(path), ReadOptions);
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Anti-poisoning sanitizer for remote Cloud Fleet ML priors.
    /// Rejects non-Ryzen keys, control/invisible characters, extreme outlier CO/voltage/clock values,
    /// and clamps every numeric metric into physically safe daily Ryzen bounds.
    /// Accepts both full Ryzen names and canonical short Ryzen SKUs (e.g., 5500, 5600X, 5800X3D, 7800X3D, 9800X3D).
    /// </summary>
    public static CpuFleetPrior? SanitizeRemotePrior(CpuFleetPrior? raw, bool isLiveCommunity)
    {
        if (raw == null || string.IsNullOrWhiteSpace(raw.CpuKey) || raw.SampleCount <= 0) return null;

        string cleanKey = raw.CpuKey.Trim();
        if (!IsValidRyzenCpuKey(cleanKey))
        {
            return null;
        }

        // Reject poisoned/malicious outliers completely rather than letting them bias averages
        if (double.IsNaN(raw.MeanStableCo) || double.IsInfinity(raw.MeanStableCo) || raw.MeanStableCo < -50.0 || raw.MeanStableCo > 30.0)
            return null;
        if (double.IsNaN(raw.MeanVoltageV) || double.IsInfinity(raw.MeanVoltageV) || (raw.MeanVoltageV > 0 && (raw.MeanVoltageV < 0.70 || raw.MeanVoltageV > 1.45)))
            return null;
        if (raw.MeanAllCoreMHz > 0 && (raw.MeanAllCoreMHz < 2000 || raw.MeanAllCoreMHz > 6800))
            return null;
        if (raw.MeanGamingPeakMHz > 0 && (raw.MeanGamingPeakMHz < 2200 || raw.MeanGamingPeakMHz > 7000))
            return null;

        // Require at least 3 corroborated community samples before accepting an unverified brand-new model key
        if (isLiveCommunity && raw.SampleCount < 3)
            return null;

        return new CpuFleetPrior
        {
            CpuKey = cleanKey,
            SampleCount = Math.Clamp(raw.SampleCount, 1, 100_000),
            MeanStableCo = Math.Round(Math.Clamp(raw.MeanStableCo, -35.0, 5.0), 2),
            StdDevCo = Math.Round(double.IsFinite(raw.StdDevCo) ? Math.Clamp(raw.StdDevCo, 1.0, 15.0) : 6.0, 2),
            MeanAllCoreMHz = raw.MeanAllCoreMHz > 0 ? Math.Clamp(raw.MeanAllCoreMHz, 2500, 6200) : 0,
            MeanGamingPeakMHz = raw.MeanGamingPeakMHz > 0 ? Math.Clamp(raw.MeanGamingPeakMHz, 3000, 6500) : 0,
            MeanVoltageV = raw.MeanVoltageV > 0 ? Math.Round(Math.Clamp(raw.MeanVoltageV, 0.85, 1.35), 3) : 0.0,
            MeanBenchSc = Math.Clamp(raw.MeanBenchSc, 0, 100_000),
            MeanBenchMc = Math.Clamp(raw.MeanBenchMc, 0, 1_000_000)
        };
    }

    /// <summary>
    /// Merges curated baseline priors with live community priors using anti-Sybil bounded influence:
    /// even if bots flood SampleCount=999999, live community data can shift curated baselines by at most 35%
    /// and never outside tight physical drift corridors around curated silicon priors.
    /// </summary>
    public static Dictionary<string, CpuFleetPrior> MergeSanitizedPriors(
        IEnumerable<CpuFleetPrior>? baselineModels,
        IEnumerable<CpuFleetPrior>? liveModels,
        out int liveCommunitySamples)
    {
        var combined = new Dictionary<string, CpuFleetPrior>(StringComparer.OrdinalIgnoreCase);
        liveCommunitySamples = 0;

        if (baselineModels != null)
        {
            foreach (var rawBase in baselineModels)
            {
                var cleanBase = SanitizeRemotePrior(rawBase, isLiveCommunity: false);
                if (cleanBase != null)
                {
                    combined[cleanBase.CpuKey] = cleanBase;
                }
            }
        }

        const int MaxNewCommunityModels = 64;
        int addedCommunityModels = 0;

        if (liveModels != null)
        {
            foreach (var rawLive in liveModels)
            {
                var live = SanitizeRemotePrior(rawLive, isLiveCommunity: true);
                if (live == null) continue;

                if (combined.TryGetValue(live.CpuKey, out var basePrior))
                {
                    liveCommunitySamples += live.SampleCount;

                    // Anti-Sybil bounded weight: live community influence is capped at <= 35% of curated baseline!
                    double baseW = Math.Clamp(basePrior.SampleCount, 20.0, 200.0);
                    double rawLiveW = Math.Min(live.SampleCount, 200) * 0.5;
                    double liveW = Math.Min(rawLiveW, baseW * 0.538); // 0.538 / 1.538 == 35.0% max pull
                    double sumW = Math.Max(1.0, baseW + liveW);

                    // Corridor-clamp live drift relative to curated baseline before blending
                    double safeLiveCo = Math.Clamp(live.MeanStableCo, basePrior.MeanStableCo - 12.0, basePrior.MeanStableCo + 12.0);
                    basePrior.MeanStableCo = Math.Round((basePrior.MeanStableCo * baseW + safeLiveCo * liveW) / sumW, 2);

                    if (live.MeanAllCoreMHz > 0)
                    {
                        double safeLiveAllCore = basePrior.MeanAllCoreMHz > 0
                            ? Math.Clamp(live.MeanAllCoreMHz, basePrior.MeanAllCoreMHz - 500, basePrior.MeanAllCoreMHz + 500)
                            : live.MeanAllCoreMHz;
                        basePrior.MeanAllCoreMHz = (int)Math.Round((basePrior.MeanAllCoreMHz * baseW + safeLiveAllCore * liveW) / sumW);
                    }
                    if (live.MeanGamingPeakMHz > 0)
                    {
                        double safeLivePeak = basePrior.MeanGamingPeakMHz > 0
                            ? Math.Clamp(live.MeanGamingPeakMHz, basePrior.MeanGamingPeakMHz - 500, basePrior.MeanGamingPeakMHz + 500)
                            : live.MeanGamingPeakMHz;
                        basePrior.MeanGamingPeakMHz = (int)Math.Round((basePrior.MeanGamingPeakMHz * baseW + safeLivePeak * liveW) / sumW);
                    }
                    if (live.MeanVoltageV >= 0.85 && live.MeanVoltageV <= 1.35)
                    {
                        double safeLiveV = basePrior.MeanVoltageV > 0
                            ? Math.Clamp(live.MeanVoltageV, basePrior.MeanVoltageV - 0.10, basePrior.MeanVoltageV + 0.10)
                            : live.MeanVoltageV;
                        basePrior.MeanVoltageV = Math.Round((basePrior.MeanVoltageV * baseW + safeLiveV * liveW) / sumW, 3);
                    }
                    if (live.MeanBenchSc > 0) basePrior.MeanBenchSc = live.MeanBenchSc;
                    if (live.MeanBenchMc > 0) basePrior.MeanBenchMc = live.MeanBenchMc;
                    basePrior.SampleCount = Math.Min(1_000_000, basePrior.SampleCount + live.SampleCount);
                }
                else if (addedCommunityModels < MaxNewCommunityModels)
                {
                    liveCommunitySamples += live.SampleCount;
                    combined[live.CpuKey] = live;
                    addedCommunityModels++;
                }
            }
        }

        return combined;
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

    public static bool IsServerIgnoredResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody)) return false;
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("ignored", out var ign) && ign.ValueKind == JsonValueKind.True)
                return true;
            if (doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String &&
                string.Equals(st.GetString(), "ignored", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch
        {
            return responseBody.Contains("\"ignored\"", StringComparison.OrdinalIgnoreCase);
        }
        return false;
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
                string respBody = string.Empty;
                try { respBody = await resp.Content.ReadAsStringAsync(); } catch { }
                if (resp.IsSuccessStatusCode)
                {
                    // P2-03: Distinguish accepted vs ignored responses (e.g. Cloudflare Worker returning {"status":"ignored"})!
                    if (IsServerIgnoredResponse(respBody))
                    {
                        return (false, "Telemetria ricevuta ma ignorata dal server Cloud Fleet (non contabilizzata come campione stabile).");
                    }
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
