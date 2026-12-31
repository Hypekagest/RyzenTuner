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
    public string ActiveTierName { get; init; } = string.Empty;
    public int TargetFreqMHz { get; init; }
    public int TargetVidMv { get; init; }
    public bool IsManualTier { get; init; }
    public bool ResetVerified { get; init; } = true;
    public string Reason { get; init; } = string.Empty;
    public SmuApplyResult? ApplyResult { get; init; }
}

/// <summary>
/// Dynamic Multi-Tier Hybrid OC Engine (Profiles Table Auto-Switcher):
/// Automatically switches between calibrated Profiles Table tiers in real time based on live thread load,
/// power/AVX2 signature, and active gaming state:
///   - 1T-4T      (Light / Single-Core boost: highest clock & light-load voltage or PBO2 + CO)
///   - 5T-8T      (Mid-thread workload / Gaming)
///   - 9T-16T     (High-thread multi-core)
///   - ALL (GAME) (Active game high-thread workload)
///   - ALL (AVX2) (Heavy sustained AVX2 / high power all-core: cooler frequency + undervolt VID)
///   - MANUAL OC  (Fallback heavy all-core if ALL (AVX2) is disabled)
/// Watchdog: Immediately reverts to safe PBO Stock if Temperature >= ThermalAbortC or WHEA fires.
/// </summary>
public sealed class HybridOcEngine
{
    private readonly RyzenSmuBridge _smuBridge;
    private readonly CpuTopologyInfo _topology;
    private DateTime? _highLoadSinceUtc;
    private DateTime? _lowLoadSinceUtc;
    private string? _pendingTierName;
    private DateTime? _pendingTierSinceUtc;
    private DateTime? _lastValidTempUtc;
    private int _consecutiveNullTempTicksInHeavy;

    /// <summary>
    /// Optional unified emergency coordinator + callback (P0-02) so sensor-loss/thermal/WHEA reverts
    /// acquire the exact same EmergencyReset fence as Ctrl+Alt+S and suspend App-Aware too.
    /// </summary>
    public HardwareOperationCoordinator? Coordinator { get; set; }
    public Func<string, SmuApplyResult>? EmergencyResetCallback { get; set; }

    public HybridOcState CurrentState { get; private set; } = HybridOcState.Inactive;
    public string ActiveTierName { get; private set; } = string.Empty;
    public int ActiveTierTargetFreqMHz { get; private set; }
    public int ActiveTierVidMv { get; private set; }
    public bool ActiveTierIsManual { get; private set; }

    public event EventHandler<HybridOcTransitionEventArgs>? StateChanged;

    public HybridOcEngine(RyzenSmuBridge smuBridge, CpuTopologyInfo topology)
    {
        _smuBridge = smuBridge;
        _topology = topology;
    }

    public void SetEnabled(
        bool enabled,
        TuningProfile activeProfile,
        HybridOcConfig config,
        ProfileTableRow? singleCoreTierRow = null)
    {
        _highLoadSinceUtc = null;
        _lowLoadSinceUtc = null;
        _pendingTierName = null;
        _pendingTierSinceUtc = null;

        if (!enabled)
        {
            bool wasManual = CurrentState == HybridOcState.ProfileP2HeavyAllCore || ActiveTierIsManual;
            CurrentState = HybridOcState.Inactive;
            ActiveTierName = string.Empty;
            ActiveTierTargetFreqMHz = 0;
            ActiveTierVidMv = 0;
            ActiveTierIsManual = false;
            _consecutiveNullTempTicksInHeavy = 0;
            SmuApplyResult? revertRes = null;
            bool inEmergencyOrShutdown = Coordinator?.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown;
            if (wasManual && !inEmergencyOrShutdown)
            {
                revertRes = _smuBridge.ApplyPboLimits(
                    activeProfile.PptWatts, activeProfile.TdcAmps, activeProfile.EdcAmps,
                    activeProfile.ThermalThrottleLimitC, activeProfile.PboScalar);
                _smuBridge.ApplyPerCoreCurveOptimizer(activeProfile.PerCoreCoOffsets);
            }
            StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
            {
                NewState = CurrentState,
                ActiveTierName = string.Empty,
                Reason = wasManual
                    ? "Hybrid OC disattivato (uscita sicura da frequenza manuale -> PBO2 + CO ripristinato)."
                    : "Hybrid OC disattivato.",
                ApplyResult = revertRes
            });
            return;
        }

