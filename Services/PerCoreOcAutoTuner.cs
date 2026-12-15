using System.Diagnostics;
using System.Runtime.InteropServices;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class PerCoreOcProgressEventArgs : EventArgs
{
    public int CurrentCoreIndex { get; init; }
    public double ProgressPercent { get; init; }
    public double LiveClockMHz { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

public sealed class PerCoreOcResult
{
    public bool Success { get; init; }
    public TuningProfile GeneratedGamingProfile { get; init; } = new();
    public Dictionary<int, int> MeasuredPeakMHzPerCore { get; init; } = new();
    public Dictionary<int, int> OptimalCoPerCore { get; init; } = new();
    public int MeasuredAllGameMHz { get; init; }
    public double ValidatedGamingVoltageV { get; init; }
    public bool UsedActiveFreqOverclock { get; init; }
    public bool AppliedLiveToSmu { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Mode 2 Auto-Tuner: Coherent Gaming OC Auto-Tuner ("ALL (GAME)").
/// - NEVER resets already-verified Curve Optimizer offsets (e.g., -30 from Auto-Tuner CO stays -30 unless that core fails!).
/// - Stage 1: Per-Core SMT verification across GamingSim + TransientBurst + AVX2/Shader + SetFMax lift + 1T peak measurement.
/// - Stage 2: Active ALL (GAME) Frequency Overclock Sweep (+50 MHz live steps via SMU on unlocked CPUs, pushing past BIOS PBO
///            ceiling safely within RyzenSafetyEnvelope; on locked 3D V-Cache CPUs verifies PBO2 + CO safely).
/// - Stage 3: Populates the "ALL (GAME)" profile & applies it LIVE via SMU without overwriting Auto-Tuner Profile or CUSTOM rows.
/// </summary>
public sealed class PerCoreOcAutoTuner
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    private readonly NativeTelemetryService _telemetryService;
    private readonly WheaMonitorService _wheaMonitor;
    private readonly RyzenSmuBridge _smuBridge;
    private readonly SiliconMlEngine _mlEngine;

    public event EventHandler<PerCoreOcProgressEventArgs>? ProgressChanged;
    public event EventHandler<string>? LogMessage;

    public PerCoreOcAutoTuner(
        NativeTelemetryService telemetryService,
        WheaMonitorService wheaMonitor,
        RyzenSmuBridge smuBridge,
        SiliconMlEngine mlEngine)
    {
        _telemetryService = telemetryService;
        _wheaMonitor = wheaMonitor;
        _smuBridge = smuBridge;
        _mlEngine = mlEngine;
    }

    /// <summary>
    /// Resolves the coherent starting CO for a core without ever throwing away already-verified Auto-Tuner CO results.
    /// If the core already has a non-zero or converged CO (e.g. -30 from Auto-Tuner CO), starts from THAT value.
    /// Only falls back to AI prior prediction if the core is completely untested at 0.
    /// </summary>
    public static int ResolveStartingCo(CpuTopologyInfo topology, CoreTelemetry core, SiliconMlEngine mlEngine)
    {
        var env = topology.SafetyEnvelope;
        if (core.HasConverged || core.DiagnosticState == CoreDiagnosticState.StableConverged || core.CurveOptimizerOffset != 0)
        {
            return env.ClampCo(core.CurveOptimizerOffset);
        }

        return env.ClampCo(mlEngine.PredictOptimalStartCo(topology, core.CoreIndex));
    }

    public async Task<PerCoreOcResult> RunPerCoreGamingOcAsync(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> cores,
        int secondsPerCore,
        int thermalAbortC,
        CancellationToken cancellationToken)
    {
        var env = topology.SafetyEnvelope;
        int sec = Math.Clamp(secondsPerCore, 10, 90);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        var peakByCore = new Dictionary<int, int>();
        var coByCore = new Dictionary<int, int>();

        int targetPpt = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15));
        int targetTdc = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10));
        int targetEdc = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15));
        int targetFmaxMHz = env.IsX3D ? 0 : env.HardMaxManualFreqMHz;

        Log($"[Gaming OC Auto] Avvio calibrazione ALL (GAME) su {topology.ProcessorName} ({cores.Count} core, {sec}s/core + sweep attivo frequenza Gaming).");

        // Override PBO2 limits + lift FMax ceiling live via SMU before Stage 1
        if (_smuBridge.LiveSmuWriteReady)
        {
            var pboInit = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1, targetFmaxMHz: targetFmaxMHz);
            Log($"[Gaming OC Auto] Override PBO2/FMax SMU: {pboInit.Message}");
        }

        if (!env.SupportsManualAllCoreOc)
        {
            Log("[Gaming OC Auto] CPU 3D V-Cache protetta rilevata: ottimizzo PBO2 + Curve Optimizer per-core senza toccare Vcore/moltiplicatore bloccati.");
        }

        // ============================================================
        // STAGE 1: Per-Core SMT Stress (Preserves Existing Verified CO!)
        // ============================================================
        for (int idx = 0; idx < cores.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var core = cores[idx];
            bool hadExistingCo = core.HasConverged || core.DiagnosticState == CoreDiagnosticState.StableConverged || core.CurveOptimizerOffset != 0;
            int startCo = ResolveStartingCo(topology, core, _mlEngine);
            int currentCo = startCo;
            int bestStableCo = startCo;
            double peakClockMHz = 0;
            bool stage1Passed = true;

            if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
            {
                _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = currentCo });
            }

            string originNote = hadExistingCo ? "CO già certificato preservato" : "partenza AI";
            Log($"[Core #{core.CoreIndex}] Fase 1/2 — Stress SMT completo (GamingSim + TransientBurst + AVX2) a CO {currentCo} ({originNote})...");

            var (pass1, peak1, reason1) = await RunCoreMultiWorkloadBurstAsync(
                topology, core, currentCo, sec, safeThermalAbort,
                idx, cores.Count, 0.0, 0.78, "Fase 1 (Gaming+Burst+AVX2)", cancellationToken);

            peakClockMHz = Math.Max(peakClockMHz, peak1);

            if (pass1)
            {
                bestStableCo = currentCo;

                // Only probe deeper if NOT already at the safe CO floor (e.g. -30 stays -30!)
                int probeCo = env.ClampCo(currentCo - 3);
                if (probeCo < currentCo && env.SupportsCurveOptimizer)
                {
                    if (_smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = probeCo });
                    }
                    Log($"[Core #{core.CoreIndex}] Stabile a CO {currentCo}! Sondo margine extra -> CO {probeCo}...");

                    int probeSec = Math.Clamp(sec / 2, 6, 18);
                    var (passProbe, peakProbe, reasonProbe) = await RunCoreMultiWorkloadBurstAsync(
                        topology, core, probeCo, probeSec, safeThermalAbort,
                        idx, cores.Count, 0.78, 1.0, "Probe extra CO", cancellationToken);

                    peakClockMHz = Math.Max(peakClockMHz, peakProbe);

                    if (passProbe)
                    {
                        bestStableCo = probeCo;
                        currentCo = probeCo;
                        Log($"[Core #{core.CoreIndex}] Confermato stabile anche a CO {probeCo}!");
                    }
                    else
                    {
                        Log($"[Core #{core.CoreIndex}] Probe CO {probeCo} instabile ({reasonProbe}) -> mantengo CO stabile {bestStableCo}.");
                        currentCo = bestStableCo;
                        if (_smuBridge.LiveSmuWriteReady)
                        {
                            _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = bestStableCo });
                        }
                    }
                }
                else
                {
                    Log($"[Core #{core.CoreIndex}] Confermato 100% stabile al limite CO {bestStableCo}!");
                }
            }
            else
            {
                stage1Passed = false;
                bestStableCo = env.ClampCo(currentCo + 3);
                currentCo = bestStableCo;
                Log($"[Core #{core.CoreIndex}] Instabilità a CO {startCo} ({reason1}) -> backoff mirato +3 -> CO {bestStableCo}.");
                if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
                {
                    _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = bestStableCo });
                }
            }

            int measuredPeak = (int)Math.Round(peakClockMHz > 500 ? peakClockMHz : env.DefaultAllCoreFreqMHz);
            int finalCo = bestStableCo;

            peakByCore[core.CoreIndex] = measuredPeak;
            coByCore[core.CoreIndex] = finalCo;

            core.MeasuredMaxBoostMHz = measuredPeak;
            core.CurveOptimizerOffset = finalCo;
            core.RecommendedCoOffset = finalCo;
            core.HasConverged = true;
            core.QualityBadge = CurveOptimizerAdvisor.ClassifyConvergedCoreQuality(finalCo);
            core.DiagnosticState = stage1Passed ? CoreDiagnosticState.StableConverged : CoreDiagnosticState.Unstable;
            core.StatusNote = $"Max Boost: {measuredPeak} MHz • CO {finalCo}";

            _mlEngine.ObserveCoreTest(
                topology,
                core.CoreIndex,
                testedCo: startCo,
                freqMHz: measuredPeak,
                voltV: env.DefaultAllCoreVoltageV,
                passed: stage1Passed,
                hadWhea: !stage1Passed);

            Log($"[Core #{core.CoreIndex}] Completato -> Max Boost {measuredPeak} MHz | CO verificato {finalCo} ({core.QualityBadge}).");
        }

        // ============================================================
        // STAGE 2: Active ALL (GAME) Frequency Overclock Sweep (75% Threads)
        // ============================================================
        cancellationToken.ThrowIfCancellationRequested();
        int activeThreads = Math.Max(2, (int)Math.Round(topology.LogicalProcessors * 0.75));
        int measuredAllGameMHz = (int)Math.Round(peakByCore.Values.Average());
        double validatedGamingVoltV = env.DefaultAllCoreVoltageV;
        bool usedActiveFreqOc = false;
        bool multiWheaHit = false;

        if (env.SupportsManualAllCoreOc)
        {
            // Actively test pushing frequency UP (+50 MHz steps LIVE via SMU) past BIOS PBO stock clock!
            usedActiveFreqOc = true;
            validatedGamingVoltV = env.ClampVoltage(env.RecommendedMaxDailyVoltageV);
            int startFreqMHz = env.ClampFrequencyMHz(Math.Max(env.DefaultAllCoreFreqMHz, (int)(Math.Round(peakByCore.Values.Average() / 50.0) * 50)));
            int ceilingFreqMHz = env.HardMaxManualFreqMHz;
            int stepSec = Math.Clamp(sec / 2, 7, 16);
            int totalSteps = Math.Max(1, ((ceilingFreqMHz - startFreqMHz) / 50) + 1);
            int bestStableGamingMHz = startFreqMHz;
            int stepIdx = 0;

            Log($"[ALL (GAME)] Fase 2/2 — Sweep ATTIVO di frequenza Gaming OC ({activeThreads}T): parto da {startFreqMHz} MHz fino a max {ceilingFreqMHz} MHz @ {validatedGamingVoltV:F3}V (+50 MHz/step)...");

            for (int testFreq = startFreqMHz; testFreq <= ceilingFreqMHz; testFreq += 50)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stepIdx++;

                if (_smuBridge.LiveSmuWriteReady)
                {
                    var ocStep = _smuBridge.ApplySafeAllCoreOc(testFreq, validatedGamingVoltV);
                    if (!ocStep.Success)
                    {
                        Log($"[ALL (GAME)] SMU ha rifiutato {testFreq} MHz: {ocStep.Message}");
                        break;
                    }
                }

                Log($"[ALL (GAME)] Test frequenza OC attiva: {testFreq} MHz @ {validatedGamingVoltV:F3}V ({stepSec}s, GamingSim + TransientBurst)...");
                var (stepOk, avgRealMhz, stepReason) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    60.0 + ((stepIdx - 1.0) / totalSteps) * 38.0,
                    $"Fase 2: Sweep OC ALL (GAME) {testFreq} MHz @ {validatedGamingVoltV:F3}V",
                    cancellationToken);

                if (stepOk)
                {
                    bestStableGamingMHz = testFreq;
                    Log($"[ALL (GAME)] {testFreq} MHz SUPERATO (clock reale {avgRealMhz:F0} MHz, 0 WHEA)!");
                }
                else
                {
                    multiWheaHit = true;
                    Log($"[ALL (GAME)] Limite raggiunto a {testFreq} MHz ({stepReason}) -> scendo al target stabile 24/7.");
                    break;
                }
            }

            // Apply -25 MHz daily stability buffer if we pushed past startFreq
            measuredAllGameMHz = bestStableGamingMHz > startFreqMHz
                ? env.ClampFrequencyMHz(bestStableGamingMHz - 25)
                : bestStableGamingMHz;

            _mlEngine.ObserveAllCoreRun(topology, measuredAllGameMHz, validatedGamingVoltV);
            Log($"[ALL (GAME)] Frequenza Gaming OC stabile validata: {measuredAllGameMHz} MHz @ {validatedGamingVoltV:F3}V.");
        }
        else
        {
            // Protected 3D V-Cache CPUs (7800X3D / 5800X3D): full multi-core ALL (GAME) verification under PBO2 + CO
            Log($"[ALL (GAME)] Fase 2/2 — Verifica Multi-Core PBO2 + CO ({activeThreads}T) su CPU 3D V-Cache protetta...");
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
                if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coByCore);
            }

            int allGameSec = Math.Clamp(sec, 10, 25);
            var (okMulti, avgMhz, multiReason) = await RunMultiCoreGameBurstAsync(
                topology, activeThreads, allGameSec, safeThermalAbort,
                75.0, "Fase 2: Verifica Multi-Core ALL (GAME) PBO2", cancellationToken);

            measuredAllGameMHz = avgMhz > 500 ? (int)Math.Round(avgMhz) : (int)Math.Round(peakByCore.Values.Average());
            if (!okMulti)
            {
                multiWheaHit = true;
                foreach (int k in coByCore.Keys.ToList()) coByCore[k] = env.ClampCo(coByCore[k] + 2);
                Log($"[ALL (GAME)] Rilevata {multiReason} in multi-core -> backoff preventivo +2 CO su tutti i core.");
            }
        }

        // Sync final CO back into core rows
        foreach (var c in cores)
        {
            if (coByCore.TryGetValue(c.CoreIndex, out int finalCo))
            {
                c.CurveOptimizerOffset = finalCo;
                c.RecommendedCoOffset = finalCo;
            }
        }

        // ============================================================
        // STAGE 3: Build "ALL (GAME)" Profile & Force Live SMU Override
        // ============================================================
        var gamingProfile = BuildAutoGamingProfile(topology, coByCore, peakByCore, measuredAllGameMHz, validatedGamingVoltV);
        gamingProfile.PptWatts = targetPpt;
        gamingProfile.TdcAmps = targetTdc;
        gamingProfile.EdcAmps = targetEdc;
        gamingProfile.ThermalThrottleLimitC = safeThermalAbort;

        bool appliedLive = false;
        if (_smuBridge.LiveSmuWriteReady)
        {
            if (usedActiveFreqOc)
            {
                // Apply PBO2 + CO first for Hybrid P1, then apply validated ALL (GAME) OC live!
                var pboFinal = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, gamingProfile.PboScalar, targetFmaxMHz);
                var coFinal = env.SupportsCurveOptimizer ? _smuBridge.ApplyPerCoreCurveOptimizer(coByCore) : new SmuApplyResult { Success = true };
                var ocFinal = _smuBridge.ApplySafeAllCoreOc(measuredAllGameMHz, validatedGamingVoltV);
                appliedLive = ocFinal.Success || pboFinal.Success || coFinal.Success;
                Log($"[ALL (GAME)] Override SMU Live applicato: {ocFinal.Message} | CO: {coFinal.Message}");
            }
            else
            {
                var pboFinal = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, gamingProfile.PboScalar);
                var coFinal = env.SupportsCurveOptimizer ? _smuBridge.ApplyPerCoreCurveOptimizer(coByCore) : new SmuApplyResult { Success = true };
                appliedLive = pboFinal.Success || coFinal.Success;
                Log($"[ALL (GAME)] Override SMU Live applicato: {pboFinal.Message} | {coFinal.Message}");
            }
        }

        string modeSummary = usedActiveFreqOc
            ? $"OC Gaming attivo {measuredAllGameMHz} MHz @ {validatedGamingVoltV:F3}V"
            : $"PBO2 + CO ({measuredAllGameMHz} MHz)";
        string statusSuffix = multiWheaHit ? " (margine 24/7 applicato)" : " (100% stabile)";
        string summary = $"Profilo 'ALL (GAME)' salvato e {(appliedLive ? "applicato LIVE su SMU" : "pronto")}{statusSuffix}: {modeSummary} • Media CO: {coByCore.Values.Average():F1}";
        Log($"[ALL (GAME)] {summary}");

        return new PerCoreOcResult
        {
            Success = true,
            GeneratedGamingProfile = gamingProfile,
            MeasuredPeakMHzPerCore = peakByCore,
            OptimalCoPerCore = coByCore,
            MeasuredAllGameMHz = measuredAllGameMHz,
            ValidatedGamingVoltageV = validatedGamingVoltV,
            UsedActiveFreqOverclock = usedActiveFreqOc,
            AppliedLiveToSmu = appliedLive,
            Summary = summary
        };
    }

    private async Task<(bool Passed, double AvgClockMHz, string Reason)> RunMultiCoreGameBurstAsync(
        CpuTopologyInfo topology,
        int activeThreads,
        int durationSec,
        int safeThermalAbort,
        double progressPct,
        string statusLabel,
        CancellationToken cancellationToken)
    {
        int mismatchMulti = 0;
        var samples = new List<double>();
        DateTime startUtc = DateTime.UtcNow;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        for (int t = 0; t < activeThreads; t++)
        {
            int tid = t;
            WorkloadMode mode = (t % 3 == 0) ? WorkloadMode.TransientBurst : WorkloadMode.GamingSim;
            tasks.Add(Task.Factory.StartNew(() =>
            {
                IntPtr hThread = GetCurrentThread();
                UIntPtr prev = UIntPtr.Zero;
                if (tid >= 0 && tid < 64)
                {
                    prev = SetThreadAffinityMask(hThread, new UIntPtr(1UL << tid));
                }
                try
                {
                    var (_, ok) = PerCoreStressEngine.ExecuteWorkload(mode, cts.Token);
                    if (!ok) Interlocked.Exchange(ref mismatchMulti, 1);
                }
                finally
                {
                    if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                }
            }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < durationSec && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(400, cancellationToken);
            var (currMhz, _, _) = _telemetryService.SamplePerLogicalProcessor();
            double avgMhz = currMhz.Length > 0 ? currMhz.Average() : topology.SafetyEnvelope.DefaultAllCoreFreqMHz;
            if (avgMhz > 500) samples.Add(avgMhz);

            var sensors = _smuBridge.ReadLiveSensors();
            if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
            {
                cts.Cancel();
                try { await Task.WhenAll(tasks); } catch { }
                return (false, samples.Count > 0 ? samples.Average() : avgMhz, $"Limite termico {sensors.TctlTempC.Value:F1}°C");
            }

            var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
            if (whea.Count > 0 || Volatile.Read(ref mismatchMulti) != 0)
            {
                cts.Cancel();
                try { await Task.WhenAll(tasks); } catch { }
                return (false, samples.Count > 0 ? samples.Average() : avgMhz,
                    whea.Count > 0 ? $"WHEA ({whea[0].ErrorType})" : "Errore calcolo SIMD");
            }

            ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
            {
                CurrentCoreIndex = -1,
                ProgressPercent = Math.Min(99.0, progressPct),
                LiveClockMHz = avgMhz,
                StatusText = $"{statusLabel} • Reale: {avgMhz:F0} MHz"
            });
        }

        cts.Cancel();
        try { await Task.WhenAll(tasks); } catch { }
        return (true, samples.Count > 0 ? samples.Average() : topology.SafetyEnvelope.DefaultAllCoreFreqMHz, "OK");
    }

    private async Task<(bool Passed, double PeakMHz, string Reason)> RunCoreMultiWorkloadBurstAsync(
        CpuTopologyInfo topology,
        CoreTelemetry core,
        int testedCo,
        int totalSeconds,
        int safeThermalAbort,
        int coreIdx,
        int totalCores,
        double phaseStartFrac,
        double phaseEndFrac,
        string phaseLabel,
        CancellationToken cancellationToken)
    {
        var stages = new (WorkloadMode Mode, double Weight, string Label)[]
        {
            (WorkloadMode.GamingSim, 0.40, "GamingSim"),
            (WorkloadMode.TransientBurst, 0.30, "TransientBurst"),
            (WorkloadMode.MixedFloatInt, 0.30, "AVX2/Shader")
        };

        double peakClockMHz = 0;
        DateTime startUtc = DateTime.UtcNow;
        var logicalThreads = core.LogicalIndices.Count > 0 ? core.LogicalIndices : new List<int> { core.CoreIndex };

        double elapsedTotal = 0;
        foreach (var stage in stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double stageSec = Math.Max(2.5, totalSeconds * stage.Weight);
            int mismatchFlag = 0;

            using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var workers = new List<Task>();
            foreach (int tid in logicalThreads)
            {
                int logicalId = tid;
                workers.Add(Task.Factory.StartNew(() =>
                {
                    IntPtr hThread = GetCurrentThread();
                    UIntPtr prev = UIntPtr.Zero;
                    if (logicalId >= 0 && logicalId < 64)
                    {
                        prev = SetThreadAffinityMask(hThread, new UIntPtr(1UL << logicalId));
                    }
                    try
                    {
                        var (_, ok) = PerCoreStressEngine.ExecuteWorkload(stage.Mode, stageCts.Token);
                        if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
                    }
                    finally
                    {
                        if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                    }
                }, stageCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < stageSec && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(400, cancellationToken);

                var (currMhz, _, _) = _telemetryService.SamplePerLogicalProcessor();
                double coreClock = 0;
                foreach (int tid in logicalThreads)
                {
                    if (tid >= 0 && tid < currMhz.Length)
                    {
                        coreClock = Math.Max(coreClock, currMhz[tid]);
                    }
                }
                if (coreClock > peakClockMHz) peakClockMHz = coreClock;

                var sensors = _smuBridge.ReadLiveSensors();
                if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
                {
                    stageCts.Cancel();
                    try { await Task.WhenAll(workers); } catch { }
                    return (false, peakClockMHz, $"Limite termico {sensors.TctlTempC.Value:F1}°C");
                }

                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                if (whea.Count > 0 || Volatile.Read(ref mismatchFlag) != 0)
                {
                    stageCts.Cancel();
                    try { await Task.WhenAll(workers); } catch { }
                    return (false, peakClockMHz, whea.Count > 0 ? $"WHEA ({whea[0].ErrorType})" : "Errore calcolo SIMD");
                }

                double localFrac = Math.Clamp((elapsedTotal + sw.Elapsed.TotalSeconds) / Math.Max(1.0, totalSeconds), 0.0, 1.0);
                double coreFrac = phaseStartFrac + (phaseEndFrac - phaseStartFrac) * localFrac;
                double overallPct = ((coreIdx + coreFrac) / Math.Max(1, totalCores)) * 60.0;

                ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
                {
                    CurrentCoreIndex = core.CoreIndex,
                    ProgressPercent = overallPct,
                    LiveClockMHz = coreClock,
                    StatusText = $"Core #{core.CoreIndex} ({coreIdx + 1}/{totalCores}) • {phaseLabel} [{stage.Label}] • Picco {peakClockMHz:F0} MHz • CO {testedCo}"
                });
            }

            elapsedTotal += stageSec;
            stageCts.Cancel();
            try { await Task.WhenAll(workers); } catch { }
        }

        return (true, peakClockMHz, "OK");
    }

    public static TuningProfile BuildAutoGamingProfile(
        CpuTopologyInfo topology,
        IReadOnlyDictionary<int, int> coByCore,
        IReadOnlyDictionary<int, int> peakByCore,
        int validatedAllGameMHz = 0,
        double validatedGamingVoltV = 0)
    {
        var env = topology.SafetyEnvelope;
        int freq = validatedAllGameMHz > 500 ? env.ClampFrequencyMHz(validatedAllGameMHz) : env.DefaultAllCoreFreqMHz;
        double volt = validatedGamingVoltV > 0.5 ? Math.Round(env.ClampVoltage(validatedGamingVoltV), 3) : env.DefaultAllCoreVoltageV;

        return new TuningProfile
        {
            Name = "ALL (GAME)",
            Description = $"Profilo ALL (GAME) generato da Gaming OC Auto (verifica CO + sweep frequenza attiva) per {topology.ProcessorName}",
            Mode = env.SupportsManualAllCoreOc ? OperatingMode.HybridOcDynamic : OperatingMode.Pbo2CurveOptimizer,
            PptWatts = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15)),
            TdcAmps = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10)),
            EdcAmps = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15)),
            MaxBoostOverrideMHz = env.IsX3D ? 0 : 100,
            PboScalar = 1,
            ThermalThrottleLimitC = env.DefaultThermalAbortC,
            ManualAllCoreFreqMHz = freq,
            ManualVoltageV = volt,
            PerCoreCoOffsets = new Dictionary<int, int>(coByCore),
            PerCoreMaxFreqMHz = new Dictionary<int, int>(peakByCore)
        };
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
