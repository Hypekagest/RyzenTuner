using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class CrashGuardHealEvent
{
    public bool HealedGpu { get; init; }
    public bool HealedCpu { get; init; }
    public int? FailingCpuCoreIndex { get; init; }
    public RadeonTuningProfile? HealedGpuProfile { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Universal Auto-Healing "Game Crash Guard" (v5.1.8):
/// Lightweight background watchdog that monitors real Windows Event Log crash events while gaming:
/// - Display Driver TDR (Event ID 4101 — amdwddmg reset): automatically relaxes the active Radeon GPU profile
///   (disables VRAM Fast Timing first, adds +15 mV voltage, -25 MHz VRAM/Core, ensures Min Core has >= 500 MHz slack),
///   trains RadeonMlEngine with the real-game instability, and re-applies LIVE via ADLX!
/// - CPU Hardware Error (WHEA Event ID 18 / 19): identifies the exact failing core, backs off its Curve Optimizer
///   by +4 toward 0, trains SiliconMlEngine, and re-applies safely!
/// </summary>
public sealed class GameCrashGuardService
{
    private DateTime _lastGpuCheckUtc = DateTime.UtcNow;
    private DateTime _lastCpuCheckUtc = DateTime.UtcNow;
    private DateTime _lastGpuHealUtc = DateTime.MinValue;
    private DateTime _lastCpuHealUtc = DateTime.MinValue;

    public int TotalGpuAutoHeals { get; private set; }
    public int TotalCpuAutoHeals { get; private set; }

    public void ArmBaselineNow()
    {
        DateTime now = DateTime.UtcNow;
        _lastGpuCheckUtc = now;
        _lastCpuCheckUtc = now;
    }

    /// <summary>
    /// Computes a strictly safer auto-healed Radeon GPU profile after a real in-game TDR 4101 driver timeout.
    /// </summary>
    public static (RadeonTuningProfile Healed, string Details) HealGpuProfileAfterTdr(
        RadeonTuningProfile current,
        RadeonGpuSafetyEnvelope env,
        RadeonDriverReadback? rb = null)
    {
        var changes = new List<string>();
        bool coreOffsetMode = (rb is { UsesCoreClockOffsetMHz: true }) ||
                              (env.Generation == RadeonRdnaGeneration.Rdna4Rx9000 && current.MaxCoreClockMHz <= 1200);
        int voltHi = (!env.UsesVoltageOffsetMv && rb is { IsAvailable: true, HwVoltageHi: >= 1000 })
            ? Math.Min(rb.HwVoltageHi, env.MaxSafeVoltageMv)
            : env.MaxSafeVoltageMv;
        int vramLo = rb is { IsAvailable: true, HwVramLo: >= 1500 } ? rb.HwVramLo : 1800;
        int vramHi = Math.Max(vramLo, env.HardMaxVramClockMHz);
        int minCoreLo = rb is { IsAvailable: true, HwMinCoreLo: >= 500 } ? rb.HwMinCoreLo : 500;

        bool newFastTiming = current.VramFastTiming;
        if (newFastTiming)
        {
            newFastTiming = false;
            changes.Add("VRAM Fast Timing → OFF");
        }

        int newVolt = RadeonGpuBridge.SafeClamp(current.CoreVoltageOrOffsetMv + 25, env.MinSafeVoltageMv, voltHi);
        if (newVolt != current.CoreVoltageOrOffsetMv)
        {
            changes.Add($"Voltaggio {current.CoreVoltageOrOffsetMv} → {newVolt} mV (+25 mV)");
        }

        int newVram = RadeonGpuBridge.SafeClamp(current.VramClockMHz - 50, vramLo, vramHi);
        if (newVram != current.VramClockMHz)
        {
            changes.Add($"VRAM {current.VramClockMHz} → {newVram} MHz (-50 MHz)");
        }

        int newMaxClk;
        int newMinClk;
        if (coreOffsetMode)
        {
            int offLo = rb is { IsAvailable: true } ? Math.Max(Math.Min(rb.HwMaxCoreLo, rb.HwMaxCoreHi), -300) : -300;
            int offHi = rb is { IsAvailable: true } ? Math.Min(Math.Max(rb.HwMaxCoreLo, rb.HwMaxCoreHi), 300) : 300;
            newMaxClk = RadeonGpuBridge.SafeClamp(current.MaxCoreClockMHz - 25, offLo, offHi);
            if (newMaxClk != current.MaxCoreClockMHz)
            {
                changes.Add($"Core Offset {current.MaxCoreClockMHz:+#;-#;0} → {newMaxClk:+#;-#;0} MHz (-25 MHz)");
            }
            newMinClk = current.MinCoreClockMHz;
        }
        else
        {
            newMaxClk = RadeonGpuBridge.SafeClamp(current.MaxCoreClockMHz - 25, env.MinCoreClockMHz, env.HardMaxCoreClockMHz);
            if (newMaxClk != current.MaxCoreClockMHz)
            {
                changes.Add($"Core Max {current.MaxCoreClockMHz} → {newMaxClk} MHz (-25 MHz)");
            }

            int safeMinCeil = Math.Max(minCoreLo, newMaxClk - 500);
            newMinClk = Math.Min(current.MinCoreClockMHz, safeMinCeil);
            if (newMinClk != current.MinCoreClockMHz)
            {
                changes.Add($"Core Min rilassato → {newMinClk} MHz");
            }
        }

        var healed = RadeonGpuBridge.ClampProfile(new RadeonTuningProfile
        {
            Name = current.Name,
            MinCoreClockMHz = newMinClk,
            MaxCoreClockMHz = newMaxClk,
            CoreVoltageOrOffsetMv = newVolt,
            VramClockMHz = newVram,
            VramFastTiming = newFastTiming,
            PowerLimitPercent = current.PowerLimitPercent,
            ZeroRpmEnabled = current.ZeroRpmEnabled,
            MaxFanSpeedPercent = current.MaxFanSpeedPercent,
            CustomFanCurveEnabled = current.CustomFanCurveEnabled,
            FixedFanSpeedEnabled = current.FixedFanSpeedEnabled,
            FixedFanSpeedPercent = current.FixedFanSpeedPercent,
            FanTempsC = (int[])current.FanTempsC.Clone(),
            FanSpeedsPct = (int[])current.FanSpeedsPct.Clone(),
            UpdatedAtUtc = DateTime.UtcNow
        }, env, rb);

        string details = changes.Count > 0 ? string.Join(" • ", changes) : "Profilo già al pavimento sicuro Stock";
        return (healed, details);
    }

    /// <summary>
    /// Backs off an unstable CPU core's Curve Optimizer by +4 toward 0 after a real WHEA 18/19 error.
    /// </summary>
    public static int HealCpuCoreCoAfterWhea(int currentCo, RyzenSafetyEnvelope env)
    {
        if (currentCo >= 0) return currentCo;
        return env.ClampCo(Math.Min(0, currentCo + 4));
    }

    /// <summary>
    /// Polls for any NEW real-game GPU TDR 4101 event since the last check (with 20s cooldown to avoid double-healing).
    /// </summary>
    public CrashGuardHealEvent? PollGpuTdrAndHeal(
        RadeonGpuBridge bridge,
        RadeonMlEngine mlEngine,
        RadeonTuningProfile currentProfile,
        double currentHotspotC)
    {
        DateTime now = DateTime.UtcNow;
        DateTime since = _lastGpuCheckUtc;
        _lastGpuCheckUtc = now;

        if (!bridge.DetectedGpu.Safety.IsSupported) return null;
        if ((now - _lastGpuHealUtc).TotalSeconds < 20) return null;

        // Only heal if the GPU is actually running a custom (non-factory) tuning profile
        if (bridge.LastDriverReadback.IsAvailable && bridge.LastDriverReadback.IsAtFactory) return null;

        if (!RadeonStressAutoTuner.HasRecentDisplayTdr4101(since)) return null;

        _lastGpuHealUtc = now;
        TotalGpuAutoHeals++;

        // Train Radeon AI with exact per-GPU hard limits from the real in-game crash immediately!
        mlEngine.ObserveGpuTest(bridge.DetectedGpu, currentProfile, passed: false, hotspotC: currentHotspotC > 10 ? currentHotspotC : 80.0, driverReadback: bridge.LastDriverReadback);

        var (healed, details) = HealGpuProfileAfterTdr(currentProfile, bridge.DetectedGpu.Safety, bridge.LastDriverReadback);
        bridge.ApplyProfileLive(healed);

        return new CrashGuardHealEvent
        {
            HealedGpu = true,
            HealedGpuProfile = healed,
            Summary = $"🛡 Game Crash Guard: rilevato crash driver GPU (TDR 4101) in gioco! Auto-stabilizzato: {details} — Radeon AI aggiornata automaticamente."
        };
    }

    /// <summary>
    /// Polls for any NEW real-game CPU WHEA 18/19 error and returns the failing core index (or -1 if unmapped/global) to heal.
    /// </summary>
    public int? PollNewCpuWheaCore(WheaMonitorService wheaService, CpuTopologyInfo topology)
    {
        DateTime now = DateTime.UtcNow;
        DateTime since = _lastCpuCheckUtc;
        _lastCpuCheckUtc = now;

        if ((now - _lastCpuHealUtc).TotalSeconds < 20) return null;

        var recent = wheaService.QueryRecentWheaEvents(topology, since.AddSeconds(-2), 5);
        var hit = recent.FirstOrDefault();
        if (hit == null) return null;

        _lastCpuHealUtc = now;
        TotalCpuAutoHeals++;
        // Never falsely blame Core #0 when WHEA has no APIC ID (e.g. PCIe/memory/Northbridge WHEA): return -1 for global handling!
        return hit.MappedPhysicalCore ?? -1;
    }
}
