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

    public HybridOcState CurrentState { get; private set; } = HybridOcState.Inactive;
    public event EventHandler<HybridOcTransitionEventArgs>? StateChanged;

    public HybridOcEngine(RyzenSmuBridge smuBridge, CpuTopologyInfo topology)
    {
        _smuBridge = smuBridge;
        _topology = topology;
    }

    public void SetEnabled(bool enabled, TuningProfile activeProfile, HybridOcConfig config)
    {
        _highLoadSinceUtc = null;
        _lowLoadSinceUtc = null;

        if (!enabled)
        {
            CurrentState = HybridOcState.Inactive;
            StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
            {
                NewState = CurrentState,
                Reason = "Hybrid OC disattivato."
            });
            return;
        }

        // Enter P1 safely first
        EnterP1(activeProfile, "Hybrid OC avviato in stato P1 (Gaming / PBO2 + CO).");
    }

    public void Tick(
        double averageCpuLoadPercent,
        double? liveTempC,
        int newWheaEventsCount,
        TuningProfile activeProfile,
        HybridOcConfig config)
    {
        if (!config.Enabled || CurrentState == HybridOcState.Inactive)
        {
            return;
        }

        // 1. Hardware Safety Watchdog: Thermal Abort
        int safeThermalLimit = Math.Min(config.ThermalAbortC, _topology.SafetyEnvelope.HardMaxThermalC);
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
        DateTime now = DateTime.UtcNow;

        if (CurrentState == HybridOcState.ProfileP1GamingPbo)
        {
            if (averageCpuLoadPercent >= config.P2EnterLoadPercent)
            {
                _highLoadSinceUtc ??= now;
                if ((now - _highLoadSinceUtc.Value).TotalSeconds >= hysteresisSec)
                {
                    _highLoadSinceUtc = null;
                    EnterP2(activeProfile, config, $"Carico sostenuto {averageCpuLoadPercent:F0}% >= {config.P2EnterLoadPercent}% -> passaggio a P2.");
                }
            }
            else
            {
                _highLoadSinceUtc = null;
            }
        }
        else if (CurrentState == HybridOcState.ProfileP2HeavyAllCore)
        {
            if (averageCpuLoadPercent <= config.P1ReturnLoadPercent)
            {
                _lowLoadSinceUtc ??= now;
                if ((now - _lowLoadSinceUtc.Value).TotalSeconds >= hysteresisSec)
                {
                    _lowLoadSinceUtc = null;
                    EnterP1(activeProfile, $"Carico sceso a {averageCpuLoadPercent:F0}% <= {config.P1ReturnLoadPercent}% -> ritorno a P1 Gaming/PBO2.");
                }
            }
            else
            {
                _lowLoadSinceUtc = null;
            }
        }
    }

    private void EnterP1(TuningProfile profile, string reason)
    {
        CurrentState = HybridOcState.ProfileP1GamingPbo;
        _smuBridge.RevertToSafeStock();
        var resPbo = _smuBridge.ApplyPboLimits(profile.PptWatts, profile.TdcAmps, profile.EdcAmps);
        _smuBridge.ApplyPerCoreCurveOptimizer(profile.PerCoreCoOffsets);

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            Reason = reason,
            ApplyResult = resPbo
        });
    }

    private void EnterP2(TuningProfile profile, HybridOcConfig config, string reason)
    {
        CurrentState = HybridOcState.ProfileP2HeavyAllCore;
        SmuApplyResult res;

        if (_topology.SafetyEnvelope.SupportsManualAllCoreOc)
        {
            res = _smuBridge.ApplySafeAllCoreOc(config.P2AllCoreFreqMHz, config.P2TargetVoltageV);
        }
        else
        {
            // Locked 3D V-Cache CPUs (5800X3D / 7800X3D): keep CO active and apply cooler Eco PBO2 limits under heavy load
            int ecoPpt = Math.Max(65, (int)Math.Round(profile.PptWatts * 0.80));
            int ecoTdc = Math.Max(55, (int)Math.Round(profile.TdcAmps * 0.85));
            int ecoEdc = Math.Max(75, (int)Math.Round(profile.EdcAmps * 0.85));
            res = _smuBridge.ApplyPboLimits(ecoPpt, ecoTdc, ecoEdc);
        }

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            Reason = reason,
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
