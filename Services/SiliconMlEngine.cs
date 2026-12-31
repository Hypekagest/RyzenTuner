using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class CpuFleetPrior
{
    public string CpuKey { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public double MeanStableCo { get; set; }
    public double StdDevCo { get; set; } = 6.0;
    public int MeanAllCoreMHz { get; set; }
    public int MeanGamingPeakMHz { get; set; }
    public double MeanVoltageV { get; set; }
    public int MeanBenchSc { get; set; }
    public int MeanBenchMc { get; set; }
}

public sealed class MlModelState
{
    public int Version { get; set; } = 1;
    public int LocalTrainingSamples { get; set; }
    public int CloudFleetSamples { get; set; }
    public int SyntheticSeedSamples { get; set; } = 1480;
    public string LastCloudMergeFingerprint { get; set; } = string.Empty;
    public DateTime? LastCloudSyncUtc { get; set; }

    // Online Logistic Regression weights for P(Instability / WHEA | features)
    // Features: [coMagnitude/30, freqOverBase/1000, voltBelowHeadroom*5, coreCcdPos, isX3D]
    public double[] Weights { get; set; } = new[] { 1.55, 0.95, 1.10, 0.12, 0.15 };
    public double Bias { get; set; } = -3.10;

    public Dictionary<string, CpuFleetPrior> CpuPriors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // P2-02 & N09: Keep local baseline & latest remote snapshot SEPARATE per CPU so merges never double-weight!
    public Dictionary<string, CpuFleetPrior> RemoteCloudPriors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RemotePriorFingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CpuFleetPrior> LocalBaselinePriors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// RyzenPilot AI: Pure-C# Online Logistic Regression (SGD) + Bayesian Fleet Prior Engine.
/// Learns continuously from every diagnostic run, CO step, Per-Core Gaming OC pass, and Cloud Fleet sync,
/// predicting optimal Curve Optimizer targets, WHEA instability risk %, and Silicon Lottery Score (0-100).
/// </summary>
public sealed class SiliconMlEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ModelFilePath { get; }
    public MlModelState State { get; private set; }

    public SiliconMlEngine(string profilesDirectory, string? customModelPath = null)
    {
        ModelFilePath = customModelPath ?? Path.Combine(profilesDirectory, "_ml_model.json");
        State = LoadOrSeed();
    }

    public static string ExtractCpuModelKey(string processorName)
    {
        if (string.IsNullOrWhiteSpace(processorName)) return "GENERIC";
        var match = Regex.Match(processorName, @"\b(3\d{3}X?T?|5\d{3}X?3?D?|7\d{3}X?3?D?|9\d{3}X?3?D?)\b", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value.ToUpperInvariant();
        }
        return "GENERIC";
    }

    public CpuFleetPrior GetPriorForCpu(CpuTopologyInfo topology)
    {
        string key = ExtractCpuModelKey(topology.ProcessorName);
        if (State.CpuPriors.TryGetValue(key, out var prior))
        {
            return prior;
        }

        var env = topology.SafetyEnvelope;
        return new CpuFleetPrior
        {
            CpuKey = key,
            SampleCount = 10,
            MeanStableCo = env.IsX3D ? -22 : -18,
            StdDevCo = 6.0,
            MeanAllCoreMHz = env.DefaultAllCoreFreqMHz,
            MeanGamingPeakMHz = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz + 200),
            MeanVoltageV = env.DefaultAllCoreVoltageV
        };
    }

    public double PredictWheaRiskPercent(
        CpuTopologyInfo topology,
        int coreIndex,
        int coOffset,
        int targetFreqMHz,
        double targetVoltV)
    {
        double[] features = BuildFeatures(topology, coreIndex, coOffset, targetFreqMHz, targetVoltV);
        double z = State.Bias;
        for (int i = 0; i < Math.Min(features.Length, State.Weights.Length); i++)
        {
            z += State.Weights[i] * features[i];
        }

        double prob = 1.0 / (1.0 + Math.Exp(-Math.Clamp(z, -12.0, 12.0)));
        return Math.Round(Math.Clamp(prob * 100.0, 0.5, 99.5), 1);
    }

    public int PredictOptimalStartCo(CpuTopologyInfo topology, int coreIndex)
    {
        var env = topology.SafetyEnvelope;
        if (!env.SupportsCurveOptimizer) return 0;

        var prior = GetPriorForCpu(topology);
        int baseTarget = (int)Math.Round(prior.MeanStableCo);

        // Slight per-core heuristic: preferred primary cores (0,1) often tolerate slightly less aggressive CO at highest boost
        int coreOffset = coreIndex <= 1 ? 2 : 0;
        int candidate = env.ClampCo(baseTarget + coreOffset);

        // Back off if predicted WHEA risk exceeds 18%
        while (candidate < 0 && PredictWheaRiskPercent(topology, coreIndex, candidate, env.DefaultAllCoreFreqMHz, env.DefaultAllCoreVoltageV) > 18.0)
        {
            candidate += 2;
        }

        return env.ClampCo(candidate);
    }

    public int PredictOptimalAllCoreFreqMHz(CpuTopologyInfo topology)
    {
        var env = topology.SafetyEnvelope;
        var prior = GetPriorForCpu(topology);
        return env.ClampFrequencyMHz(prior.MeanAllCoreMHz);
    }

    /// <summary>
    /// Online Stochastic Gradient Descent (SGD) logistic update + Bayesian prior update
    /// executed after every core stability observation.
    /// </summary>
    public void ObserveCoreTest(
        CpuTopologyInfo topology,
        int coreIndex,
        int testedCo,
        int freqMHz,
        double voltV,
        bool passed,
        bool hadWhea)
    {
        double label = passed ? 0.0 : (hadWhea ? 1.0 : 0.85);
        double[] features = BuildFeatures(topology, coreIndex, testedCo, freqMHz, voltV);

        double z = State.Bias;
        for (int i = 0; i < Math.Min(features.Length, State.Weights.Length); i++)
        {
            z += State.Weights[i] * features[i];
        }
        double pred = 1.0 / (1.0 + Math.Exp(-Math.Clamp(z, -12.0, 12.0)));
        double error = pred - label; // positive when over-predicted risk, negative when under-predicted

        const double learningRate = 0.08;
        const double l2Reg = 0.002;
        State.Bias = Math.Clamp(State.Bias - learningRate * error, -6.0, 2.0);
        for (int i = 0; i < State.Weights.Length && i < features.Length; i++)
        {
            double grad = error * features[i] + l2Reg * State.Weights[i];
            State.Weights[i] = Math.Clamp(State.Weights[i] - learningRate * grad, -2.0, 5.0);
        }

        // Bayesian incremental mean update on the CPU's prior
        string key = ExtractCpuModelKey(topology.ProcessorName);
        if (!State.CpuPriors.TryGetValue(key, out var prior))
        {
            prior = GetPriorForCpu(topology);
            State.CpuPriors[key] = prior;
        }

        if (passed)
        {
            double n = Math.Min(prior.SampleCount, 500);
            prior.MeanStableCo = ((prior.MeanStableCo * n) + testedCo) / (n + 1.0);
            if (freqMHz > 500)
            {
                prior.MeanGamingPeakMHz = (int)Math.Round(((prior.MeanGamingPeakMHz * n) + freqMHz) / (n + 1.0));
            }
            prior.SampleCount++;
        }

        State.LocalTrainingSamples++;
        Save();
    }

    public void ObserveAllCoreRun(CpuTopologyInfo topology, int stableFreqMHz, double stableVoltV)
    {
        string key = ExtractCpuModelKey(topology.ProcessorName);
        if (!State.CpuPriors.TryGetValue(key, out var prior))
        {
            prior = GetPriorForCpu(topology);
            State.CpuPriors[key] = prior;
        }

        double n = Math.Min(prior.SampleCount, 500);
        prior.MeanAllCoreMHz = (int)Math.Round(((prior.MeanAllCoreMHz * n) + stableFreqMHz) / (n + 1.0));
        prior.MeanVoltageV = Math.Round(((prior.MeanVoltageV * n) + stableVoltV) / (n + 1.0), 3);
        prior.SampleCount++;
        State.LocalTrainingSamples++;
        Save();
    }

    private static string ComputeCanonicalPriorFingerprint(CpuFleetPrior r)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return string.Format(inv,
            "{0}|{1}|{2:F2}|{3}|{4}|{5:F3}|{6}|{7}",
            (r.CpuKey ?? string.Empty).Trim().ToUpperInvariant(),
            r.SampleCount,
            r.MeanStableCo,
            r.MeanAllCoreMHz,
            r.MeanGamingPeakMHz,
            r.MeanVoltageV,
            r.MeanBenchSc,
            r.MeanBenchMc);
    }

    private static CpuFleetPrior ClonePrior(CpuFleetPrior s) => new()
    {
        CpuKey = s.CpuKey,
        SampleCount = s.SampleCount,
        MeanStableCo = s.MeanStableCo,
        StdDevCo = s.StdDevCo,
        MeanAllCoreMHz = s.MeanAllCoreMHz,
        MeanGamingPeakMHz = s.MeanGamingPeakMHz,
        MeanVoltageV = s.MeanVoltageV,
        MeanBenchSc = s.MeanBenchSc,
        MeanBenchMc = s.MeanBenchMc
    };

    public bool MergeCloudPriors(IReadOnlyList<CpuFleetPrior> cloudPriors)
    {
        if (cloudPriors == null || cloudPriors.Count == 0) return false;

        var ordered = cloudPriors
            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.CpuKey) && r.SampleCount > 0)
            .OrderBy(r => r.CpuKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ordered.Count == 0) return false;

        // P2-02 (T19) & N09: Culture-invariant full-field canonical fingerprint (includes MeanGamingPeakMHz, MeanBenchSc, MeanBenchMc!)
        // AND per-CPU replacement from immutable LocalBaselinePriors so A->B->A or single-CPU updates NEVER double-weight other CPUs!
        string batchFingerprint = string.Join(";", ordered.Select(ComputeCanonicalPriorFingerprint));
        if (string.Equals(State.LastCloudMergeFingerprint, batchFingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        State.RemoteCloudPriors ??= new Dictionary<string, CpuFleetPrior>(StringComparer.OrdinalIgnoreCase);
        State.RemotePriorFingerprints ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        State.LocalBaselinePriors ??= new Dictionary<string, CpuFleetPrior>(StringComparer.OrdinalIgnoreCase);

        bool anyCpuChanged = false;
        foreach (var remote in ordered)
        {
            string cpuFp = ComputeCanonicalPriorFingerprint(remote);
            if (State.RemotePriorFingerprints.TryGetValue(remote.CpuKey, out string? prevFp) &&
                string.Equals(prevFp, cpuFp, StringComparison.Ordinal))
            {
                // Unchanged CPU: skip completely (zero re-weighting drift!)
                continue;
            }

            anyCpuChanged = true;
            // Capture clean pre-remote baseline ONCE before first remote merge for this CPU
            if (!State.LocalBaselinePriors.ContainsKey(remote.CpuKey) &&
                State.CpuPriors.TryGetValue(remote.CpuKey, out var existingLocal))
            {
                State.LocalBaselinePriors[remote.CpuKey] = ClonePrior(existingLocal);
            }

            State.RemoteCloudPriors[remote.CpuKey] = ClonePrior(remote);
            State.RemotePriorFingerprints[remote.CpuKey] = cpuFp;

            if (State.LocalBaselinePriors.TryGetValue(remote.CpuKey, out var basePrior))
            {
                double localWeight = Math.Min(basePrior.SampleCount, 200);
                double remoteWeight = Math.Min(remote.SampleCount, 1000);
                double sumW = Math.Max(1.0, localWeight + remoteWeight);

                State.CpuPriors[remote.CpuKey] = new CpuFleetPrior
                {
                    CpuKey = remote.CpuKey,
                    MeanStableCo = Math.Round((basePrior.MeanStableCo * localWeight + remote.MeanStableCo * remoteWeight) / sumW, 2),
                    StdDevCo = remote.StdDevCo > 0 ? remote.StdDevCo : basePrior.StdDevCo,
                    MeanAllCoreMHz = (int)Math.Round((basePrior.MeanAllCoreMHz * localWeight + remote.MeanAllCoreMHz * remoteWeight) / sumW),
                    MeanGamingPeakMHz = remote.MeanGamingPeakMHz > 0
                        ? (int)Math.Round((basePrior.MeanGamingPeakMHz * localWeight + remote.MeanGamingPeakMHz * remoteWeight) / sumW)
                        : basePrior.MeanGamingPeakMHz,
                    MeanVoltageV = Math.Round((basePrior.MeanVoltageV * localWeight + remote.MeanVoltageV * remoteWeight) / sumW, 3),
                    MeanBenchSc = remote.MeanBenchSc > 0 ? remote.MeanBenchSc : basePrior.MeanBenchSc,
                    MeanBenchMc = remote.MeanBenchMc > 0 ? remote.MeanBenchMc : basePrior.MeanBenchMc,
                    SampleCount = Math.Max(basePrior.SampleCount, remote.SampleCount)
                };
            }
            else
            {
                State.CpuPriors[remote.CpuKey] = ClonePrior(remote);
            }
        }

        if (!anyCpuChanged)
        {
            State.LastCloudMergeFingerprint = batchFingerprint;
            return false;
        }

        State.CloudFleetSamples = State.RemoteCloudPriors.Values.Sum(p => p.SampleCount);
        State.LastCloudMergeFingerprint = batchFingerprint;
        State.LastCloudSyncUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public void RecordCloudUploadAccepted()
    {
        if (State.CloudFleetSamples <= 0)
        {
            State.CloudFleetSamples = State.CpuPriors.Values.Sum(p => p.SampleCount);
        }
        State.CloudFleetSamples++;
        State.LastCloudSyncUtc = DateTime.UtcNow;
        Save();
    }

    public (int Score0To100, string TierLabel) ComputeSiliconLotteryScore(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> cores,
        int? latestBenchMc = null)
    {
        var prior = GetPriorForCpu(topology);
        double avgCo = cores.Count > 0 ? cores.Average(c => c.CurveOptimizerOffset) : prior.MeanStableCo;
        double avgPeak = cores.Count > 0 && cores.Any(c => c.MeasuredMaxBoostMHz > 100)
            ? cores.Where(c => c.MeasuredMaxBoostMHz > 100).Average(c => c.MeasuredMaxBoostMHz)
            : prior.MeanGamingPeakMHz;

        // Deeper negative CO relative to fleet mean adds score; higher peak boost adds score
        double coAdvantage = (prior.MeanStableCo - avgCo) * 2.2; // e.g., -25 vs -18 mean => +15.4 pts
        double clockAdvantage = (avgPeak - prior.MeanGamingPeakMHz) * 0.06;
        double benchBonus = (latestBenchMc.HasValue && prior.MeanBenchMc > 0)
            ? ((latestBenchMc.Value - prior.MeanBenchMc) / (double)prior.MeanBenchMc) * 35.0
            : 0.0;

        int score = (int)Math.Round(Math.Clamp(62.0 + coAdvantage + clockAdvantage + benchBonus, 5.0, 99.0));
        string tier = score switch
        {
            >= 88 => "Top 5% • ★ GOLDEN SAMPLE",
            >= 76 => "Top 20% • PLATINUM SILICON",
            >= 60 => "Top 45% • SILVER SAMPLE",
            _ => "Standard / Conservativo"
        };

        return (score, tier);
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(ModelFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ModelFilePath, JsonSerializer.Serialize(State, JsonOptions));
        }
        catch { }
    }

    private double[] BuildFeatures(CpuTopologyInfo topology, int coreIndex, int coOffset, int freqMHz, double voltV)
    {
        var env = topology.SafetyEnvelope;
        double coMagnitude = Math.Max(0, -coOffset) / 30.0;
        double baseFreq = env.DefaultAllCoreFreqMHz > 0 ? env.DefaultAllCoreFreqMHz : 4400.0;
        double freqDelta = Math.Max(0, freqMHz - baseFreq) / 1000.0;
        double voltDeficit = Math.Max(0, env.RecommendedMaxDailyVoltageV - voltV) * 5.0;
        double corePos = topology.PhysicalCores > 1 ? (coreIndex / (double)(topology.PhysicalCores - 1)) : 0.0;
        double x3d = env.IsX3D ? 1.0 : 0.0;
        return new[] { coMagnitude, freqDelta, voltDeficit, corePos, x3d };
    }

    private MlModelState LoadOrSeed()
    {
        try
        {
            if (File.Exists(ModelFilePath))
            {
                var loaded = JsonSerializer.Deserialize<MlModelState>(File.ReadAllText(ModelFilePath), JsonOptions);
                if (loaded != null && loaded.CpuPriors.Count > 0)
                {
                    return loaded;
                }
            }
        }
        catch { }

        // P2-01: Fresh offline install MUST start with CloudFleetSamples = 0 (synthetic priors tracked separately in SyntheticSeedSamples)!
        var seeded = new MlModelState
        {
            CloudFleetSamples = 0,
            SyntheticSeedSamples = 1480,
            CpuPriors = CreateSeededPriors()
        };
        return seeded;
    }

    public static Dictionary<string, CpuFleetPrior> CreateSeededPriors() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["5600"] = new() { CpuKey = "5600", SampleCount = 180, MeanStableCo = -20, StdDevCo = 5.5, MeanAllCoreMHz = 4450, MeanGamingPeakMHz = 4650, MeanVoltageV = 1.185 },
        ["5600X"] = new() { CpuKey = "5600X", SampleCount = 210, MeanStableCo = -22, StdDevCo = 5.5, MeanAllCoreMHz = 4600, MeanGamingPeakMHz = 4800, MeanVoltageV = 1.200 },
        ["5800X"] = new() { CpuKey = "5800X", SampleCount = 160, MeanStableCo = -18, StdDevCo = 6.0, MeanAllCoreMHz = 4550, MeanGamingPeakMHz = 4850, MeanVoltageV = 1.215 },
        ["5800X3D"] = new() { CpuKey = "5800X3D", SampleCount = 240, MeanStableCo = -26, StdDevCo = 4.5, MeanAllCoreMHz = 4450, MeanGamingPeakMHz = 4550, MeanVoltageV = 1.140 },
        ["5900X"] = new() { CpuKey = "5900X", SampleCount = 110, MeanStableCo = -17, StdDevCo = 6.0, MeanAllCoreMHz = 4500, MeanGamingPeakMHz = 4900, MeanVoltageV = 1.210 },
        ["5950X"] = new() { CpuKey = "5950X", SampleCount = 90, MeanStableCo = -16, StdDevCo = 6.0, MeanAllCoreMHz = 4450, MeanGamingPeakMHz = 4950, MeanVoltageV = 1.205 },
        ["7600X"] = new() { CpuKey = "7600X", SampleCount = 130, MeanStableCo = -22, StdDevCo = 5.5, MeanAllCoreMHz = 5150, MeanGamingPeakMHz = 5450, MeanVoltageV = 1.180 },
        ["7700X"] = new() { CpuKey = "7700X", SampleCount = 95, MeanStableCo = -21, StdDevCo = 5.5, MeanAllCoreMHz = 5150, MeanGamingPeakMHz = 5500, MeanVoltageV = 1.185 },
        ["7800X3D"] = new() { CpuKey = "7800X3D", SampleCount = 320, MeanStableCo = -24, StdDevCo = 5.0, MeanAllCoreMHz = 4850, MeanGamingPeakMHz = 5050, MeanVoltageV = 1.095 },
        ["7950X"] = new() { CpuKey = "7950X", SampleCount = 80, MeanStableCo = -18, StdDevCo = 6.0, MeanAllCoreMHz = 5200, MeanGamingPeakMHz = 5650, MeanVoltageV = 1.190 },
        ["9600X"] = new() { CpuKey = "9600X", SampleCount = 75, MeanStableCo = -24, StdDevCo = 6.0, MeanAllCoreMHz = 5250, MeanGamingPeakMHz = 5500, MeanVoltageV = 1.155 },
        ["9700X"] = new() { CpuKey = "9700X", SampleCount = 85, MeanStableCo = -23, StdDevCo = 6.0, MeanAllCoreMHz = 5250, MeanGamingPeakMHz = 5550, MeanVoltageV = 1.160 },
        ["9800X3D"] = new() { CpuKey = "9800X3D", SampleCount = 260, MeanStableCo = -25, StdDevCo = 5.5, MeanAllCoreMHz = 5150, MeanGamingPeakMHz = 5325, MeanVoltageV = 1.145 },
        ["9950X"] = new() { CpuKey = "9950X", SampleCount = 65, MeanStableCo = -20, StdDevCo = 6.0, MeanAllCoreMHz = 5300, MeanGamingPeakMHz = 5700, MeanVoltageV = 1.175 }
    };
}
