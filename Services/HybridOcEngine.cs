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
    private int _consecutiveNullTempTicksInHeavy;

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
            SmuApplyResult? revertRes = null;
            if (wasManual)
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

        bool desiredIsHeavyManual = (!desired.Dynamic || desired.IsManualOcRow || desired.Name.Equals("ALL (AVX2)", StringComparison.OrdinalIgnoreCase))
            && _topology.SafetyEnvelope.SupportsManualAllCoreOc;

        // Refuse entering any heavy/manual frequency tier blind without a live temperature sensor!
        if (desiredIsHeavyManual && !liveTempC.HasValue)
        {
            if (ActiveTierIsManual)
            {
                _consecutiveNullTempTicksInHeavy++;
                if (_consecutiveNullTempTicksInHeavy >= 5)
                {
                    _consecutiveNullTempTicksInHeavy = 0;
                    var safeRow = profilesTable.FirstOrDefault(r => r.Enabled && r.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase));
                    EnterP1(activeProfile, safeRow, "WATCHDOG SENSORE: temperatura non leggibile per 5s -> ritorno sicuro a 1T-4T PBO2.");
                }
            }
            _pendingTierName = null;
            _pendingTierSinceUtc = null;
            return;
        }

        if (liveTempC.HasValue) _consecutiveNullTempTicksInHeavy = 0;

        // ZERO-HYSTERESIS HIGH-VOLTAGE MULTI-CORE SAFETY GUARD:
        // If 1T-4T is running at elevated light-load Single-Core voltage (> VoltageWarningThresholdV, e.g. 1.325-1.350V),
        // IMMEDIATELY drop (0s delay!) as soon as multi-core load, power, current, or temp rises!
        int highLightVoltMv = (int)Math.Round(_topology.SafetyEnvelope.VoltageWarningThresholdV * 1000.0);
        if (ActiveTierIsManual && ActiveTierVidMv > highLightVoltMv)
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
        bool isAvxOrManual = row.Name.Equals("ALL (AVX2)", StringComparison.OrdinalIgnoreCase) ||
                             row.Name.Equals("MANUAL OC", StringComparison.OrdinalIgnoreCase) ||
                             row.IsManualOcRow;

        // Decide whether this tier executes as direct SMU frequency+voltage OC or PBO2 + Per-Core CO:
        // - Locked X3D CPUs ALWAYS use PBO2 + CO (never manual all-core frequency lock!)
        // - Non-X3D CPUs use direct SMU SafeAllCoreOc when row.Dynamic == false OR on ALL (AVX2)/MANUAL OC!
        bool applyManualFreqVolt = _topology.SafetyEnvelope.SupportsManualAllCoreOc &&
                                   (!row.Dynamic || isAvxOrManual) &&
                                   row.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz &&
                                   row.VidMv >= 850;

        SmuApplyResult res;
        bool is1T4TTier = row.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase);

        if (applyManualFreqVolt && is1T4TTier)
        {
            // NEVER force weak cores above their certified per-core limit during 1T-4T!
            // If per-core certified frequencies exist, apply each core's own safe clock via ApplySingleCoreOc;
            // if SMU rejects SetFrequencySingleCore, fall back safely to PBO2 + Per-Core CO + FMax (+200 MHz)!
            double voltV = Math.Round(row.VidMv / 1000.0, 3);
            int safeBaseAllCore = activeProfile.ManualAllCoreFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz
                ? _topology.SafetyEnvelope.ClampFrequencyMHz(activeProfile.ManualAllCoreFreqMHz)
                : _topology.SafetyEnvelope.DefaultAllCoreFreqMHz;
            bool perCoreApplied = false;
            if (activeProfile.PerCoreMaxFreqMHz != null && activeProfile.PerCoreMaxFreqMHz.Count > 0)
            {
                var anchor = _smuBridge.ApplySafeAllCoreOc(safeBaseAllCore, Math.Min(voltV, _topology.SafetyEnvelope.VoltageWarningThresholdV));
                if (anchor.Success)
                {
                    int okCount = 0;
                    foreach (var kv in activeProfile.PerCoreMaxFreqMHz)
                    {
                        int cFreq = _topology.SafetyEnvelope.ClampFrequencyMHz(Math.Min(kv.Value, row.TargetFreqMHz));
                        var sr = _smuBridge.ApplySingleCoreOc(kv.Key, cFreq, voltV);
                        if (sr.Success) okCount++;
                    }
                    perCoreApplied = okCount > 0;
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
                int fmax = !_topology.SafetyEnvelope.IsX3D ? _topology.SafetyEnvelope.ClampFrequencyMHz(safeBaseAllCore + 200) : 0;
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
        else if (applyManualFreqVolt)
        {
            // Enforce strict safe multi-core voltage cap (<= VoltageWarningThresholdV) on ALL multi-core tiers!
            double safeMultiVolt = Math.Round(Math.Min(_topology.SafetyEnvelope.VoltageWarningThresholdV, row.VidMv / 1000.0), 3);
            res = _smuBridge.ApplySafeAllCoreOc(row.TargetFreqMHz, safeMultiVolt);
            if (res.Success)
            {
                CurrentState = isAvxOrManual ? HybridOcState.ProfileP2HeavyAllCore : HybridOcState.ProfileP1GamingPbo;
                ActiveTierName = row.Name;
                ActiveTierTargetFreqMHz = row.TargetFreqMHz;
                ActiveTierVidMv = (int)Math.Round(safeMultiVolt * 1000.0);
                ActiveTierIsManual = true;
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
                    EnterP1(activeProfile, singleCoreTierRow, "WATCHDOG SENSORE: temperatura CPU non leggibile per 5s in P2 -> ritorno sicuro a P1 1T-4T PBO2.");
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

        SmuApplyResult resPbo;
        if (use1T && !singleCoreTierRow!.Dynamic && _topology.SafetyEnvelope.SupportsManualAllCoreOc && targetFreq >= _topology.SafetyEnvelope.MinManualFreqMHz)
        {
            resPbo = _smuBridge.ApplySafeAllCoreOc(targetFreq, Math.Round(vidMv / 1000.0, 3));
            ActiveTierIsManual = resPbo.Success;
        }
        else
        {
            int fmax = (!_topology.SafetyEnvelope.IsX3D && use1T && singleCoreTierRow!.TargetFreqMHz >= _topology.SafetyEnvelope.MinManualFreqMHz)
                ? singleCoreTierRow.TargetFreqMHz
                : 0;
            resPbo = _smuBridge.ApplyPboLimits(ppt, tdc, edc, thermal, profile.PboScalar, targetFmaxMHz: fmax);
            _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
            ActiveTierIsManual = false;
        }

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

    private void TriggerSafetyRevert(string reason)
    {
        CurrentState = HybridOcState.SafetyReverted;
        ActiveTierName = string.Empty;
        ActiveTierIsManual = false;
        var res = _smuBridge.RevertToSafeStock();
        StateChanged?.Invoke(this, new HybridOcTransitionEventArgs
        {
            NewState = CurrentState,
            ActiveTierName = string.Empty,
            Reason = reason,
            ApplyResult = res
        });
    }
}
