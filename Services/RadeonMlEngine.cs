using System.IO;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Hard, persistent per-GPU stability boundaries learned from real tests, TDR crashes,
/// and user crash reports. Unlike a tiny sigmoid bias drift, these hard bounds IMMEDIATELY
/// prevent the AI from ever recommending a VRAM clock or undervolt that already crashed this GPU!
/// </summary>
public sealed class RadeonPerGpuLearnedLimits
{
    public string GpuKey { get; set; } = string.Empty;
    public int? LowestFailedVramMHz { get; set; }
    public int? MaxProvenStableVramMHz { get; set; }
    public int? HighestFailedVoltageMv { get; set; }
    public int? MinProvenStableVoltageMv { get; set; }
    public int? LowestFailedMaxCoreMHz { get; set; }
    public int? MaxProvenStableCoreMHz { get; set; }
    public bool FastTimingCausedFailure { get; set; }
    public int PassedTests { get; set; }
    public int FailedTests { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class RadeonMlState
{
    public double WeightUndervolt { get; set; } = -0.45;
    public double WeightVramPush { get; set; } = -0.30;
    public double Bias { get; set; } = 1.40;
    public int LocalSamples { get; set; }
    // P2-01: Separate synthetic seed baseline from actual remote fleet downloads (starts at 0 offline!)
    public int FleetSamples { get; set; }
    public int SyntheticSeedSamples { get; set; } = 480;
    public Dictionary<string, RadeonPerGpuLearnedLimits> PerGpuLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// RDNA 2/3/4 Machine Learning &amp; Real Per-GPU Hard-Bounded Sweet-Spot Advisor:
/// - Conservative universal defaults on first run (-20 mV RDNA 2/3, -15 mV offset RDNA 4,
///   factory Core Max, relaxed Min Core, VRAM ~+40 MHz capped at HwVramHi - 50, Fast Timing OFF).
/// - REAL persistent learning per GPU: if a VRAM clock crashes (e.g. 2150 MHz), it IMMEDIATELY
///   locks future AI predictions to &lt;= 2100 MHz (or MaxProvenStableVramMHz).
///   If a Core Voltage crashes (e.g. 1140 mV), it IMMEDIATELY floors future AI predictions
///   to &gt;= 1165 mV (never repeating the same failing undervolt!).
/// </summary>
public sealed class RadeonMlEngine
{
    private const int VramFailBackoffMHz = 50;
    private const int VoltageFailBackoffMv = 25;
    private const int CoreFailBackoffMHz = 25;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _modelPath;

    public RadeonMlState State { get; private set; }

    public RadeonMlEngine(string profilesDirectory)
    {
        _modelPath = Path.Combine(profilesDirectory, "_radeon_ml_model.json");
        State = Load();
    }

    private static string NormalizeGpuKey(RadeonGpuInfo? gpu)
    {
        if (gpu == null || string.IsNullOrWhiteSpace(gpu.AdapterName)) return "UNKNOWN_RADEON";
        return gpu.AdapterName.Trim().ToUpperInvariant();
    }

    private RadeonPerGpuLearnedLimits GetOrCreateGpuLimits(RadeonGpuInfo? gpu)
    {
        string key = NormalizeGpuKey(gpu);
        State.PerGpuLimits ??= new Dictionary<string, RadeonPerGpuLearnedLimits>(StringComparer.OrdinalIgnoreCase);
        if (!State.PerGpuLimits.TryGetValue(key, out var limits))
        {
            limits = new RadeonPerGpuLearnedLimits { GpuKey = key };
            State.PerGpuLimits[key] = limits;
        }
        return limits;
    }

    private RadeonPerGpuLearnedLimits? TryGetGpuLimits(RadeonGpuInfo? gpu)
    {
        string key = NormalizeGpuKey(gpu);
        if (State.PerGpuLimits != null && State.PerGpuLimits.TryGetValue(key, out var limits))
            return limits;
        return null;
    }

    private RadeonMlState Load()
    {
        try
        {
            if (File.Exists(_modelPath))
            {
                var loaded = JsonSerializer.Deserialize<RadeonMlState>(File.ReadAllText(_modelPath), JsonOptions);
                if (loaded != null)
                {
                    loaded.PerGpuLimits ??= new Dictionary<string, RadeonPerGpuLearnedLimits>(StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
        }
        catch { }
        return new RadeonMlState();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_modelPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            State.UpdatedAtUtc = DateTime.UtcNow;
            File.WriteAllText(_modelPath, JsonSerializer.Serialize(State, JsonOptions));
        }
        catch { }
    }

    public string GetLearnedLimitsSummary(RadeonGpuInfo gpu)
    {
        var l = TryGetGpuLimits(gpu);
        if (l == null || (l.PassedTests == 0 && l.FailedTests == 0))
        {
            return "AI pronta (nessun crash registrato — limiti conservativi universali attivi)";
        }

        var parts = new List<string>();
        if (l.LowestFailedVramMHz.HasValue)
            parts.Add($"VRAM ≤ {l.LowestFailedVramMHz.Value - VramFailBackoffMHz} MHz (crash @{l.LowestFailedVramMHz.Value})");
        else if (l.MaxProvenStableVramMHz.HasValue)
            parts.Add($"VRAM provata {l.MaxProvenStableVramMHz.Value} MHz");

        if (l.HighestFailedVoltageMv.HasValue)
            parts.Add($"Volt ≥ {l.HighestFailedVoltageMv.Value + VoltageFailBackoffMv} mV (crash @{l.HighestFailedVoltageMv.Value})");
        else if (l.MinProvenStableVoltageMv.HasValue)
            parts.Add($"Volt provato {l.MinProvenStableVoltageMv.Value} mV");

        if (l.FastTimingCausedFailure) parts.Add("FastTiming bloccato OFF");
        parts.Add($"Test: {l.PassedTests} OK / {l.FailedTests} Fail");

        return "AI Appresa: " + string.Join(" • ", parts);
    }

    public void ResetLearnedLimits(RadeonGpuInfo gpu)
    {
        string key = NormalizeGpuKey(gpu);
        if (State.PerGpuLimits != null && State.PerGpuLimits.Remove(key))
        {
            Save();
        }
    }

    /// <summary>
    /// Generates a universal Gaming-Safe AI Sweet-Spot profile tailored to ANY AMD Radeon RX 6000 / 7000 / 9000 SKU,
    /// STRICTLY obeying hard per-GPU bounds learned from every past crash/TDR and stability test!
    /// </summary>
    public RadeonTuningProfile PredictSweetSpotProfile(RadeonGpuInfo gpu, RadeonDriverReadback? driverReadback = null)
    {
        var env = gpu.Safety;
        if (!env.IsSupported)
        {
            return new RadeonTuningProfile { Name = "Non supportata (Solo RX 6000–9000)" };
        }

        var learned = TryGetGpuLimits(gpu);
        bool usesClockOffset = driverReadback?.UsesCoreClockOffsetMHz == true;
        bool usesVoltOffset = env.UsesVoltageOffsetMv || (driverReadback?.UsesVoltageOffsetMvFromHw == true);

        int hwVoltHi;
        int hwVoltLo;
        if (usesVoltOffset)
        {
            hwVoltLo = (driverReadback is { IsAvailable: true, UsesVoltageOffsetMvFromHw: true })
                ? Math.Max(Math.Min(driverReadback.HwVoltageLo, driverReadback.HwVoltageHi), env.MinSafeVoltageMv)
                : env.MinSafeVoltageMv;
            hwVoltHi = (driverReadback is { IsAvailable: true, UsesVoltageOffsetMvFromHw: true })
                ? Math.Min(Math.Max(driverReadback.HwVoltageLo, driverReadback.HwVoltageHi), env.MaxSafeVoltageMv)
                : env.MaxSafeVoltageMv;
            if (hwVoltLo > hwVoltHi) { hwVoltLo = env.MinSafeVoltageMv; hwVoltHi = env.MaxSafeVoltageMv; }
        }
        else
        {
            hwVoltHi = (driverReadback is { IsAvailable: true, HwVoltageHi: >= 1000 })
                ? Math.Min(driverReadback.HwVoltageHi, env.MaxSafeVoltageMv)
                : env.MaxSafeVoltageMv;
            hwVoltLo = (driverReadback is { IsAvailable: true, HwVoltageLo: >= 700 })
                ? Math.Max(driverReadback.HwVoltageLo, env.MinSafeVoltageMv)
                : env.MinSafeVoltageMv;
            if (hwVoltLo > hwVoltHi) { hwVoltLo = env.MinSafeVoltageMv; hwVoltHi = env.MaxSafeVoltageMv; }
        }

        // 1. CONSERVATIVE UNIVERSAL CORE VOLTAGE (-20 mV on RDNA 2/3, -15 mV offset on RDNA 4!)
        int targetVolt = usesVoltOffset
            ? RadeonGpuBridge.SafeClamp(-15, hwVoltLo, hwVoltHi)
            : RadeonGpuBridge.SafeClamp(hwVoltHi - 20, hwVoltLo, hwVoltHi);

        // Hard learning override: NEVER recommend a voltage at or below a known crash voltage!
        if (learned?.HighestFailedVoltageMv is int failedVolt)
        {
            int safeFloorVolt = RadeonGpuBridge.SafeClamp(failedVolt + VoltageFailBackoffMv, hwVoltLo, hwVoltHi);
            if (targetVolt < safeFloorVolt) targetVolt = safeFloorVolt;
        }
        else if (learned?.MinProvenStableVoltageMv is int provenVolt && provenVolt < targetVolt)
        {
            // Keep a +15 mV cushion above proven benchmark edge
            targetVolt = RadeonGpuBridge.SafeClamp(provenVolt + 15, hwVoltLo, hwVoltHi);
        }

        // 2. CONSERVATIVE CORE MAX CLOCK
        // Supports BOTH RDNA 2/3 absolute MHz (1400..3200) AND RDNA 4 (RX 9000) offset MHz (-500..+1000)!
        int targetMaxClk;
        int targetMinClk;
        if (usesClockOffset)
        {
            int offLo = Math.Max(Math.Min(driverReadback!.HwMaxCoreLo, driverReadback.HwMaxCoreHi), -300);
            int offHi = Math.Min(Math.Max(driverReadback.HwMaxCoreLo, driverReadback.HwMaxCoreHi), 300);
            if (offLo > offHi) { offLo = -200; offHi = 200; }
            targetMaxClk = RadeonGpuBridge.SafeClamp(0, offLo, offHi); // 0 MHz factory stock offset by default
            if (learned?.LowestFailedMaxCoreMHz is int failedOff)
            {
                targetMaxClk = RadeonGpuBridge.SafeClamp(Math.Min(targetMaxClk, failedOff - CoreFailBackoffMHz), offLo, offHi);
            }
            int minLo = Math.Min(driverReadback.HwMinCoreLo, driverReadback.HwMinCoreHi);
            int minHi = Math.Max(driverReadback.HwMinCoreLo, driverReadback.HwMinCoreHi);
            targetMinClk = RadeonGpuBridge.SafeClamp(driverReadback.MinCoreClockMHz, minLo, minHi);
        }
        else
        {
            int hwMaxClkHi = (driverReadback is { IsAvailable: true } && driverReadback.HwMaxCoreHi >= env.MinCoreClockMHz)
                ? Math.Min(driverReadback.HwMaxCoreHi, env.HardMaxCoreClockMHz)
                : env.HardMaxCoreClockMHz;
            if (hwMaxClkHi < env.MinCoreClockMHz) hwMaxClkHi = env.HardMaxCoreClockMHz;

            targetMaxClk = (driverReadback is { IsAvailable: true, IsAtFactory: true, MaxCoreClockMHz: >= 1800 })
                ? RadeonGpuBridge.SafeClamp(driverReadback.MaxCoreClockMHz, env.MinCoreClockMHz, hwMaxClkHi)
                : RadeonGpuBridge.SafeClamp(env.DefaultMaxCoreClockMHz, env.MinCoreClockMHz, hwMaxClkHi);

            if (learned?.LowestFailedMaxCoreMHz is int failedCore)
            {
                targetMaxClk = RadeonGpuBridge.SafeClamp(Math.Min(targetMaxClk, failedCore - CoreFailBackoffMHz), env.MinCoreClockMHz, hwMaxClkHi);
            }

            // Relaxed Min Core Clock (never chokes DX12 / menu load transitions!)
            int hwMinLo = (driverReadback is { IsAvailable: true, HwMinCoreLo: >= 300 and <= 2000 }) ? driverReadback.HwMinCoreLo : 500;
            targetMinClk = RadeonGpuBridge.SafeClamp(targetMaxClk - 800, hwMinLo, Math.Max(hwMinLo, targetMaxClk - 600));
        }

        // 3. CONSERVATIVE VRAM CLOCK (NEVER slam VBIOS ceiling; hard-respect learned crash ceiling!)
        int hwVramLo = driverReadback is { IsAvailable: true, HwVramLo: >= 1200 } ? driverReadback.HwVramLo : Math.Max(1800, env.DefaultVramClockMHz - 40);
        int hwVramHi = driverReadback is { IsAvailable: true, HwVramHi: > 1400 } ? Math.Min(driverReadback.HwVramHi, env.HardMaxVramClockMHz) : env.HardMaxVramClockMHz;
        if (hwVramLo > hwVramHi) { hwVramLo = Math.Min(hwVramLo, env.HardMaxVramClockMHz); hwVramHi = env.HardMaxVramClockMHz; }

        // Default: +25% of range capped at +40 MHz (on RX 6900 XT 2000..2150 -> 2038 MHz!),
        // and NEVER higher than HwVramHi - 50 MHz (2100 MHz max on RX 6900 XT!) unless manually overridden.
        int span = Math.Max(0, hwVramHi - hwVramLo);
        int safeVramPush = span > 0 ? Math.Min(40, (int)Math.Round(span * 0.25)) : 0;
        int safeVramCeil = Math.Max(hwVramLo, hwVramHi - 50);
        int targetVram = driverReadback is { IsAvailable: true, HwVramLo: >= 1200 }
            ? RadeonGpuBridge.SafeClamp(hwVramLo + safeVramPush, hwVramLo, safeVramCeil)
            : RadeonGpuBridge.SafeClamp(env.DefaultVramClockMHz, hwVramLo, safeVramCeil);

        // HARD LEARNING OVERRIDE: if GPU ever crashed at VRAM X (e.g. 2150), NEVER recommend > X - 50 (e.g. 2100)!
        if (learned?.LowestFailedVramMHz is int failedVram)
        {
            int hardLearnedVramCeil = RadeonGpuBridge.SafeClamp(failedVram - VramFailBackoffMHz, hwVramLo, hwVramHi);
            if (targetVram > hardLearnedVramCeil) targetVram = hardLearnedVramCeil;
            if (learned.MaxProvenStableVramMHz is int provenVram && provenVram <= hardLearnedVramCeil && provenVram > targetVram)
            {
                targetVram = RadeonGpuBridge.SafeClamp(provenVram, hwVramLo, hardLearnedVramCeil);
            }
        }
        else if (learned?.MaxProvenStableVramMHz is int provenStableVram && provenStableVram > targetVram)
        {
            targetVram = RadeonGpuBridge.SafeClamp(provenStableVram, hwVramLo, safeVramCeil);
        }

        // Moderate Power Limit (+5% universal headroom)
        int plHi = driverReadback?.IsAvailable == true ? Math.Max(driverReadback.HwPowerLimitLo, driverReadback.HwPowerLimitHi) : env.MaxPowerLimitPct;
        int targetPl = Math.Min(plHi, 5);

        return RadeonGpuBridge.ClampProfile(new RadeonTuningProfile
        {
            Name = $"Radeon Gaming Safe ({gpu.Generation})",
            MinCoreClockMHz = targetMinClk,
            MaxCoreClockMHz = targetMaxClk,
            CoreVoltageOrOffsetMv = targetVolt,
            VramClockMHz = targetVram,
            VramFastTiming = false, // Always OFF by default for universal crash-free gaming!
            PowerLimitPercent = targetPl,
            ZeroRpmEnabled = true,
            MaxFanSpeedPercent = 75
        }, env, driverReadback);
    }

    /// <summary>
    /// Evaluates a VRAM clock escalation curve to detect silent GDDR6 ECC error-correction regression.
    /// </summary>
    public static (int OptimalVramMHz, bool EccRegressionDetected, string Explanation) DetectVramEccCliff(
        IReadOnlyList<(int VramMHz, double Score)> samples)
    {
        if (samples == null || samples.Count == 0)
            return (0, false, "Nessun campione VRAM.");

        int bestMhz = samples[0].VramMHz;
        double bestScore = samples[0].Score;
        bool eccDetected = false;

        foreach (var (mhz, score) in samples)
        {
            if (score > bestScore)
            {
                bestScore = score;
                bestMhz = mhz;
            }
            else if (mhz > bestMhz && bestScore > 0 && ((bestScore - score) / bestScore) >= 0.015)
            {
                eccDetected = true;
                break;
            }
        }

        string msg = eccDetected
            ? $"VRAM ECC Regression rilevata oltre {bestMhz} MHz! Le correzioni silenziose ECC riducono gli FPS: frequenza ottimale bloccata a {bestMhz} MHz."
            : $"Scaling VRAM pulito senza interventi ECC fino a {bestMhz} MHz.";

        return (bestMhz, eccDetected, msg);
    }

    /// <summary>
    /// Records a real GPU stability outcome WITH exact per-GPU hard limits (VRAM ceiling, Voltage floor,
    /// Core ceiling, FastTiming lock) so the AI IMMEDIATELY learns from every crash!
    /// </summary>
    public void ObserveGpuTest(RadeonGpuInfo? gpu, RadeonTuningProfile profile, bool passed, double hotspotC, RadeonDriverReadback? driverReadback = null)
    {
        var env = gpu?.Safety ?? new RadeonGpuSafetyEnvelope { Generation = RadeonRdnaGeneration.Rdna2Rx6000, IsSupported = true };
        var limits = GetOrCreateGpuLimits(gpu);
        bool reallyStable = passed && hotspotC < env.MaxSafeHotspotC;

        int vramFloor = driverReadback is { IsAvailable: true, HwVramLo: >= 1500 } ? driverReadback.HwVramLo : Math.Max(1800, env.DefaultVramClockMHz - 40);
        int voltCeil = (!env.UsesVoltageOffsetMv && driverReadback is { IsAvailable: true, HwVoltageHi: >= 1000 })
            ? Math.Min(driverReadback.HwVoltageHi, env.MaxSafeVoltageMv)
            : env.MaxSafeVoltageMv;

        if (reallyStable)
        {
            limits.PassedTests++;
            if (!limits.MaxProvenStableVramMHz.HasValue || profile.VramClockMHz > limits.MaxProvenStableVramMHz.Value)
                limits.MaxProvenStableVramMHz = profile.VramClockMHz;
            if (!limits.MinProvenStableVoltageMv.HasValue || profile.CoreVoltageOrOffsetMv < limits.MinProvenStableVoltageMv.Value)
                limits.MinProvenStableVoltageMv = profile.CoreVoltageOrOffsetMv;
            if (!limits.MaxProvenStableCoreMHz.HasValue || profile.MaxCoreClockMHz > limits.MaxProvenStableCoreMHz.Value)
                limits.MaxProvenStableCoreMHz = profile.MaxCoreClockMHz;
        }
        else
        {
            limits.FailedTests++;
            // Record hard failure bounds ONLY for settings that are actually pushed beyond stock/safe baseline!
            if (profile.VramClockMHz > vramFloor)
            {
                if (!limits.LowestFailedVramMHz.HasValue || profile.VramClockMHz < limits.LowestFailedVramMHz.Value)
                    limits.LowestFailedVramMHz = profile.VramClockMHz;
            }
            if ((env.UsesVoltageOffsetMv && profile.CoreVoltageOrOffsetMv < 0) ||
                (!env.UsesVoltageOffsetMv && profile.CoreVoltageOrOffsetMv < voltCeil))
            {
                if (!limits.HighestFailedVoltageMv.HasValue || profile.CoreVoltageOrOffsetMv > limits.HighestFailedVoltageMv.Value)
                    limits.HighestFailedVoltageMv = profile.CoreVoltageOrOffsetMv;
            }
            if (profile.MaxCoreClockMHz > env.DefaultMaxCoreClockMHz)
            {
                if (!limits.LowestFailedMaxCoreMHz.HasValue || profile.MaxCoreClockMHz < limits.LowestFailedMaxCoreMHz.Value)
                    limits.LowestFailedMaxCoreMHz = profile.MaxCoreClockMHz;
            }
            if (profile.VramFastTiming)
                limits.FastTimingCausedFailure = true;
        }
        limits.UpdatedAtUtc = DateTime.UtcNow;

        // Also update the Online SGD logistic weights for cross-feature confidence
        double uvAgg = env.UsesVoltageOffsetMv
            ? Math.Abs(profile.CoreVoltageOrOffsetMv) / 100.0
            : Math.Max(0, (env.MaxSafeVoltageMv - profile.CoreVoltageOrOffsetMv) / 150.0);
        double vramPush = Math.Max(0, (profile.VramClockMHz - env.DefaultVramClockMHz) / 200.0);

        double logit = State.Bias + State.WeightUndervolt * uvAgg + State.WeightVramPush * vramPush;
        double pred = 1.0 / (1.0 + Math.Exp(-logit));
        double target = reallyStable ? 1.0 : 0.0;
        double err = target - pred;
        const double lr = 0.20;

        State.Bias = Math.Clamp(State.Bias + lr * err, -2.0, 3.0);
        State.WeightUndervolt = Math.Clamp(State.WeightUndervolt + lr * err * uvAgg, -2.0, 0.5);
        State.WeightVramPush = Math.Clamp(State.WeightVramPush + lr * err * vramPush, -2.0, 0.5);
        State.LocalSamples++;
        Save();
    }

    // Legacy compatibility overload
    public void ObserveGpuTest(RadeonTuningProfile profile, RadeonGpuSafetyEnvelope env, bool passed, double hotspotC)
        => ObserveGpuTest(new RadeonGpuInfo { AdapterName = env.ArchitectureLabel, Safety = env, Generation = env.Generation }, profile, passed, hotspotC);
}
