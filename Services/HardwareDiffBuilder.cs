using System.Globalization;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Snapshot of the last hardware state applied to SMU or GPU driver, used both for
/// Pre-Apply Diff Preview and for automatic Dead-Man Switch rollback.
/// </summary>
public sealed class AppliedCpuSnapshot
{
    public OperatingMode Mode { get; init; }
    public int PptW { get; init; }
    public int TdcA { get; init; }
    public int EdcA { get; init; }
    public int ThermalLimitC { get; init; }
    public int BoostOverrideMHz { get; init; }
    public int ManualFreqMHz { get; init; }
    public double ManualVoltageV { get; init; }
    public Dictionary<int, int> PerCoreCoOffsets { get; init; } = new();
    public DateTime CapturedUtc { get; init; } = DateTime.UtcNow;

    public static AppliedCpuSnapshot FromProfile(TuningProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new AppliedCpuSnapshot
        {
            Mode = profile.Mode,
            PptW = profile.PptWatts,
            TdcA = profile.TdcAmps,
            EdcA = profile.EdcAmps,
            ThermalLimitC = profile.ThermalThrottleLimitC,
            BoostOverrideMHz = profile.MaxBoostOverrideMHz,
            ManualFreqMHz = profile.ManualAllCoreFreqMHz,
            ManualVoltageV = Math.Round(profile.ManualVoltageV, 3),
            PerCoreCoOffsets = new Dictionary<int, int>(profile.PerCoreCoOffsets),
            CapturedUtc = DateTime.UtcNow
        };
    }
}

public sealed class HardwareDiffResult
{
    public bool HasChanges => Changes.Count > 0;
    public IReadOnlyList<string> Changes { get; init; } = Array.Empty<string>();
    public bool RequiresDeadManSwitch { get; init; }
    public string SummaryLine => HasChanges
        ? string.Join("  |  ", Changes)
        : "Nessuna modifica hardware in sospeso rispetto all'ultimo stato applicato.";
}

/// <summary>
/// Computes concise, human-readable pre-apply hardware diffs before writing to SMU or GPU drivers,
/// and flags aggressive voltage/frequency deltas that warrant a 15-second Dead-Man Switch confirmation.
/// </summary>
public static class HardwareDiffBuilder
{
    public static HardwareDiffResult BuildCpuDiff(AppliedCpuSnapshot? baseline, TuningProfile pending, RyzenSafetyEnvelope safety)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(safety);

        var changes = new List<string>();
        bool needsDeadMan = false;

        if (baseline == null)
        {
            changes.Add($"Modo: {FormatMode(pending.Mode)}");
            if (pending.Mode == OperatingMode.ManualAllCoreOc)
            {
                changes.Add($"All-Core: {pending.ManualAllCoreFreqMHz} MHz @ {pending.ManualVoltageV.ToString("F3", CultureInfo.InvariantCulture)}V");
                needsDeadMan = true;
            }
            else if (pending.Mode is OperatingMode.Pbo2CurveOptimizer or OperatingMode.HybridOcDynamic)
            {
                changes.Add($"PBO: {pending.PptWatts}W/{pending.TdcAmps}A/{pending.EdcAmps}A");
                if (pending.PerCoreCoOffsets.Count > 0)
                {
                    int minCo = pending.PerCoreCoOffsets.Values.Min();
                    int maxCo = pending.PerCoreCoOffsets.Values.Max();
                    changes.Add(minCo == maxCo ? $"CO: {minCo:+#;-#;0}" : $"CO: {minCo}..{maxCo}");
                }
            }
            return new HardwareDiffResult { Changes = changes, RequiresDeadManSwitch = needsDeadMan };
        }

        if (baseline.Mode != pending.Mode)
        {
            changes.Add($"Modo: {FormatMode(baseline.Mode)} → {FormatMode(pending.Mode)}");
            if (pending.Mode == OperatingMode.ManualAllCoreOc)
                needsDeadMan = true;
        }

        if (baseline.PptW != pending.PptWatts || baseline.TdcA != pending.TdcAmps || baseline.EdcA != pending.EdcAmps)
        {
            changes.Add($"PBO: {baseline.PptW}/{baseline.TdcA}/{baseline.EdcA} → {pending.PptWatts}W/{pending.TdcAmps}A/{pending.EdcAmps}A");
        }

        if (baseline.ThermalLimitC != pending.ThermalThrottleLimitC)
        {
            changes.Add($"Temp Max: {baseline.ThermalLimitC}°C → {pending.ThermalThrottleLimitC}°C");
        }

        if (baseline.BoostOverrideMHz != pending.MaxBoostOverrideMHz)
        {
            changes.Add($"Fmax: +{baseline.BoostOverrideMHz} → +{pending.MaxBoostOverrideMHz} MHz");
        }

        if (pending.Mode is OperatingMode.ManualAllCoreOc or OperatingMode.HybridOcDynamic)
        {
            if (baseline.ManualFreqMHz != pending.ManualAllCoreFreqMHz)
            {
                changes.Add($"Freq OC: {baseline.ManualFreqMHz} → {pending.ManualAllCoreFreqMHz} MHz");
                if (pending.Mode == OperatingMode.ManualAllCoreOc &&
                    Math.Abs(pending.ManualAllCoreFreqMHz - baseline.ManualFreqMHz) >= 50)
                    needsDeadMan = true;
            }
            if (Math.Abs(baseline.ManualVoltageV - pending.ManualVoltageV) >= 0.004)
            {
                changes.Add($"Vcore: {baseline.ManualVoltageV.ToString("F3", CultureInfo.InvariantCulture)}V → {pending.ManualVoltageV.ToString("F3", CultureInfo.InvariantCulture)}V");
                if (pending.Mode == OperatingMode.ManualAllCoreOc &&
                    (pending.ManualVoltageV > safety.RecommendedMaxDailyVoltageV ||
                     Math.Abs(pending.ManualVoltageV - baseline.ManualVoltageV) >= 0.025))
                    needsDeadMan = true;
            }
        }