        // Start cleanly in 1T-4T Single-Core / Light tier
        EnterP1(activeProfile, singleCoreTierRow,
            singleCoreTierRow != null && singleCoreTierRow.Enabled
                ? $"Hybrid OC Dinamico avviato in 1T-4T ({singleCoreTierRow.TargetFreqMHz} MHz @ {singleCoreTierRow.VidMv} mV • {(singleCoreTierRow.Dynamic ? "PBO2+CO" : "OC Attivo")})."
                : "Hybrid OC Dinamico avviato in stato 1T-4T (Single-Core / Gaming PBO2 + CO).");
    }

    /// <summary>
    /// Selects the exact enabled Profiles Table tier matching current CPU thread count, average load,
    /// AVX2/high-power signature, and active gaming state.
    /// </summary>
    public static ProfileTableRow? SelectTargetTierRow(
        double averageCpuLoadPercent,
        int activeLoadedThreads,
        double? livePptWatts,
        double? liveEdcAmps,
        bool isGameRunning,
        TuningProfile activeProfile,
        HybridOcConfig config,
        IReadOnlyList<ProfileTableRow> profilesTable)
    {
        if (profilesTable == null || profilesTable.Count == 0) return null;

        ProfileTableRow? FindEnabled(string name) =>
            profilesTable.FirstOrDefault(r => r.Enabled && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        int safeP2Enter = Math.Clamp(config.P2EnterLoadPercent, 25, 95);
        int safeP1Return = Math.Clamp(config.P1ReturnLoadPercent, 10, Math.Max(10, safeP2Enter - 10));

        double refPpt = Math.Max(45.0, activeProfile.PptWatts > 0 ? activeProfile.PptWatts : 88.0);
        double refEdc = Math.Max(60.0, activeProfile.EdcAmps > 0 ? activeProfile.EdcAmps : 110.0);
        bool highPowerAvxSignature =
            (livePptWatts.HasValue && livePptWatts.Value >= refPpt * 0.85) ||
            (liveEdcAmps.HasValue && liveEdcAmps.Value >= refEdc * 0.85) ||
            averageCpuLoadPercent >= 88.0;

        // 1. Heavy Sustained AVX2 / Full All-Core Load -> ALL (AVX2) (or MANUAL OC fallback)
        if (averageCpuLoadPercent >= safeP2Enter && (highPowerAvxSignature || !isGameRunning))
        {
            return FindEnabled("ALL (AVX2)")
                ?? FindEnabled("MANUAL OC")
                ?? FindEnabled("9T-16T")
                ?? FindEnabled("ALL (GAME)")
                ?? FindEnabled("1T-4T");
        }

        // 2. Active Gaming Multi-Thread Load -> ALL (GAME) (or 5T-8T)
        if (isGameRunning && (activeLoadedThreads >= 5 || averageCpuLoadPercent >= Math.Max(safeP1Return + 5, 35)))
        {
            return FindEnabled("ALL (GAME)")
                ?? FindEnabled("5T-8T")
                ?? FindEnabled("1T-4T");
        }

        // 3. Thread-Count Tiers: 9T-16T -> 5T-8T -> 1T-4T
        if (activeLoadedThreads >= 9 && averageCpuLoadPercent > safeP1Return)
        {
            return FindEnabled("9T-16T")
                ?? FindEnabled("ALL (AVX2)")
                ?? FindEnabled("MANUAL OC")
                ?? FindEnabled("5T-8T")
                ?? FindEnabled("1T-4T");
        }

        if (activeLoadedThreads >= 5 && averageCpuLoadPercent > safeP1Return)
        {
            return FindEnabled("5T-8T")
                ?? FindEnabled("ALL (GAME)")
                ?? FindEnabled("1T-4T");
        }

        // 4. Light / Single-Core / 1T-4T Boost
        return FindEnabled("1T-4T")
            ?? FindEnabled("5T-8T")
            ?? FindEnabled("ALL (GAME)");
    }

    /// <summary>
    /// Full dynamic Profiles Table tick: automatically transitions across 1T-4T <-> 5T-8T <-> 9T-16T <-> ALL (GAME) <-> ALL (AVX2)
    /// with anti-thrashing hysteresis and strict thermal / WHEA / null-sensor safety watchdogs!
    /// </summary>
    public void TickDynamicTable(
        double averageCpuLoadPercent,
        int activeLoadedThreads,
        double? liveTempC,
        double? livePptWatts,
        double? liveEdcAmps,
        bool isGameRunning,
        int newWheaEventsCount,
        TuningProfile activeProfile,
        HybridOcConfig config,
        IReadOnlyList<ProfileTableRow> profilesTable)
    {
        if (!config.Enabled || CurrentState is HybridOcState.Inactive or HybridOcState.SafetyReverted)
        {
            return;
        }

        // 1. Hardware Safety Watchdog: Thermal Abort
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

        var desired = SelectTargetTierRow(
            averageCpuLoadPercent, activeLoadedThreads, livePptWatts, liveEdcAmps,
            isGameRunning, activeProfile, config, profilesTable);

        if (desired == null)
        {
            // Fallback to classic P1/P2 behavior if no Profiles Table rows are enabled
            Tick(averageCpuLoadPercent, liveTempC, newWheaEventsCount, activeProfile, config, null);
            return;
        }

        // P0-02: Evaluate sensor-loss risk strictly on the ACTUALLY APPLIED hardware state + elapsed time since last valid sample,
        // NOT merely on whether the next desired row is heavy!
        DateTime nowSensorCheck = DateTime.UtcNow;
        if (liveTempC.HasValue)
        {
            _lastValidTempUtc = nowSensorCheck;
            _consecutiveNullTempTicksInHeavy = 0;
        }
        else if (ActiveTierIsManual || CurrentState == HybridOcState.ProfileP2HeavyAllCore)
        {
            _consecutiveNullTempTicksInHeavy++;
            double secondsBlind = _lastValidTempUtc.HasValue ? (nowSensorCheck - _lastValidTempUtc.Value).TotalSeconds : 0;
            if (_consecutiveNullTempTicksInHeavy >= 5 || secondsBlind >= 5.0)
            {
                _consecutiveNullTempTicksInHeavy = 0;
                TriggerSensorLossEmergencyRevert("WATCHDOG SENSORE: temperatura CPU non leggibile per >=5s durante stato manuale -> emergenza e ripristino Stock.");
                return;
            }
            _pendingTierName = null;
            _pendingTierSinceUtc = null;
            return;
        }

        bool desiredIsHeavyManual = desired.PermitsGlobalAllCoreOc &&
            (!desired.Dynamic || desired.IsManualOcRow || desired.Name.Equals("ALL (AVX2)", StringComparison.OrdinalIgnoreCase))
            && _topology.SafetyEnvelope.SupportsManualAllCoreOc;

        // Refuse entering any heavy/manual frequency tier blind without a live temperature sensor!
        if (desiredIsHeavyManual && !liveTempC.HasValue)
        {
            _pendingTierName = null;
            _pendingTierSinceUtc = null;
            return;
        }

        // ZERO-HYSTERESIS HIGH-VOLTAGE MULTI-CORE SAFETY GUARD:
        // If 1T-4T is running with elevated light-load Single-Core voltage (> VoltageWarningThresholdV, e.g. 1.325-1.350V),
        // IMMEDIATELY drop (0s delay!) as soon as multi-core load, power, current, or temp rises!
        int highLightVoltMv = (int)Math.Round(_topology.SafetyEnvelope.VoltageWarningThresholdV * 1000.0);
        if ((ActiveTierIsManual || ActiveTierName.Equals("1T-4T", StringComparison.OrdinalIgnoreCase)) && ActiveTierVidMv > highLightVoltMv)
        {
            double refPpt = Math.Max(45.0, activeProfile.PptWatts > 0 ? activeProfile.PptWatts : 88.0);
            double refEdc = Math.Max(60.0, activeProfile.EdcAmps > 0 ? activeProfile.EdcAmps : 110.0);
            bool multiCoreSpike = averageCpuLoadPercent >= 45.0 ||
                                  activeLoadedThreads >= 5 ||
                                  (livePptWatts.HasValue && livePptWatts.Value >= refPpt * 0.60) ||
                                  (liveEdcAmps.HasValue && liveEdcAmps.Value >= refEdc * 0.60) ||
                                  (liveTempC.HasValue && liveTempC.Value >= 78.0);
            if (multiCoreSpike && !desired.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase))
            {
                _pendingTierName = null;
                _pendingTierSinceUtc = null;
                ApplyDynamicTierRow(desired, activeProfile, config, averageCpuLoadPercent, activeLoadedThreads, isGameRunning);
                return;
            }
        }

        // Already running this exact tier? Clear pending switch timer.
        if (desired.Name.Equals(ActiveTierName, StringComparison.OrdinalIgnoreCase))
        {
            _pendingTierName = null;
            _pendingTierSinceUtc = null;
            return;
        }

        int hysteresisSec = Math.Clamp(config.HysteresisSeconds, 1, 15);
        DateTime now = DateTime.UtcNow;
        if (!desired.Name.Equals(_pendingTierName, StringComparison.OrdinalIgnoreCase))
        {
            _pendingTierName = desired.Name;
            _pendingTierSinceUtc = now;
            return;
        }

        if (_pendingTierSinceUtc.HasValue && (now - _pendingTierSinceUtc.Value).TotalSeconds >= hysteresisSec)
        {
            _pendingTierName = null;
            _pendingTierSinceUtc = null;
            ApplyDynamicTierRow(desired, activeProfile, config, averageCpuLoadPercent, activeLoadedThreads, isGameRunning);
        }
    }

    private void ApplyDynamicTierRow(
        ProfileTableRow row,
        TuningProfile activeProfile,
        HybridOcConfig config,
        double avgLoad,
        int activeThreads,
        bool isGameRunning)
    {
        var effectiveScope = row.ResolveEffectiveScope();
        bool isAvxOrManual = effectiveScope is ProfileRowScope.AllCoreAvx2 or ProfileRowScope.ManualAllCore ||
                             row.Name.Equals("ALL (AVX2)", StringComparison.OrdinalIgnoreCase) ||
                             row.Name.Equals("MANUAL OC", StringComparison.OrdinalIgnoreCase) ||
                             row.IsManualOcRow;

        // P0-01: Binding scope enforcement — NEVER send ApplySafeAllCoreOc for SingleCoreOnly / DynamicPbo / 1T-4T rows!
        bool applyManualFreqVolt = _topology.SafetyEnvelope.SupportsManualAllCoreOc &&
                                   row.PermitsGlobalAllCoreOc &&
                                   (!row.Dynamic || isAvxOrManual) &&
                                   row.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz &&
                                   row.VidMv >= 850;

        SmuApplyResult res;
        bool is1T4TTier = effectiveScope is ProfileRowScope.SingleCoreOnly or ProfileRowScope.PerCore ||
                          row.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase);

        if (is1T4TTier && !row.Dynamic && _topology.SafetyEnvelope.SupportsManualAllCoreOc &&
            row.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz && row.VidMv >= 850)
        {
            // P0-01: NEVER force weak cores above their certified per-core limit during 1T-4T!
            // Validate every physical core ID (0..PhysicalCores-1) and complete map before per-core apply;
            // otherwise fall back strictly to safe PBO2 + Per-Core CO + optional FMax (ZERO global all-core OC!).
            double voltV = Math.Round(row.VidMv / 1000.0, 3);
            int safeBaseAllCore = activeProfile.ManualAllCoreFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz
                ? _topology.SafetyEnvelope.ClampFrequencyMHz(activeProfile.ManualAllCoreFreqMHz)
                : _topology.SafetyEnvelope.DefaultAllCoreFreqMHz;
            bool perCoreApplied = false;
            var validCoreMap = activeProfile.PerCoreMaxFreqMHz != null
                ? activeProfile.PerCoreMaxFreqMHz
                    .Where(kv => kv.Key >= 0 && kv.Key < _topology.PhysicalCores && kv.Value >= _topology.SafetyEnvelope.MinManualFreqMHz)
                    .ToDictionary(kv => kv.Key, kv => kv.Value)
                : new Dictionary<int, int>();

            if (validCoreMap.Count == _topology.PhysicalCores)
            {
                var anchor = _smuBridge.ApplySafeAllCoreOc(safeBaseAllCore, Math.Min(voltV, _topology.SafetyEnvelope.VoltageWarningThresholdV), ProfileRowScope.AllCoreGaming);
                if (anchor.Success && !anchor.SimulatedOnly)
                {
                    int okCount = 0;
                    foreach (var kv in validCoreMap)
                    {
                        int cFreq = _topology.SafetyEnvelope.ClampFrequencyMHz(Math.Min(kv.Value, row.TargetFreqMHz));
                        var sr = _smuBridge.ApplySingleCoreOc(kv.Key, cFreq, voltV);
                        if (sr.Success && !sr.SimulatedOnly) okCount++;
                    }
                    perCoreApplied = okCount == validCoreMap.Count;
                    if (!perCoreApplied)
                    {
                        _smuBridge.ApplyPboLimits(activeProfile.PptWatts, activeProfile.TdcAmps, activeProfile.EdcAmps, activeProfile.ThermalThrottleLimitC, activeProfile.PboScalar);
                    }
                }
            }

            if (perCoreApplied)
            {
                res = new SmuApplyResult { Success = true, Message = $"1T-4T Per-Core OC applicato ({row.TargetFreqMHz} MHz max @ {voltV:F3}V)." };
                CurrentState = HybridOcState.ProfileP1GamingPbo;
                ActiveTierName = row.Name;
                ActiveTierTargetFreqMHz = row.TargetFreqMHz;
                ActiveTierVidMv = row.VidMv;
                ActiveTierIsManual = true;
            }
            else
            {
                int fmax = _topology.SafetyEnvelope.SupportsPboBoostOverride ? _topology.SafetyEnvelope.ClampFrequencyMHz(safeBaseAllCore + 200) : 0;
                var coMap = (row.PerCoreCo != null && row.PerCoreCo.Count > 0) ? row.PerCoreCo : activeProfile.PerCoreCoOffsets;
                res = _smuBridge.ApplyPboLimits(row.PptWatts > 0 ? row.PptWatts : activeProfile.PptWatts,
                    row.TdcAmps > 0 ? row.TdcAmps : activeProfile.TdcAmps,
                    row.EdcAmps > 0 ? row.EdcAmps : activeProfile.EdcAmps,
                    row.ThermalLimitC >= 65 ? row.ThermalLimitC : activeProfile.ThermalThrottleLimitC,
                    row.PboScalar > 0 ? row.PboScalar : activeProfile.PboScalar,
                    targetFmaxMHz: fmax);
                _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
                CurrentState = HybridOcState.ProfileP1GamingPbo;
                ActiveTierName = row.Name;
                ActiveTierTargetFreqMHz = row.TargetFreqMHz;
                ActiveTierVidMv = row.VidMv;
                ActiveTierIsManual = false;
                applyManualFreqVolt = false;
            }
        }
        else if (applyManualFreqVolt && row.PermitsGlobalAllCoreOc)
        {
            // Enforce strict safe multi-core voltage cap (<= VoltageWarningThresholdV) on ALL multi-core tiers!
            double safeMultiVolt = Math.Round(Math.Min(_topology.SafetyEnvelope.VoltageWarningThresholdV, row.VidMv / 1000.0), 3);
            res = _smuBridge.ApplySafeAllCoreOc(row.TargetFreqMHz, safeMultiVolt, effectiveScope);
            if (res.Success && !res.SimulatedOnly)
            {
                CurrentState = isAvxOrManual ? HybridOcState.ProfileP2HeavyAllCore : HybridOcState.ProfileP1GamingPbo;
                ActiveTierName = row.Name;
                ActiveTierTargetFreqMHz = row.TargetFreqMHz;
                ActiveTierVidMv = (int)Math.Round(safeMultiVolt * 1000.0);
                ActiveTierIsManual = true;
            }
            else if (ActiveTierName.Equals("1T-4T", StringComparison.OrdinalIgnoreCase) && ActiveTierVidMv > (int)Math.Round(_topology.SafetyEnvelope.VoltageWarningThresholdV * 1000.0))
            {
                // Safety fallback: if manual All-Core OC is rejected/offline during a multi-core spike out of high-volt 1T-4T,
                // IMMEDIATELY drop to safe PBO2+CO so we never stay latched at elevated 1T voltage!
                _smuBridge.ApplyPboLimits(activeProfile.PptWatts, activeProfile.TdcAmps, activeProfile.EdcAmps, activeProfile.ThermalThrottleLimitC, activeProfile.PboScalar);
                CurrentState = isAvxOrManual ? HybridOcState.ProfileP2HeavyAllCore : HybridOcState.ProfileP1GamingPbo;
                ActiveTierName = row.Name;
                ActiveTierTargetFreqMHz = row.TargetFreqMHz;
                ActiveTierVidMv = (int)Math.Round(safeMultiVolt * 1000.0);
                ActiveTierIsManual = false;
            }
        }
        else
        {
            int ppt = row.PptWatts > 0 ? row.PptWatts : activeProfile.PptWatts;
            int tdc = row.TdcAmps > 0 ? row.TdcAmps : activeProfile.TdcAmps;
            int edc = row.EdcAmps > 0 ? row.EdcAmps : activeProfile.EdcAmps;
            int thermal = row.ThermalLimitC >= 65 ? row.ThermalLimitC : activeProfile.ThermalThrottleLimitC;
            int fmax = (!_topology.SafetyEnvelope.IsX3D && row.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz)
                ? row.TargetFreqMHz
                : 0;
            var coMap = (row.PerCoreCo != null && row.PerCoreCo.Count > 0) ? row.PerCoreCo : activeProfile.PerCoreCoOffsets;

            if (isAvxOrManual && !_topology.SafetyEnvelope.SupportsManualAllCoreOc)
            {
                ppt = Math.Max(65, (int)Math.Round(ppt * 0.85));
                tdc = Math.Max(55, (int)Math.Round(tdc * 0.88));
                edc = Math.Max(75, (int)Math.Round(edc * 0.88));
            }

            res = _smuBridge.ApplyPboLimits(ppt, tdc, edc, thermal, row.PboScalar > 0 ? row.PboScalar : activeProfile.PboScalar, targetFmaxMHz: fmax);
            _smuBridge.ApplyPerCoreCurveOptimizer(coMap);

            CurrentState = isAvxOrManual ? HybridOcState.ProfileP2HeavyAllCore : HybridOcState.ProfileP1GamingPbo;
            ActiveTierName = row.Name;
            ActiveTierTargetFreqMHz = row.TargetFreqMHz;
            ActiveTierVidMv = row.VidMv;
            ActiveTierIsManual = false;
        }

        string modeTag = applyManualFreqVolt
            ? $"{row.TargetFreqMHz} MHz @ {row.VidMv / 1000.0:F3}V"
            : $"{row.TargetFreqMHz} MHz PBO2+CO";
        string ctx = isGameRunning ? "Gaming" : $"{activeThreads}T / {avgLoad:F0}%";
        string reason = res.Success
            ? $"Switch dinamico -> {row.Name} ({modeTag}) [{ctx}]"
            : $"Switch a {row.Name} rifiutato ({res.Message})";

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = ActiveTierName,
            TargetFreqMHz = ActiveTierTargetFreqMHz,
            TargetVidMv = ActiveTierVidMv,
            IsManualTier = ActiveTierIsManual,
            Reason = reason,
            ApplyResult = res
        });
    }

    /// <summary>
    /// Backwards-compatible classic P1 (1T-4T) <-> P2 (All-Core) tick method.
    /// </summary>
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

        int safeThermalLimit = Math.Clamp(config.ThermalAbortC, 65, _topology.SafetyEnvelope.HardMaxThermalC);
        if (liveTempC.HasValue && liveTempC.Value >= safeThermalLimit)
        {
            TriggerSafetyRevert($"WATCHDOG TERMICO: {liveTempC.Value:F1}°C >= limite sicuro {safeThermalLimit}°C -> ripristino PBO Stock!");
            return;
        }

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
            _consecutiveNullTempTicksInHeavy = 0;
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
            if (!liveTempC.HasValue)
            {
                _consecutiveNullTempTicksInHeavy++;
                if (_consecutiveNullTempTicksInHeavy >= 5)
                {
                    _consecutiveNullTempTicksInHeavy = 0;
                    TriggerSensorLossEmergencyRevert("WATCHDOG SENSORE: temperatura CPU non leggibile per 5s in P2 -> Hybrid OC sospeso e ripristino Stock eseguito.");
                    return;
                }
            }
            else
            {
                _consecutiveNullTempTicksInHeavy = 0;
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
        _consecutiveNullTempTicksInHeavy = 0;

        bool use1T = singleCoreTierRow != null && singleCoreTierRow.Enabled;
        int ppt = use1T && singleCoreTierRow!.PptWatts > 0 ? singleCoreTierRow.PptWatts : profile.PptWatts;
        int tdc = use1T && singleCoreTierRow!.TdcAmps > 0 ? singleCoreTierRow.TdcAmps : profile.TdcAmps;
        int edc = use1T && singleCoreTierRow!.EdcAmps > 0 ? singleCoreTierRow.EdcAmps : profile.EdcAmps;
        int thermal = use1T && singleCoreTierRow!.ThermalLimitC >= 65 ? singleCoreTierRow.ThermalLimitC : profile.ThermalThrottleLimitC;
        int targetFreq = use1T && singleCoreTierRow!.TargetFreqMHz > 0 ? singleCoreTierRow.TargetFreqMHz : _topology.SafetyEnvelope.DefaultAllCoreFreqMHz + 150;
        int vidMv = use1T && singleCoreTierRow!.VidMv >= 850 ? singleCoreTierRow.VidMv : (int)Math.Round(_topology.SafetyEnvelope.DefaultAllCoreVoltageV * 1000.0);
        var coMap = (use1T && singleCoreTierRow!.PerCoreCo != null && singleCoreTierRow.PerCoreCo.Count > 0)
            ? singleCoreTierRow.PerCoreCo
            : profile.PerCoreCoOffsets;

        // P0-01 GUARD: EnterP1 MUST NEVER apply a 1T-4T single-core frequency globally via ApplySafeAllCoreOc!
        // Always stay in safe PBO2 + Per-Core CO (+ optional FMax) so weak cores are never forced to the best core's 1T clock.
        int fmax = (!_topology.SafetyEnvelope.IsX3D && use1T && singleCoreTierRow!.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz)
            ? singleCoreTierRow.TargetFreqMHz
            : 0;
        SmuApplyResult resPbo = _smuBridge.ApplyPboLimits(ppt, tdc, edc, thermal, profile.PboScalar, targetFmaxMHz: fmax);
        _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
        ActiveTierIsManual = false;

        ActiveTierName = "1T-4T";
        ActiveTierTargetFreqMHz = targetFreq;
        ActiveTierVidMv = vidMv;

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = ActiveTierName,
            TargetFreqMHz = ActiveTierTargetFreqMHz,
            TargetVidMv = ActiveTierVidMv,
            IsManualTier = ActiveTierIsManual,
            Reason = reason,
            ApplyResult = resPbo
        });
    }

    private void EnterP2(TuningProfile profile, HybridOcConfig config, string reason)
    {
        SmuApplyResult res;
        int targetFreq = config.P2AllCoreFreqMHz > 0
            ? config.P2AllCoreFreqMHz
            : (profile.ManualAllCoreFreqMHz > 0 ? profile.ManualAllCoreFreqMHz : _topology.SafetyEnvelope.DefaultAllCoreFreqMHz);
        double targetVolt = config.P2TargetVoltageV > 0.5
            ? config.P2TargetVoltageV
            : (profile.ManualVoltageV > 0.5 ? profile.ManualVoltageV : _topology.SafetyEnvelope.DefaultAllCoreVoltageV);

        if (_topology.SafetyEnvelope.SupportsManualAllCoreOc)
        {
            res = _smuBridge.ApplySafeAllCoreOc(targetFreq, targetVolt);
        }
        else
        {
            int ecoPpt = Math.Max(65, (int)Math.Round(profile.PptWatts * 0.80));
            int ecoTdc = Math.Max(55, (int)Math.Round(profile.TdcAmps * 0.85));
            int ecoEdc = Math.Max(75, (int)Math.Round(profile.EdcAmps * 0.85));
            res = _smuBridge.ApplyPboLimits(ecoPpt, ecoTdc, ecoEdc, profile.ThermalThrottleLimitC, profile.PboScalar);
        }

        if (res.Success)
        {
            CurrentState = HybridOcState.ProfileP2HeavyAllCore;
            ActiveTierName = "ALL (AVX2)";
            ActiveTierTargetFreqMHz = targetFreq;
            ActiveTierVidMv = (int)Math.Round(targetVolt * 1000.0);
            ActiveTierIsManual = _topology.SafetyEnvelope.SupportsManualAllCoreOc;
            _consecutiveNullTempTicksInHeavy = 0;
        }

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = ActiveTierName,
            TargetFreqMHz = ActiveTierTargetFreqMHz,
            TargetVidMv = ActiveTierVidMv,
            IsManualTier = ActiveTierIsManual,
            Reason = res.Success ? reason : $"Passaggio P2 rifiutato ({res.Message}) -> resta in P1.",
            ApplyResult = res
        });
    }

    /// <summary>
    /// P0-02 Independent Sensor-Loss Emergency Revert:
    /// Uses the EXACT same emergency coordinator fence as Ctrl+Alt+S so App-Aware and all automations stay suspended,
    /// never routes through customizable ProfilesTable rows, and reports ResetVerified honestly.
    /// </summary>
    private void TriggerSensorLossEmergencyRevert(string reason)
    {
        CurrentState = HybridOcState.SafetyReverted;
        ActiveTierName = string.Empty;
        ActiveTierTargetFreqMHz = 0;
        ActiveTierVidMv = 0;
        ActiveTierIsManual = false;
        _pendingTierName = null;
        _pendingTierSinceUtc = null;
        _highLoadSinceUtc = null;
        _lowLoadSinceUtc = null;

        SmuApplyResult res = ExecuteUnifiedEmergencyRevert("HybridSensorLoss");
        bool verified = res.IsFullyVerified;
        string fullReason = verified
            ? reason
            : $"{reason} [ATTENZIONE: stato hardware SCONOSCIUTO / reset non verificato: {res.Message}]";

        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = string.Empty,
            ResetVerified = verified,
            Reason = fullReason,
            ApplyResult = res
        });
    }

    private void TriggerSafetyRevert(string reason)
    {
        CurrentState = HybridOcState.SafetyReverted;
        ActiveTierName = string.Empty;
        ActiveTierTargetFreqMHz = 0;
        ActiveTierVidMv = 0;
        ActiveTierIsManual = false;
        _pendingTierName = null;
        _pendingTierSinceUtc = null;

        SmuApplyResult res = ExecuteUnifiedEmergencyRevert("HybridWatchdog");
        bool verified = res.IsFullyVerified;
        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = string.Empty,
            ResetVerified = verified,
            Reason = verified ? reason : $"{reason} [Stato SCONOSCIUTO — reset non verificato: {res.Message}]",
            ApplyResult = res
        });
    }

    private SmuApplyResult ExecuteUnifiedEmergencyRevert(string emergencyTag)
    {
        if (EmergencyResetCallback != null)
        {
            return EmergencyResetCallback(emergencyTag);
        }

        if (Coordinator != null)
        {
            using var emLease = Coordinator.BeginEmergencyReset(emergencyTag);
            return _smuBridge.RevertToSafeStock(emLease.Epoch);
        }

        return _smuBridge.RevertToSafeStock();
    }
}
