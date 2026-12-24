using RyzenTuner.Models;

namespace RyzenTuner.Services;

public enum HybridOcState
{
    Inactive,
    ProfileP1GamingPbo,
    ProfileP2HeavyAllCore,
    SafetyReverted
}

public sealed class HybridOcTransitionEventArgs : EventArgs
{
    public HybridOcState NewState { get; init; }
    public string Reason { get; init; } = string.Empty;
    public SmuApplyResult? ApplyResult { get; init; }
}

/// <summary>
/// Dynamic Hybrid OC Engine (inspired by Hydra Hybrid OC):
/// - P1 (Light/Gaming): PBO2 + Per-Core Curve Optimizer for peak single-core boost
/// - P2 (Heavy All-Core): Safe All-Core Frequency + Undervolt VID when sustained load >= threshold
/// - Watchdog: Automatically reverts to P1/Stock if Temperature > ThermalAbortC or WHEA fires.
/// </summary>
public sealed class HybridOcEngine
{
    private readonly RyzenSmuBridge _smuBridge;
    private readonly CpuTopologyInfo _topology;
    private DateTime? _highLoadSinceUtc;
    private DateTime? _lowLoadSinceUtc;
    private int _consecutiveNullTempTicksInP2;

    public HybridOcState CurrentState { get; private set; } = HybridOcState.Inactive;
    public event EventHandler<HybridOcTransitionEventArgs>? StateChanged;

    public HybridOcEngine(RyzenSmuBridge smuBridge, CpuTopologyInfo topology)
    {
        _smuBridge = smuBridge;
        _topology = topology;
    }

    public void SetEnabled(bool enabled, TuningProfile activeProfile, HybridOcConfig config, ProfileTableRow? singleCoreTierRow = null)
    {
        _highLoadSinceUtc = null;
        _lowLoadSinceUtc = null;

        if (!enabled)
        {
            bool wasInManualP2 = CurrentState == HybridOcState.ProfileP2HeavyAllCore;
            CurrentState = HybridOcState.Inactive;
            SmuApplyResult? revertRes = null;
            if (wasInManualP2)
            {
                // Safely release Manual All-Core OC back to PBO2 + CO when Hybrid OC is switched OFF during P2
                revertRes = _smuBridge.ApplyPboLimits(
                    activeProfile.PptWatts, activeProfile.TdcAmps, activeProfile.EdcAmps,
                    activeProfile.ThermalThrottleLimitC, activeProfile.PboScalar);
                _smuBridge.ApplyPerCoreCurveOptimizer(activeProfile.PerCoreCoOffsets);
            }
            StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
            {
                NewState = CurrentState,
                Reason = wasInManualP2
                    ? "Hybrid OC disattivato (uscita sicura da P2 All-Core -> PBO2 + CO ripristinato)."
                    : "Hybrid OC disattivato.",
                ApplyResult = revertRes
            });
            return;
        }

