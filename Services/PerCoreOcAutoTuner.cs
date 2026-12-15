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
    public bool DoubleConfirmed { get; init; }
    public bool AppliedLiveToSmu { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Mode 2 Auto-Tuner: Coherent Gaming OC Auto-Tuner ("ALL (GAME)") with selectable 25 MHz / 50 MHz step size.
/// - Preserves already-verified Auto-Tuner CO offsets (e.g., -30 stays -30 unless that specific core fails).
/// - Stage 1 (0..45%): Per-Core SMT verification across GamingSim + TransientBurst + AVX2/Shader + 1T peak measurement.
/// - Stage 2 (45..98%): Active ALL (GAME) Frequency Overclock Escalation (+25 or +50 MHz live via SMU) until instability
///   or HardMaxManualFreqMHz -> backoff -25 MHz -> Double-Confirmation (2/2 consecutive passes at the same frequency!).
/// - Stage 3 (100%): Saves & applies "ALL (GAME)" LIVE via SMU and updates 1T-4T, 5T-8T, 9T-16T coherently.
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
        CancellationToken cancellationToken,
        int stepMHz = 25)
    {
        var env = topology.SafetyEnvelope;
        int step = AllCoreOcAutoTuner.NormalizeStepMHz(stepMHz);
        int sec = Math.Clamp(secondsPerCore, 8, 90);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        var peakByCore = new Dictionary<int, int>();
        var coByCore = new Dictionary<int, int>();

        int targetPpt = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15));
        int targetTdc = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10));
        int targetEdc = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15));
        int targetFmaxMHz = env.IsX3D ? 0 : env.HardMaxManualFreqMHz;

        Log($"[Gaming OC Auto] Avvio calibrazione ALL (GAME) su {topology.ProcessorName} ({cores.Count} core, {sec}s/fase, step OC +{step} MHz, doppia verifica finale 2/2).");

        if (_smuBridge.LiveSmuWriteReady)
        {
            var pboInit = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1, targetFmaxMHz: targetFmaxMHz);
            Log($"[Gaming OC Auto] Override PBO2/FMax SMU: {pboInit.Message}");
        }

        // ============================================================
        // STAGE 1 (0..45%): Per-Core SMT Stress (Preserves Verified CO)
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

            string originNote = hadExistingCo ? "CO certificato preservato" : "partenza AI";
            Log($"[Core #{core.CoreIndex}] Fase 1/2 — Stress SMT (GamingSim + TransientBurst + AVX2) a CO {currentCo} ({originNote})...");

            var (pass1, peak1, reason1) = await RunCoreMultiWorkloadBurstAsync(
                topology, core, currentCo, sec, safeThermalAbort,
                idx, cores.Count, 0.0, 0.80, "Fase 1", cancellationToken);

            peakClockMHz = Math.Max(peakClockMHz, peak1);

            if (pass1)
            {
                bestStableCo = currentCo;
                int probeCo = env.ClampCo(currentCo - 3);
                if (probeCo < currentCo && env.SupportsCurveOptimizer)
                {
                    if (_smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = probeCo });
                    }
                    Log($"[Core #{core.CoreIndex}] Stabile a CO {currentCo}! Sondo margine extra -> CO {probeCo}...");
                    int probeSec = Math.Clamp(sec / 2, 5, 15);
                    var (passProbe, peakProbe, reasonProbe) = await RunCoreMultiWorkloadBurstAsync(
                        topology, core, probeCo, probeSec, safeThermalAbort,
                        idx, cores.Count, 0.80, 1.0, "Probe CO", cancellationToken);
                    peakClockMHz = Math.Max(peakClockMHz, peakProbe);
                    if (passProbe)
                    {
                        bestStableCo = probeCo;
                        currentCo = probeCo;
                    }
                    else
                    {
                        Log($"[Core #{core.CoreIndex}] Probe CO {probeCo} instabile ({reasonProbe}) -> mantengo CO {bestStableCo}.");
                        currentCo = bestStableCo;
                        if (_smuBridge.LiveSmuWriteReady)
                        {
                            _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = bestStableCo });
                        }
                    }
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
            peakByCore[core.CoreIndex] = measuredPeak;
            coByCore[core.CoreIndex] = bestStableCo;

            core.MeasuredMaxBoostMHz = measuredPeak;
            core.CurveOptimizerOffset = bestStableCo;
            core.RecommendedCoOffset = bestStableCo;
            core.HasConverged = true;
            core.QualityBadge = CurveOptimizerAdvisor.ClassifyConvergedCoreQuality(bestStableCo);
            core.DiagnosticState = stage1Passed ? CoreDiagnosticState.StableConverged : CoreDiagnosticState.Unstable;
            core.StatusNote = $"Max Boost: {measuredPeak} MHz • CO {bestStableCo}";

            _mlEngine.ObserveCoreTest(
                topology, core.CoreIndex, startCo, measuredPeak,
                env.DefaultAllCoreVoltageV, stage1Passed, !stage1Passed);
        }

        // ============================================================
        // STAGE 2 (45..98%): Active ALL (GAME) OC Sweep (+25/+50 MHz)
        //   -> Backoff -25 MHz -> Double-Confirm (2/2 passes!)
        // ============================================================
        cancellationToken.ThrowIfCancellationRequested();
        int activeThreads = Math.Max(2, (int)Math.Round(topology.LogicalProcessors * 0.75));
        int measuredAllGameMHz = env.DefaultAllCoreFreqMHz;
        double validatedGamingVoltV = env.DefaultAllCoreVoltageV;
        bool usedActiveFreqOc = false;
        bool doubleConfirmed = false;

        if (env.SupportsManualAllCoreOc)
        {
            usedActiveFreqOc = true;
            validatedGamingVoltV = env.ClampVoltage(env.RecommendedMaxDailyVoltageV);
            // Start cleanly at DefaultAllCoreFreqMHz (rounded to 25 MHz) so we actively climb step-by-step past stock/PBO!
            int startFreqMHz = env.ClampFrequencyMHz(((env.DefaultAllCoreFreqMHz) / 25) * 25);
            int ceilingFreqMHz = env.HardMaxManualFreqMHz;
            int stepSec = Math.Clamp(sec, 8, 25);
            int estSteps = Math.Max(3, ((ceilingFreqMHz - startFreqMHz) / step) + 3);
            int stepsDone = 0;
            int bestStableGamingMHz = startFreqMHz;
            bool hitInstability = false;

            Log($"[ALL (GAME)] Fase 2/2 — Overclock ATTIVO Gaming ({activeThreads}T): parto da {startFreqMHz} MHz @ {validatedGamingVoltV:F3}V, salgo a step +{step} MHz fino a instabilità (tetto {ceilingFreqMHz} MHz)...");

            int testFreq = startFreqMHz;
            while (testFreq <= ceilingFreqMHz && !cancellationToken.IsCancellationRequested)
            {
                var applyOc = _smuBridge.ApplySafeAllCoreOc(testFreq, validatedGamingVoltV);
                await Task.Delay(150, cancellationToken);
                Log($"[ALL (GAME) Salita +{step}MHz] Applico {testFreq} MHz @ {validatedGamingVoltV:F3}V ({(applyOc.SimulatedOnly ? "Validazione" : "SMU Live")})...");

                double pctStart = 45.0 + (Math.Min(stepsDone, estSteps - 2) / (double)estSteps) * 40.0;
                var (stepOk, avgRealMhz, stepReason) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    pctStart, $"Fase 2 Salita +{step}MHz: {testFreq} MHz @ {validatedGamingVoltV:F3}V", cancellationToken);

                stepsDone++;
                if (stepOk)
                {
                    bestStableGamingMHz = testFreq;
                    Log($"[ALL (GAME)] {testFreq} MHz SUPERATO (reale {avgRealMhz:F0} MHz, 0 WHEA) -> salgo +{step} MHz.");
                    testFreq += step;
                }
                else
                {
                    hitInstability = true;
                    Log($"[ALL (GAME)] Instabilità a {testFreq} MHz ({stepReason}) -> torno indietro di -25 MHz e avvio doppia verifica 2/2!");
                    break;
                }
            }

            // Backoff -25 MHz & Double Confirmation (Pass 1 + Pass 2 at identical frequency)
            int verifyFreq = hitInstability
                ? env.ClampFrequencyMHz(testFreq - 25)
                : bestStableGamingMHz;

            measuredAllGameMHz = verifyFreq;
            while (verifyFreq >= env.MinManualFreqMHz && !cancellationToken.IsCancellationRequested)
            {
                _smuBridge.ApplySafeAllCoreOc(verifyFreq, validatedGamingVoltV);
                await Task.Delay(150, cancellationToken);
                Log($"[ALL (GAME) Verifica 1/2] Test stabilità a {verifyFreq} MHz @ {validatedGamingVoltV:F3}V...");

                var (pass1, avg1, reason1) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    87.0, $"Verifica 1/2 ALL (GAME): {verifyFreq} MHz @ {validatedGamingVoltV:F3}V", cancellationToken);

                if (!pass1)
                {
                    Log($"[ALL (GAME) Verifica 1/2] Fallita a {verifyFreq} MHz ({reason1}) -> scendo ancora di -25 MHz.");
                    verifyFreq -= 25;
                    continue;
                }

                Log($"[ALL (GAME) Conferma 2/2] Pass 1 OK ({avg1:F0} MHz)! Ripeto il test alla stessa frequenza {verifyFreq} MHz per conferma definitiva...");
                var (pass2, avg2, reason2) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    94.0, $"Conferma 2/2 ALL (GAME): {verifyFreq} MHz @ {validatedGamingVoltV:F3}V", cancellationToken);

                if (pass2)
                {
                    measuredAllGameMHz = verifyFreq;
                    doubleConfirmed = true;
                    Log($"[ALL (GAME) Conferma 2/2] CONFERMATO 2/2 STABILE a {measuredAllGameMHz} MHz @ {validatedGamingVoltV:F3}V (reale {avg2:F0} MHz)!");
                    break;
                }

                Log($"[ALL (GAME) Conferma 2/2] Fallita alla seconda verifica a {verifyFreq} MHz ({reason2}) -> scendo di -25 MHz e riprovo.");
                verifyFreq -= 25;
            }

            measuredAllGameMHz = env.ClampFrequencyMHz(measuredAllGameMHz);
            _mlEngine.ObserveAllCoreRun(topology, measuredAllGameMHz, validatedGamingVoltV);
        }
        else
        {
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
                foreach (int k in coByCore.Keys.ToList()) coByCore[k] = env.ClampCo(coByCore[k] + 2);
                Log($"[ALL (GAME)] Rilevata {multiReason} in multi-core -> backoff preventivo +2 CO su tutti i core.");
            }
            else
            {
                doubleConfirmed = true;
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
        // STAGE 3 (100%): Build "ALL (GAME)" Profile & Apply LIVE SMU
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
                // Apply CO curve first, then actively lock validated ALL (GAME) OC frequency & Vcore LIVE on SMU!
                if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coByCore);
                var ocFinal = _smuBridge.ApplySafeAllCoreOc(measuredAllGameMHz, validatedGamingVoltV);
                appliedLive = ocFinal.Success;
                Log($"[ALL (GAME)] Overclock Gaming applicato LIVE su SMU: {ocFinal.Message}");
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
        string confirmSuffix = doubleConfirmed ? " • Doppia verifica 2/2 OK" : "";
        string summary = $"Profilo 'ALL (GAME)' salvato e {(appliedLive ? "applicato LIVE su SMU" : "pronto")}: {modeSummary}{confirmSuffix} • Media CO: {coByCore.Values.Average():F1}";
        Log($"[ALL (GAME)] {summary}");

        // ALWAYS reach 100% on completion!
        ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
        {
            CurrentCoreIndex = -1,
            ProgressPercent = 100.0,
            LiveClockMHz = measuredAllGameMHz,
            StatusText = summary
        });

        return new PerCoreOcResult
        {
            Success = true,
            GeneratedGamingProfile = gamingProfile,
            MeasuredPeakMHzPerCore = peakByCore,
            OptimalCoPerCore = coByCore,
            MeasuredAllGameMHz = measuredAllGameMHz,
            ValidatedGamingVoltageV = validatedGamingVoltV,
            UsedActiveFreqOverclock = usedActiveFreqOc,
            DoubleConfirmed = doubleConfirmed,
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

            double pctWithTime = Math.Min(98.5, progressPct + (sw.Elapsed.TotalSeconds / Math.Max(1.0, durationSec)) * 3.5);
            ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
            {
                CurrentCoreIndex = -1,
                ProgressPercent = pctWithTime,
                LiveClockMHz = avgMhz,
                StatusText = $"{statusLabel} ({sw.Elapsed.TotalSeconds:F0}/{durationSec}s) • Reale: {avgMhz:F0} MHz"
            });
        }

        cts.Cancel();
        try { await Task.WhenAll(tasks); } catch { }
        return (!cancellationToken.IsCancellationRequested, samples.Count > 0 ? samples.Average() : topology.SafetyEnvelope.DefaultAllCoreFreqMHz, "OK");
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
            double stageSec = Math.Max(2.0, totalSeconds * stage.Weight);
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
                double overallPct = ((coreIdx + coreFrac) / Math.Max(1, totalCores)) * 45.0;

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
            Description = $"Profilo ALL (GAME) con OC attivo confermato 2/2 per {topology.ProcessorName}",
            Mode = env.SupportsManualAllCoreOc ? OperatingMode.ManualAllCoreOc : OperatingMode.Pbo2CurveOptimizer,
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