        // Summarize per-core CO diffs compactly
        var changedCores = new List<string>();
        foreach (var kv in pending.PerCoreCoOffsets.OrderBy(k => k.Key))
        {
            int oldVal = baseline.PerCoreCoOffsets.TryGetValue(kv.Key, out int v) ? v : 0;
            if (oldVal != kv.Value)
            {
                changedCores.Add($"C{kv.Key}:{oldVal}→{kv.Value}");
            }
        }
        if (changedCores.Count > 0)
        {
            changes.Add(changedCores.Count <= 3
                ? $"CO ({string.Join(", ", changedCores)})"
                : $"CO modificato su {changedCores.Count} core (range {pending.PerCoreCoOffsets.Values.Min()}..{pending.PerCoreCoOffsets.Values.Max()})");
        }

        return new HardwareDiffResult
        {
            Changes = changes,
            RequiresDeadManSwitch = needsDeadMan
        };
    }

    public static HardwareDiffResult BuildRadeonDiff(RadeonTuningProfile? baseline, RadeonTuningProfile pending, RadeonGpuSafetyEnvelope safety)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(safety);

        var changes = new List<string>();
        bool needsDeadMan = false;

        if (baseline == null)
        {
            changes.Add($"Core: {pending.MinCoreClockMHz}–{pending.MaxCoreClockMHz} MHz");
            changes.Add($"Volt: {pending.CoreVoltageOrOffsetMv} mV");
            changes.Add($"VRAM: {pending.VramClockMHz} MHz");
            changes.Add($"PL: {pending.PowerLimitPercent:+#;-#;0}%");
            bool aggressiveUv = safety.UsesVoltageOffsetMv
                ? pending.CoreVoltageOrOffsetMv <= -60
                : pending.CoreVoltageOrOffsetMv <= safety.DefaultVoltageMv - 45;
            bool aggressiveOc = (!safety.UsesVoltageOffsetMv && pending.MaxCoreClockMHz >= safety.DefaultMaxCoreClockMHz + 100) ||
                                pending.VramClockMHz >= safety.DefaultVramClockMHz + 60;
            needsDeadMan = aggressiveUv || aggressiveOc;
            return new HardwareDiffResult { Changes = changes, RequiresDeadManSwitch = needsDeadMan };
        }

        if (baseline.MinCoreClockMHz != pending.MinCoreClockMHz || baseline.MaxCoreClockMHz != pending.MaxCoreClockMHz)
        {
            changes.Add($"Core: {baseline.MinCoreClockMHz}–{baseline.MaxCoreClockMHz} → {pending.MinCoreClockMHz}–{pending.MaxCoreClockMHz} MHz");
            if (Math.Abs(pending.MaxCoreClockMHz - baseline.MaxCoreClockMHz) >= 75)
                needsDeadMan = true;
        }

        if (baseline.CoreVoltageOrOffsetMv != pending.CoreVoltageOrOffsetMv)
        {
            changes.Add($"Volt: {baseline.CoreVoltageOrOffsetMv} → {pending.CoreVoltageOrOffsetMv} mV");
            if (baseline.CoreVoltageOrOffsetMv - pending.CoreVoltageOrOffsetMv >= 35 ||
                (!safety.UsesVoltageOffsetMv && pending.CoreVoltageOrOffsetMv <= safety.DefaultVoltageMv - 50) ||
                (safety.UsesVoltageOffsetMv && pending.CoreVoltageOrOffsetMv <= -65))
                needsDeadMan = true;
        }

        if (baseline.VramClockMHz != pending.VramClockMHz || baseline.VramFastTiming != pending.VramFastTiming)
        {
            string ft = pending.VramFastTiming ? " (FT)" : string.Empty;
            changes.Add($"VRAM: {baseline.VramClockMHz} → {pending.VramClockMHz} MHz{ft}");
            if (Math.Abs(pending.VramClockMHz - baseline.VramClockMHz) >= 50 || baseline.VramFastTiming != pending.VramFastTiming)
                needsDeadMan = true;
        }

        if (baseline.PowerLimitPercent != pending.PowerLimitPercent)
        {
            changes.Add($"PL: {baseline.PowerLimitPercent:+#;-#;0}% → {pending.PowerLimitPercent:+#;-#;0}%");
        }

        if (baseline.FixedFanSpeedEnabled != pending.FixedFanSpeedEnabled ||
            baseline.CustomFanCurveEnabled != pending.CustomFanCurveEnabled ||
            baseline.ZeroRpmEnabled != pending.ZeroRpmEnabled ||
            (pending.FixedFanSpeedEnabled && baseline.FixedFanSpeedPercent != pending.FixedFanSpeedPercent))
        {
            changes.Add(pending.FixedFanSpeedEnabled
                ? $"Ventola: Fissa {pending.FixedFanSpeedPercent}%"
                : (pending.CustomFanCurveEnabled ? "Ventola: Curva Custom" : "Ventola: Auto"));
        }

        return new HardwareDiffResult
        {
            Changes = changes,
            RequiresDeadManSwitch = needsDeadMan
        };
    }

    private static string FormatMode(OperatingMode mode) => mode switch
    {
        OperatingMode.StockEco => "Stock/Eco",
        OperatingMode.Pbo2CurveOptimizer => "PBO2+CO",
        OperatingMode.HybridOcDynamic => "Hybrid OC",
        OperatingMode.ManualAllCoreOc => "Manual OC",
        _ => mode.ToString()
    };
}