        // Enter P1 safely first using the dedicated 1T-4T Single-Core tier when available
        EnterP1(activeProfile, singleCoreTierRow,
            singleCoreTierRow != null && singleCoreTierRow.Enabled
                ? $"Hybrid OC avviato in P1 • 1T-4T Single-Core Boost ({singleCoreTierRow.TargetFreqMHz} MHz PBO2 + CO)."
                : "Hybrid OC avviato in stato P1 (Single-Core / Gaming PBO2 + CO).");
    }

    public void Tick(
        double averageCpuLoadPercent,
        double? liveTempC,
        int newWheaEventsCount,
        TuningProfile activeProfile,
        HybridOcConfig config,
        ProfileTableRow? singleCoreTierRow = null)
    {
        if (!config.Enabled || CurrentState is HybridOcState.Inactive or HybridOcState.SafetyReverted)
        {
            return;
        }

        // 1. Hardware Safety Watchdog: Thermal Abort (clamped to valid range)
        int safeThermalLimit = Math.Clamp(config.ThermalAbortC, 65, _topology.SafetyEnvelope.HardMaxThermalC);
        if (liveTempC.HasValue && liveTempC.Value >= safeThermalLimit)
        {
            TriggerSafetyRevert($"WATCHDOG TERMICO: {liveTempC.Value:F1}°C >= limite sicuro {safeThermalLimit}°C -> ripristino PBO Stock!");
            return;
        }

        // 2. Hardware Safety Watchdog: WHEA Error
        if (config.RevertOnWhea && newWheaEventsCount > 0)
        {
            TriggerSafetyRevert($"WATCHDOG WHEA: rilevati {newWheaEventsCount} errori hardware -> Hybrid OC sospeso e ripristinato in sicurezza!");
            return;
        }

        int hysteresisSec = Math.Clamp(config.HysteresisSeconds, 1, 15);
        int safeP2Enter = Math.Clamp(config.P2EnterLoadPercent, 25, 95);
        int safeP1Return = Math.Clamp(config.P1ReturnLoadPercent, 10, Math.Max(10, safeP2Enter - 10));
        DateTime now = DateTime.UtcNow;

        if (CurrentState == HybridOcState.ProfileP1GamingPbo)
        {
            _consecutiveNullTempTicksInP2 = 0;
            // Refuse entering P2 All-Core OC blind without a live temperature reading!
            if (averageCpuLoadPercent >= safeP2Enter && liveTempC.HasValue)
            {
                _highLoadSinceUtc ??= now;
                if ((now - _highLoadSinceUtc.Value).TotalSeconds >= hysteresisSec)
                {
                    _highLoadSinceUtc = null;
                    EnterP2(activeProfile, config, $"Carico sostenuto {averageCpuLoadPercent:F0}% >= {safeP2Enter}% -> passaggio a P2.");
                }
            }
            else
            {
                _highLoadSinceUtc = null;
            }
        }
        else if (CurrentState == HybridOcState.ProfileP2HeavyAllCore)
        {
            // Safety guard: if live temperature sensor drops out for 5 consecutive ticks while in P2, return safely to P1!
            if (!liveTempC.HasValue)
            {
                _consecutiveNullTempTicksInP2++;
                if (_consecutiveNullTempTicksInP2 >= 5)
                {
                    _consecutiveNullTempTicksInP2 = 0;
                    EnterP1(activeProfile, singleCoreTierRow, "WATCHDOG SENSORE: temperatura CPU non leggibile per 5s in P2 -> ritorno sicuro a P1 1T-4T PBO2.");
                    return;
                }
            }
            else
            {
                _consecutiveNullTempTicksInP2 = 0;
            }

            if (averageCpuLoadPercent <= safeP1Return)
            {
                _lowLoadSinceUtc ??= now;
                if ((now - _lowLoadSinceUtc.Value).TotalSeconds >= hysteresisSec)
                {
                    _lowLoadSinceUtc = null;
                    EnterP1(activeProfile, singleCoreTierRow, $"Carico sceso a {averageCpuLoadPercent:F0}% <= {safeP1Return}% -> ritorno a P1 1T-4T Single-Core/PBO2.");
                }
            }
            else
            {
                _lowLoadSinceUtc = null;
            }
        }
    }

    private void EnterP1(TuningProfile profile, ProfileTableRow? singleCoreTierRow, string reason)
    {
        CurrentState = HybridOcState.ProfileP1GamingPbo;
        _consecutiveNullTempTicksInP2 = 0;

        bool use1T = singleCoreTierRow != null && singleCoreTierRow.Enabled;
        int ppt = use1T && singleCoreTierRow!.PptWatts > 0 ? singleCoreTierRow.PptWatts : profile.PptWatts;
        int tdc = use1T && singleCoreTierRow!.TdcAmps > 0 ? singleCoreTierRow.TdcAmps : profile.TdcAmps;
        int edc = use1T && singleCoreTierRow!.EdcAmps > 0 ? singleCoreTierRow.EdcAmps : profile.EdcAmps;
        int thermal = use1T && singleCoreTierRow!.ThermalLimitC >= 65 ? singleCoreTierRow.ThermalLimitC : profile.ThermalThrottleLimitC;
        var coMap = (use1T && singleCoreTierRow!.PerCoreCo != null && singleCoreTierRow.PerCoreCo.Count > 0)
            ? singleCoreTierRow.PerCoreCo
            : profile.PerCoreCoOffsets;

        // ApplyPboLimits cleanly exits Manual OC mode so CPPC Preferred Cores boost freely in Single-Core 1T-4T!
        var resPbo = _smuBridge.ApplyPboLimits(ppt, tdc, edc, thermal, profile.PboScalar);
        _smuBridge.ApplyPerCoreCurveOptimizer(coMap);

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            Reason = reason,
            ApplyResult = resPbo
        });
    }

    private void EnterP2(TuningProfile profile, HybridOcConfig config, string reason)
    {
        SmuApplyResult res;

        if (_topology.SafetyEnvelope.SupportsManualAllCoreOc)
        {
            int targetFreq = config.P2AllCoreFreqMHz > 0
                ? config.P2AllCoreFreqMHz
                : (profile.ManualAllCoreFreqMHz > 0 ? profile.ManualAllCoreFreqMHz : _topology.SafetyEnvelope.DefaultAllCoreFreqMHz);
            double targetVolt = config.P2TargetVoltageV > 0.5
                ? config.P2TargetVoltageV
                : (profile.ManualVoltageV > 0.5 ? profile.ManualVoltageV : _topology.SafetyEnvelope.DefaultAllCoreVoltageV);
            res = _smuBridge.ApplySafeAllCoreOc(targetFreq, targetVolt);
        }
        else
        {
            // Locked 3D V-Cache CPUs (5800X3D / 7800X3D): keep CO active and apply cooler Eco PBO2 limits under heavy load
            int ecoPpt = Math.Max(65, (int)Math.Round(profile.PptWatts * 0.80));
            int ecoTdc = Math.Max(55, (int)Math.Round(profile.TdcAmps * 0.85));
            int ecoEdc = Math.Max(75, (int)Math.Round(profile.EdcAmps * 0.85));
            res = _smuBridge.ApplyPboLimits(ecoPpt, ecoTdc, ecoEdc, profile.ThermalThrottleLimitC, profile.PboScalar);
        }

        if (res.Success)
        {
            CurrentState = HybridOcState.ProfileP2HeavyAllCore;
            _consecutiveNullTempTicksInP2 = 0;
        }

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            Reason = res.Success ? reason : $"Passaggio P2 rifiutato ({res.Message}) -> resta in P1.",
            ApplyResult = res
        });
    }

    private void TriggerSafetyRevert(string reason)
    {
        CurrentState = HybridOcState.SafetyReverted;
        var res = _smuBridge.RevertToSafeStock();
        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            Reason = reason,
            ApplyResult = res
        });
    }
}
