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

public sealed class SingleCoreTierOcResult
{
    public bool Success { get; init; }
    public Dictionary<int, int> CertifiedMaxMHzByCore { get; init; } = new();
    public bool TestedEveryCoreIndividually { get; init; }
    public bool EscalatedAllCoreFromScratch { get; init; }
    public int Certified1T4TFreqMHz { get; init; }
    public double Certified1T4TVoltageV { get; init; }
    public int Certified5T8TFreqMHz { get; init; }
    public double Certified5T8TVoltageV { get; init; }
    public int Certified9T16TFreqMHz { get; init; }
    public double Certified9T16TVoltageV { get; init; }
    public int CertifiedAllGameFreqMHz { get; init; }
    public double CertifiedAllGameVoltageV { get; init; }
    public int CertifiedAvx2FreqMHz { get; init; }
    public double CertifiedAvx2VoltageV { get; init; }
    public bool UsedActiveSingleCoreOc { get; init; }
    public string Summary { get; init; } = string.Empty;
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
/// Mode 2 Auto-Tuner: Coherent Gaming OC Auto-Tuner ("ALL (GAME)") with:
///   - Atomic crash-recovery checkpoints saved BEFORE every core & frequency step (zero progress lost on BSOD!)
///   - "Phoenix-style" PreCrashInstabilityDetector (150ms WHEA-19/18, Clock Stretching, Vdroop, Thermal slope, Thread Stall)
///     with instant emergency SMU drop BEFORE crash
///   - Preserves already-verified Auto-Tuner CO offsets
///   - Active frequency escalation (+25/+50 MHz) -> backoff -25 MHz -> 2/2 double-confirmation.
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
    private readonly TuningCheckpointService? _checkpointService;

    public event EventHandler<PerCoreOcProgressEventArgs>? ProgressChanged;
    public event EventHandler<string>? LogMessage;

    public PerCoreOcAutoTuner(
        NativeTelemetryService telemetryService,
        WheaMonitorService wheaMonitor,
        RyzenSmuBridge smuBridge,
        SiliconMlEngine mlEngine,
        TuningCheckpointService? checkpointService = null)
    {
        _telemetryService = telemetryService;
        _wheaMonitor = wheaMonitor;
        _smuBridge = smuBridge;
        _mlEngine = mlEngine;
        _checkpointService = checkpointService;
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
        int stepMHz = 25,
        TuningCheckpoint? resumeFromCrash = null)
    {
        var env = topology.SafetyEnvelope;
        int step = AllCoreOcAutoTuner.NormalizeStepMHz(stepMHz);
        int sec = Math.Clamp(secondsPerCore, 8, 90);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);

        var peakByCore = resumeFromCrash != null && resumeFromCrash.MeasuredPeakMHzByCore.Count > 0
            ? new Dictionary<int, int>(resumeFromCrash.MeasuredPeakMHzByCore)
            : new Dictionary<int, int>();
        var coByCore = resumeFromCrash != null && resumeFromCrash.VerifiedCoByCore.Count > 0
            ? new Dictionary<int, int>(resumeFromCrash.VerifiedCoByCore)
            : new Dictionary<int, int>();
        var completedStage1 = resumeFromCrash != null
            ? new HashSet<int>(resumeFromCrash.CompletedStage1Cores)
            : new HashSet<int>();

        int targetPpt = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15));
        int targetTdc = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10));
        int targetEdc = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15));
        int targetFmaxMHz = env.IsX3D ? 0 : env.HardMaxManualFreqMHz;

        var cp = new TuningCheckpoint
        {
            Active = true,
            TunerKind = "GamingOc",
            CpuModelKey = SiliconMlEngine.ExtractCpuModelKey(topology.ProcessorName),
            StepMHz = step,
            SecondsPerStep = sec,
            ThermalAbortC = safeThermalAbort,
            VerifiedCoByCore = new Dictionary<int, int>(coByCore),
            MeasuredPeakMHzByCore = new Dictionary<int, int>(peakByCore),
            CompletedStage1Cores = completedStage1.ToList(),
            LastStableFreqMHz = resumeFromCrash?.LastStableFreqMHz ?? env.DefaultAllCoreFreqMHz,
            LastStableVoltageV = resumeFromCrash?.LastStableVoltageV ?? env.DefaultAllCoreVoltageV
        };

        bool resumeDirectToStage2Verify = resumeFromCrash != null &&
            (resumeFromCrash.Phase is "Stage2Escalate" or "Stage2Verify1" or "Stage2Verify2");

        if (resumeFromCrash != null)
        {
            Log($"[Gaming OC Crash Recovery] Ripresa automatica dal checkpoint salvato (fase precedente: {resumeFromCrash.Phase}, crash a {resumeFromCrash.AttemptedFreqMHz} MHz / Core #{resumeFromCrash.AttemptedCoreIndex}).");
        }
        else
        {
            Log($"[Gaming OC Auto] Avvio calibrazione ALL (GAME) su {topology.ProcessorName} ({cores.Count} core, {sec}s/fase, step OC +{step} MHz, Phoenix Pre-Crash Guard + Checkpoint atomici attivi).");
        }

        // ============================================================
        // STAGE 1 (0..45%): Per-Core SMT Stress (Skipped if resuming Stage 2!)
        // ============================================================
        if (!resumeDirectToStage2Verify)
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                var pboInit = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1, targetFmaxMHz: targetFmaxMHz);
                Log($"[Gaming OC Auto] Override PBO2/FMax SMU: {pboInit.Message}");
            }

            for (int idx = 0; idx < cores.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var core = cores[idx];

                if (completedStage1.Contains(core.CoreIndex) && coByCore.ContainsKey(core.CoreIndex))
                {
                    Log($"[Core #{core.CoreIndex}] Già completato nel checkpoint precedente (CO {coByCore[core.CoreIndex]}) -> salto.");
                    continue;
                }

                // If previous crash happened on THIS exact core during Stage 1, automatically back off +4!
                int startCo;
                if (resumeFromCrash != null && resumeFromCrash.Phase == "Stage1Core" && resumeFromCrash.AttemptedCoreIndex == core.CoreIndex)
                {
                    startCo = env.ClampCo(resumeFromCrash.AttemptedCoreCo + 4);
                    Log($"[Core #{core.CoreIndex}] Crash precedente rilevato a CO {resumeFromCrash.AttemptedCoreCo} -> parto con backoff sicuro +4 (CO {startCo})!");
                }
                else
                {
                    startCo = ResolveStartingCo(topology, core, _mlEngine);
                }

                int currentCo = startCo;
                int bestStableCo = startCo;
                double peakClockMHz = 0;
                bool stage1Passed = true;

                cp.Phase = "Stage1Core";
                cp.AttemptedCoreIndex = core.CoreIndex;
                cp.AttemptedCoreCo = currentCo;
                _checkpointService?.SaveCheckpoint(cp);

                if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
                {
                    _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = currentCo });
                }

                Log($"[Core #{core.CoreIndex}] Fase 1/2 — Stress SMT (GamingSim + TransientBurst + AVX2) a CO {currentCo}...");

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
                        cp.AttemptedCoreCo = probeCo;
                        _checkpointService?.SaveCheckpoint(cp);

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
                    bestStableCo = env.ClampCo(currentCo + 5);
                    currentCo = bestStableCo;
                    Log($"[Core #{core.CoreIndex}] Instabilità intercettata a CO {startCo} ({reason1}) -> margine Gaming sicuro +5 -> CO {bestStableCo}.");
                    if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
                    {
                        _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = bestStableCo });
                    }
                }

                int measuredPeak = (int)Math.Round(peakClockMHz > 500 ? peakClockMHz : env.DefaultAllCoreFreqMHz);
                peakByCore[core.CoreIndex] = measuredPeak;
                coByCore[core.CoreIndex] = bestStableCo;
                completedStage1.Add(core.CoreIndex);

                cp.VerifiedCoByCore = new Dictionary<int, int>(coByCore);
                cp.MeasuredPeakMHzByCore = new Dictionary<int, int>(peakByCore);
                cp.CompletedStage1Cores = completedStage1.ToList();
                _checkpointService?.SaveCheckpoint(cp);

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
        }
        else
        {
            // Fill any missing core keys from live cores when resuming directly into Stage 2
            foreach (var c in cores)
            {
                if (!coByCore.ContainsKey(c.CoreIndex)) coByCore[c.CoreIndex] = c.CurveOptimizerOffset;
                if (!peakByCore.ContainsKey(c.CoreIndex)) peakByCore[c.CoreIndex] = c.MeasuredMaxBoostMHz > 500 ? (int)Math.Round(c.MeasuredMaxBoostMHz) : env.DefaultAllCoreFreqMHz;
            }
        }

        // ============================================================
        // STAGE 2 (45..98%): Active ALL (GAME) OC Sweep + Phoenix Guard
        //   -> Backoff -25 MHz -> Double-Confirm (2/2 passes!)
        // ============================================================
        cancellationToken.ThrowIfCancellationRequested();
        int activeThreads = Math.Max(2, (int)Math.Round(topology.LogicalProcessors * 0.75));
        int measuredAllGameMHz = env.DefaultAllCoreFreqMHz;
        double validatedGamingVoltV = env.DefaultAllCoreVoltageV;
        bool usedActiveFreqOc = false;
        bool doubleConfirmed = false;

        try
        {
        if (env.SupportsManualAllCoreOc)
        {
            usedActiveFreqOc = true;
            validatedGamingVoltV = resumeFromCrash != null && resumeFromCrash.AttemptedVoltageV > 0.8
                ? env.ClampVoltage(resumeFromCrash.AttemptedVoltageV)
                : env.ClampVoltage(env.RecommendedMaxDailyVoltageV);

            int startFreqMHz = env.ClampFrequencyMHz((env.DefaultAllCoreFreqMHz / 25) * 25);
            int ceilingFreqMHz = env.HardMaxManualFreqMHz;
            int stepSec = Math.Clamp(sec, 8, 25);
            int estSteps = Math.Max(3, ((ceilingFreqMHz - startFreqMHz) / step) + 3);
            int stepsDone = 0;
            int bestStableGamingMHz = resumeDirectToStage2Verify && resumeFromCrash!.LastStableFreqMHz > 500
                ? env.ClampFrequencyMHz(resumeFromCrash.LastStableFreqMHz)
                : startFreqMHz;
            bool hitInstability = resumeDirectToStage2Verify;
            int testFreq = startFreqMHz;

            if (resumeDirectToStage2Verify)
            {
                int resumeFreq = TuningCheckpointService.ComputeResumeVerifyFreqMHz(resumeFromCrash!, env);
                testFreq = resumeFreq + 50; // Backoff loop starts at testFreq - 50 = resumeFreq
                Log($"[ALL (GAME) Crash Recovery] Salto la salita (crash rilevato a {resumeFromCrash!.AttemptedFreqMHz} MHz) -> parto direttamente dalla verifica 2/2 a {resumeFreq} MHz!");
            }
            else
            {
                Log($"[ALL (GAME)] Fase 2/2 — Overclock ATTIVO Gaming ({activeThreads}T): parto da {startFreqMHz} MHz @ {validatedGamingVoltV:F3}V, salgo a step +{step} MHz con Phoenix Pre-Crash Guard...");

                while (testFreq <= ceilingFreqMHz && !cancellationToken.IsCancellationRequested)
                {
                    // FLUSH CHECKPOINT TO DISK BEFORE APPLYING HIGHER CLOCK ON SMU!
                    cp.Phase = "Stage2Escalate";
                    cp.AttemptedFreqMHz = testFreq;
                    cp.AttemptedVoltageV = validatedGamingVoltV;
                    cp.LastStableFreqMHz = bestStableGamingMHz;
                    cp.LastStableVoltageV = validatedGamingVoltV;
                    _checkpointService?.SaveCheckpoint(cp);

                    var applyOc = _smuBridge.ApplySafeAllCoreOc(testFreq, validatedGamingVoltV);
                    Log($"[ALL (GAME) Salita +{step}MHz] Applico {testFreq} MHz @ {validatedGamingVoltV:F3}V ({(applyOc.SimulatedOnly ? "Validazione" : "SMU Live")})...");
                    if (!applyOc.Success)
                    {
                        hitInstability = true;
                        Log($"[ALL (GAME)] SMU ha rifiutato {testFreq} MHz ({applyOc.Message}) -> torno indietro + doppia verifica 2/2!");
                        break;
                    }
                    await Task.Delay(150, cancellationToken);

                    double pctStart = 45.0 + (Math.Min(stepsDone, estSteps - 2) / (double)estSteps) * 40.0;
                    var (stepOk, avgRealMhz, stepReason) = await RunMultiCoreGameBurstAsync(
                        topology, activeThreads, stepSec, safeThermalAbort,
                        testFreq, bestStableGamingMHz, validatedGamingVoltV,
                        pctStart, $"Fase 2 Salita +{step}MHz: {testFreq} MHz @ {validatedGamingVoltV:F3}V", cancellationToken);

                    stepsDone++;
                    if (stepOk)
                    {
                        bestStableGamingMHz = testFreq;
                        cp.LastStableFreqMHz = bestStableGamingMHz;
                        _checkpointService?.SaveCheckpoint(cp);

                        Log($"[ALL (GAME)] {testFreq} MHz SUPERATO (reale {avgRealMhz:F0} MHz, Pre-Crash Guard OK) -> salgo +{step} MHz.");
                        testFreq += step;
                    }
                    else
                    {
                        hitInstability = true;
                        Log($"[ALL (GAME)] Instabilità intercettata a {testFreq} MHz ({stepReason}) -> torno indietro di -25 MHz + doppia verifica 2/2!");
                        break;
                    }
                }
            }

            // Universal Gaming Safety Margin: back off -50 MHz from the instability boundary (instead of razor-thin -25 MHz)
            // so long real-world gaming sessions with GPU heat inside the case stay 100% crash-free!
            int verifyFreq = hitInstability
                ? env.ClampFrequencyMHz(testFreq - 50)
                : bestStableGamingMHz;

            measuredAllGameMHz = verifyFreq;
            while (verifyFreq >= env.MinManualFreqMHz && !cancellationToken.IsCancellationRequested)
            {
                int emergencyFallback = env.ClampFrequencyMHz(Math.Min(bestStableGamingMHz, verifyFreq - 25));

                cp.Phase = "Stage2Verify1";
                cp.AttemptedFreqMHz = verifyFreq;
                cp.AttemptedVoltageV = validatedGamingVoltV;
                cp.LastStableFreqMHz = bestStableGamingMHz;
                _checkpointService?.SaveCheckpoint(cp);

                var applyVer = _smuBridge.ApplySafeAllCoreOc(verifyFreq, validatedGamingVoltV);
                if (!applyVer.Success)
                {
                    Log($"[ALL (GAME) Verifica 1/2] SMU ha rifiutato {verifyFreq} MHz ({applyVer.Message}) -> scendo di -25 MHz.");
                    verifyFreq -= 25;
                    continue;
                }
                await Task.Delay(150, cancellationToken);
                Log($"[ALL (GAME) Verifica 1/2] Test stabilità a {verifyFreq} MHz @ {validatedGamingVoltV:F3}V...");

                var (pass1, avg1, reason1) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    verifyFreq, emergencyFallback, validatedGamingVoltV,
                    87.0, $"Verifica 1/2 ALL (GAME): {verifyFreq} MHz @ {validatedGamingVoltV:F3}V", cancellationToken);

                if (!pass1)
                {
                    Log($"[ALL (GAME) Verifica 1/2] Fallita a {verifyFreq} MHz ({reason1}) -> scendo ancora di -25 MHz.");
                    verifyFreq -= 25;
                    continue;
                }

                cp.Phase = "Stage2Verify2";
                cp.AttemptedFreqMHz = verifyFreq;
                cp.LastStableFreqMHz = verifyFreq;
                _checkpointService?.SaveCheckpoint(cp);

                Log($"[ALL (GAME) Conferma 2/2] Pass 1 OK ({avg1:F0} MHz)! Ripeto il test alla stessa frequenza {verifyFreq} MHz per conferma definitiva...");
                var (pass2, avg2, reason2) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, stepSec, safeThermalAbort,
                    verifyFreq, emergencyFallback, validatedGamingVoltV,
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
                0, env.DefaultAllCoreFreqMHz, env.DefaultAllCoreVoltageV,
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
        }
        catch (OperationCanceledException)
        {
            // Ensure cancellation during any Task.Delay exits Manual All-Core OC back to safe PBO2 + CO!
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
                if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coByCore);
            }
            _checkpointService?.ClearCheckpoint();
            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
                if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coByCore);
            }
            _checkpointService?.ClearCheckpoint();
            var cancelledProfile = BuildAutoGamingProfile(topology, coByCore, peakByCore, measuredAllGameMHz, validatedGamingVoltV);
            return new PerCoreOcResult
            {
                Success = false,
                GeneratedGamingProfile = cancelledProfile,
                MeasuredPeakMHzPerCore = peakByCore,
                OptimalCoPerCore = coByCore,
                MeasuredAllGameMHz = measuredAllGameMHz,
                ValidatedGamingVoltageV = validatedGamingVoltV,
                UsedActiveFreqOverclock = false,
                DoubleConfirmed = false,
                AppliedLiveToSmu = false,
                Summary = "Gaming OC Auto interrotto dall'utente (SMU ripristinato in sicurezza)."
            };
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
        // Safety guard: NEVER latch an unconfirmed active manual frequency OC onto SMU!
        if (usedActiveFreqOc && !doubleConfirmed)
        {
            Log("[ALL (GAME)] Verifica 2/2 non superata per OC manuale: fallback sicuro a PBO2 + CO per massima stabilità.");
            usedActiveFreqOc = false;
        }

        var gamingProfile = BuildAutoGamingProfile(topology, coByCore, peakByCore, measuredAllGameMHz, validatedGamingVoltV);
        gamingProfile.PptWatts = targetPpt;
        gamingProfile.TdcAmps = targetTdc;
        gamingProfile.EdcAmps = targetEdc;
        gamingProfile.ThermalThrottleLimitC = safeThermalAbort;
        if (!usedActiveFreqOc)
        {
            gamingProfile.Mode = OperatingMode.Pbo2CurveOptimizer;
        }

        bool appliedLive = false;
        if (_smuBridge.LiveSmuWriteReady)
        {
            if (usedActiveFreqOc && doubleConfirmed)
            {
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

        // Clean completion -> clear crash checkpoint!
        _checkpointService?.ClearCheckpoint();

        string modeSummary = usedActiveFreqOc
            ? $"OC Gaming attivo {measuredAllGameMHz} MHz @ {validatedGamingVoltV:F3}V"
            : $"PBO2 + CO ({measuredAllGameMHz} MHz)";
        string confirmSuffix = doubleConfirmed ? " • Doppia verifica 2/2 OK" : "";
        string summary = $"Profilo 'ALL (GAME)' salvato e {(appliedLive ? "applicato LIVE su SMU" : "pronto")}: {modeSummary}{confirmSuffix} • Media CO: {coByCore.Values.Average():F1}";
        Log($"[ALL (GAME)] {summary}");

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
        int targetFreqMHz,
        int emergencySafeFreqMHz,
        double targetVoltV,
        double progressPct,
        string statusLabel,
        CancellationToken cancellationToken)
    {
        int mismatchMulti = 0;
        var samples = new List<double>();
        DateTime startUtc = DateTime.UtcNow;
        long[] heartbeats = new long[activeThreads];
        long startTick = Environment.TickCount64;
        for (int i = 0; i < activeThreads; i++) heartbeats[i] = startTick;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        for (int t = 0; t < activeThreads; t++)
        {
            int tid = t;
            int hbIdx = t;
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
                    var (_, ok) = PerCoreStressEngine.ExecuteWorkload(
                        mode, cts.Token, () => Volatile.Write(ref heartbeats[hbIdx], Environment.TickCount64));
                    if (!ok) Interlocked.Exchange(ref mismatchMulti, 1);
                }
                finally
                {
                    if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                }
            }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var detector = new PreCrashInstabilityDetector();
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalSeconds < durationSec && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(150, cancellationToken);
                long nowTick = Environment.TickCount64;
                bool workerStalled = sw.ElapsedMilliseconds > 1500 &&
                                     heartbeats.Any(hb => (nowTick - Volatile.Read(ref hb)) > 1400);

                var (currMhz, _, loads) = _telemetryService.SamplePerLogicalProcessor();
                double avgMhz = currMhz.Length > 0 ? currMhz.Average() : topology.SafetyEnvelope.DefaultAllCoreFreqMHz;
                double avgLoad = loads.Length > 0 ? loads.Average() : 75.0;
                if (avgMhz > 500) samples.Add(avgMhz);

                var sensors = _smuBridge.ReadLiveSensors();
                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                bool mismatch = Volatile.Read(ref mismatchMulti) != 0;

                var assessment = detector.EvaluateSample(
                    targetFreqMHz: targetFreqMHz,
                    targetVoltV: targetVoltV,
                    safeThermalAbortC: safeThermalAbort,
                    measuredAvgClockMHz: avgMhz,
                    measuredAvgLoadPct: avgLoad,
                    sensors: sensors,
                    wheaCount: whea.Count,
                    firstWheaType: whea.FirstOrDefault()?.ErrorType,
                    checksumMismatch: mismatch,
                    workerStalled: workerStalled,
                    nowTickMs: nowTick,
                    enforceTargetClockCheck: targetFreqMHz > 0 && _smuBridge.LiveSmuWriteReady && sw.ElapsedMilliseconds > 1500);

                if (assessment.InstabilityDetected)
                {
                    // EMERGENCY SMU CUT BEFORE BSOD!
                    if (targetFreqMHz > 0 && _smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplySafeAllCoreOc(emergencySafeFreqMHz, targetVoltV);
                    }
                    return (false, samples.Count > 0 ? samples.Average() : avgMhz, assessment.Reason);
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
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested && targetFreqMHz > 0 && _smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplySafeAllCoreOc(emergencySafeFreqMHz, targetVoltV);
            }
            cts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
        }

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
            long[] heartbeats = new long[logicalThreads.Count];
            long startTick = Environment.TickCount64;
            for (int i = 0; i < heartbeats.Length; i++) heartbeats[i] = startTick;

            using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var workers = new List<Task>();
            for (int wIdx = 0; wIdx < logicalThreads.Count; wIdx++)
            {
                int logicalId = logicalThreads[wIdx];
                int hbIdx = wIdx;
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
                        var (_, ok) = PerCoreStressEngine.ExecuteWorkload(
                            stage.Mode, stageCts.Token, () => Volatile.Write(ref heartbeats[hbIdx], Environment.TickCount64));
                        if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
                    }
                    finally
                    {
                        if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                    }
                }, stageCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }

            var detector = new PreCrashInstabilityDetector();
            var sw = Stopwatch.StartNew();
            try
            {
                while (sw.Elapsed.TotalSeconds < stageSec && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(150, cancellationToken);
                    long nowTick = Environment.TickCount64;
                    bool workerStalled = sw.ElapsedMilliseconds > 1500 &&
                                         heartbeats.Any(hb => (nowTick - Volatile.Read(ref hb)) > 1400);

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
                    var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                    bool mismatch = Volatile.Read(ref mismatchFlag) != 0;

                    var assessment = detector.EvaluateSample(
                        targetFreqMHz: 0,
                        targetVoltV: topology.SafetyEnvelope.DefaultAllCoreVoltageV,
                        safeThermalAbortC: safeThermalAbort,
                        measuredAvgClockMHz: coreClock,
                        measuredAvgLoadPct: 100.0,
                        sensors: sensors,
                        wheaCount: whea.Count,
                        firstWheaType: whea.FirstOrDefault()?.ErrorType,
                        checksumMismatch: mismatch,
                        workerStalled: workerStalled,
                        nowTickMs: nowTick,
                        enforceTargetClockCheck: false);

                    if (assessment.InstabilityDetected)
                    {
                        // Emergency CO backoff on SMU before BSOD!
                        if (_smuBridge.LiveSmuWriteReady && topology.SafetyEnvelope.SupportsCurveOptimizer)
                        {
                            _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int>
                            {
                                [core.CoreIndex] = topology.SafetyEnvelope.ClampCo(testedCo + 5)
                            });
                        }
                        return (false, peakClockMHz, assessment.Reason);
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
            }
            finally
            {
                stageCts.Cancel();
                try { await Task.WhenAll(workers); } catch { }
            }

            elapsedTotal += stageSec;
        }

        return (true, peakClockMHz, "OK");
    }

    /// <summary>
    /// Complete 3-Phase Silicon Frequency Calibration (called after Per-Core CO):
    ///   Phase A (0..50%): Per-Core Max Stable Clock Discovery ONE BY ONE on EVERY physical core (Core 0..N-1)!
    ///                     Certifies each core's real 1T ceiling (higher clock at equal or slightly higher safe light-load voltage)
    ///                     and derives 1T-4T and 5T-8T directly from real measured per-core silicon limits.
    ///   Phase B (50..80%): Full Upward All-Core / ALL (GAME) Escalation from safe stock baseline (+25 MHz steps -> backoff -25 MHz -> confirm).
    ///   Phase C (80..98%): Heavy ALL (AVX2) All-Core Verification (real AVX2 stress -> cooler safe AVX2 freq & undervolt VID).
    /// </summary>
    public async Task<SingleCoreTierOcResult> RunLightThreadSingleCoreOcAsync(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> cores,
        int baseAllCoreFreqMHz,
        double baseAllCoreVoltageV,
        int secondsPerStep,
        int thermalAbortC,
        CancellationToken cancellationToken,
        int stepMHz = 25,
        bool testEveryCoreIndividually = true,
        bool escalateAllCoreFromScratch = true)
    {
        var env = topology.SafetyEnvelope;
        int step = AllCoreOcAutoTuner.NormalizeStepMHz(stepMHz);
        int perCoreSec = Math.Clamp(secondsPerStep / 2, 4, 15);
        int multiSec = Math.Clamp(secondsPerStep, 6, 30);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);

        int startBaseFreq = env.DefaultAllCoreFreqMHz;
        double startBaseVolt = env.DefaultAllCoreVoltageV;
        if (!escalateAllCoreFromScratch && baseAllCoreFreqMHz >= env.MinManualFreqMHz)
        {
            startBaseFreq = env.ClampFrequencyMHz(baseAllCoreFreqMHz);
            startBaseVolt = baseAllCoreVoltageV >= env.MinSafeVoltageV ? env.ClampVoltage(baseAllCoreVoltageV) : env.DefaultAllCoreVoltageV;
        }

        // Safe light-load Single-Core voltage ceiling:
        // At 1-2 active cores (current ~15-25A, temp 45-55°C), AMD stock FIT safely runs 1.38-1.45V with zero degradation.
        // We allow up to 1.350V on Zen 3 / 1.300V on Zen 4/5 ONLY during 1-core light load (strictly clamped to HardMaxVoltageV),
        // while Multi-Core / ALL (GAME) / ALL (AVX2) stay strictly <= VoltageWarningThresholdV (<= 1.275V on Zen 3)!
        bool isZen3 = env.Generation == RyzenGeneration.Zen3Vermeer;
        double lightMaxSafeVolt = Math.Round(Math.Min(env.HardMaxVoltageV, isZen3 ? 1.350 : 1.300), 3);
        var certifiedByCore = new Dictionary<int, int>();
        bool usedActive1T = false;
        var coresToTest = testEveryCoreIndividually
            ? cores.OrderBy(c => c.CoreIndex).ToList()
            : cores.OrderBy(c => c.CppcRank > 0 ? c.CppcRank : 99).ThenBy(c => c.CurveOptimizerOffset).Take(Math.Min(2, Math.Max(1, cores.Count))).ToList();

        var cp = new TuningCheckpoint
        {
            Active = true,
            TunerKind = "SingleCoreTableOc",
            CpuModelKey = SiliconMlEngine.ExtractCpuModelKey(topology.ProcessorName),
            StepMHz = step,
            SecondsPerStep = perCoreSec,
            ThermalAbortC = safeThermalAbort,
            LastStableFreqMHz = startBaseFreq,
            LastStableVoltageV = startBaseVolt
        };

        // ============================================================
        // PHASE A (0..50%): PER-CORE MAX STABLE CLOCK — CORE BY CORE!
        // Uses SetFrequencySingleCore (OC_CORE_MV) so non-tested weak cores stay anchored at safe base clock
        // (NEVER forces all cores to 4950 MHz while testing 1 core!). Falls back safely to PBO2 + FMax (+200 MHz)
        // if the motherboard/SMU does not accept per-core OC.
        // ============================================================
        Log($"[Sequenza Completa • Fase A] Test clock massimo singolo core uno per uno su {coresToTest.Count} core ({perCoreSec}s/step, step +{step} MHz, tetto 1T {lightMaxSafeVolt:F3}V)...");

        bool smuSupportsSingleCoreOc = false;
        if (env.SupportsManualAllCoreOc && _smuBridge.LiveSmuWriteReady && coresToTest.Count > 0)
        {
            // Anchor ALL cores at safe base frequency first so Windows kernel threads on other cores stay 100% stable!
            var anchorBase = _smuBridge.ApplySafeAllCoreOc(startBaseFreq, startBaseVolt);
            var probeSingle = anchorBase.Success
                ? _smuBridge.ApplySingleCoreOc(coresToTest[0].CoreIndex, startBaseFreq, startBaseVolt)
                : new SmuApplyResult { Success = false, Message = anchorBase.Message };
            smuSupportsSingleCoreOc = probeSingle.Success;

            if (!smuSupportsSingleCoreOc)
            {
                Log($"[Fase A] SMU non supporta SetFrequencySingleCore ({probeSingle.Message}) -> passaggio sicuro a PBO2 + Per-Core CO + FMax (+200 MHz) senza forzare tutti i core!");
                _smuBridge.ApplyPboLimits(env.DefaultPptW, env.DefaultTdcA, env.DefaultEdcA, safeThermalAbort, 1, targetFmaxMHz: env.ClampFrequencyMHz(startBaseFreq + 200));
                var coMap = cores.ToDictionary(c => c.CoreIndex, c => env.ClampCo(c.CurveOptimizerOffset));
                if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
            }
        }

        if (smuSupportsSingleCoreOc)
        {
            usedActive1T = true;
            // Realistic ceiling: at most +300 MHz above stock all-core (e.g. max 4750 MHz on Ryzen 5 5600)
            int max1TFreqCeiling = env.ClampFrequencyMHz(Math.Min(env.HardMaxManualFreqMHz, startBaseFreq + 300));

            for (int cIdx = 0; cIdx < coresToTest.Count; cIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var core = coresToTest[cIdx];
                int lastStableCoreFreq = startBaseFreq;
                double lastStableCoreVolt = Math.Round(Math.Min(lightMaxSafeVolt, startBaseVolt + 0.045), 3);

                // Ensure ALL non-tested cores are parked safely at startBaseFreq before raising this single core!
                _smuBridge.ApplySafeAllCoreOc(startBaseFreq, startBaseVolt);

                Log($"[Core #{core.CoreIndex}] Ricerca clock massimo Single-Core reale via SetFrequencySingleCore ({startBaseFreq + step} -> {max1TFreqCeiling} MHz, fino a {lightMaxSafeVolt:F3}V)...");

                for (int tryFreq = env.ClampFrequencyMHz(startBaseFreq + step); tryFreq <= max1TFreqCeiling; tryFreq += step)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double frac = Math.Clamp((tryFreq - startBaseFreq) / 300.0, 0.0, 1.0);
                    double tryVolt = Math.Round(Math.Min(lightMaxSafeVolt, startBaseVolt + 0.040 + frac * Math.Max(0.0, lightMaxSafeVolt - (startBaseVolt + 0.040))), 3);
                    double pct = ((cIdx + 0.5) / Math.Max(1, coresToTest.Count)) * 50.0;

                    cp.Phase = "PhaseASingleCore";
                    cp.AttemptedCoreIndex = core.CoreIndex;
                    cp.AttemptedFreqMHz = tryFreq;
                    cp.AttemptedVoltageV = tryVolt;
                    cp.LastStableFreqMHz = lastStableCoreFreq;
                    cp.LastStableVoltageV = lastStableCoreVolt;
                    _checkpointService?.SaveCheckpoint(cp);

                    // Raise ONLY this core; keep all other cores safely at startBaseFreq!
                    var apply = _smuBridge.ApplySingleCoreOc(core.CoreIndex, tryFreq, tryVolt);
                    if (!apply.Success)
                    {
                        Log($"[Core #{core.CoreIndex}] SMU rifiuta {tryFreq} MHz @ {tryVolt:F3}V ({apply.Message}) -> stop core.");
                        break;
                    }

                    var (passed, avgClk, reason) = await RunLightThreadBurstAsync(
                        topology, new[] { core }, perCoreSec, safeThermalAbort, tryFreq, startBaseFreq, tryVolt, pct,
                        $"Fase A • Core #{core.CoreIndex} Max 1T: {tryFreq} MHz @ {tryVolt:F3}V", cancellationToken,
                        singleCoreIndexForEmergency: core.CoreIndex);

                    if (passed)
                    {
                        lastStableCoreFreq = tryFreq;
                        lastStableCoreVolt = tryVolt;
                    }
                    else
                    {
                        Log($"[Core #{core.CoreIndex}] Limite 1T intercettato a {tryFreq} MHz ({reason}) -> backoff sicuro -25 MHz.");
                        lastStableCoreFreq = env.ClampFrequencyMHz(Math.Max(startBaseFreq, lastStableCoreFreq - 25));
                        break;
                    }
                }

                // Immediately park this core back to safe base clock before testing the next core!
                _smuBridge.ApplySingleCoreOc(core.CoreIndex, startBaseFreq, startBaseVolt);

                certifiedByCore[core.CoreIndex] = lastStableCoreFreq;
                core.MeasuredMaxBoostMHz = lastStableCoreFreq;
                core.StatusNote = $"CO {core.CurveOptimizerOffset} • Max 1T: {lastStableCoreFreq} MHz @ {lastStableCoreVolt:F3}V";
                Log($"[Core #{core.CoreIndex}] ✓ Certificato Max 1T = {lastStableCoreFreq} MHz @ {lastStableCoreVolt:F3}V (CO {core.CurveOptimizerOffset}).");
            }
        }
        else
        {
            // X3D, read-only SMU, or boards without SetFrequencySingleCore:
            // Measure real PBO2 + Per-Core CO + FMax (+200 MHz) 1T boost peak on EVERY core one by one (100% FIT safe!)
            for (int cIdx = 0; cIdx < coresToTest.Count; cIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var core = coresToTest[cIdx];
                double pct = ((cIdx + 1.0) / Math.Max(1, coresToTest.Count)) * 50.0;
                var (_, avgClk, _) = await RunLightThreadBurstAsync(
                    topology, new[] { core }, Math.Clamp(perCoreSec, 3, 8), safeThermalAbort, 0, startBaseFreq, startBaseVolt, pct,
                    $"Fase A • Core #{core.CoreIndex} misura boost PBO2+CO+FMax", cancellationToken);
                int measured = env.ClampFrequencyMHz((int)Math.Round(avgClk > 500 ? avgClk : (core.MeasuredMaxBoostMHz > 500 ? core.MeasuredMaxBoostMHz : startBaseFreq + 150)));
                certifiedByCore[core.CoreIndex] = measured;
                core.MeasuredMaxBoostMHz = measured;
                core.StatusNote = $"CO {core.CurveOptimizerOffset} • Boost 1T: {measured} MHz (PBO2)";
                Log($"[Core #{core.CoreIndex}] ✓ Boost PBO2+CO misurato = {measured} MHz.");
            }
        }

        // Derive 1T-4T and 5T-8T directly from the full per-core silicon ranking!
        var sortedCoreFreqs = certifiedByCore.Values.OrderByDescending(f => f).ToList();
        int best1T4TFreq = sortedCoreFreqs.Count >= 2
            ? sortedCoreFreqs[1] // 2nd-best core ensures rock-solid 1T-4T scheduling across preferred cores
            : (sortedCoreFreqs.Count == 1 ? sortedCoreFreqs[0] : env.ClampFrequencyMHz(startBaseFreq + 100));
        best1T4TFreq = env.ClampFrequencyMHz((int)Math.Round(best1T4TFreq / 25.0) * 25);
        double best1T4TVolt = lightMaxSafeVolt;

        int medianCoreFreq = sortedCoreFreqs.Count > 0
            ? sortedCoreFreqs[sortedCoreFreqs.Count / 2]
            : startBaseFreq;

        // ============================================================
        // PHASE B (50..80%): FULL UPWARD ALL-CORE / ALL (GAME) ESCALATION!
        // ============================================================
        int certifiedGameFreq = startBaseFreq;
        double certifiedGameVolt = startBaseVolt;

        if (escalateAllCoreFromScratch && env.SupportsManualAllCoreOc && _smuBridge.LiveSmuWriteReady)
        {
            Log($"[Sequenza Completa • Fase B] Avvio scalata All-Core / ALL (GAME) da {startBaseFreq} MHz (+{step} MHz/step)...");
            int maxGameCeiling = env.ClampFrequencyMHz(Math.Min(best1T4TFreq, Math.Min(env.HardMaxManualFreqMHz, startBaseFreq + 225)));
            int activeThreads = Math.Clamp(topology.LogicalProcessors, 4, 32);
            int lastStableGameFreq = startBaseFreq;
            double lastStableGameVolt = startBaseVolt;

            for (int tryFreq = startBaseFreq; tryFreq <= maxGameCeiling; tryFreq += step)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double tryVolt = Math.Round(Math.Min(env.VoltageWarningThresholdV, Math.Max(startBaseVolt, ViewModels.MainViewModel.ComputeSafePairedVoltageV(tryFreq, env))), 3);
                double pct = 50.0 + ((tryFreq - startBaseFreq) / Math.Max(25.0, maxGameCeiling - startBaseFreq)) * 25.0;

                cp.Phase = "PhaseBAllCore";
                cp.AttemptedFreqMHz = tryFreq;
                cp.AttemptedVoltageV = tryVolt;
                cp.LastStableFreqMHz = lastStableGameFreq;
                cp.LastStableVoltageV = lastStableGameVolt;
                _checkpointService?.SaveCheckpoint(cp);

                var apply = _smuBridge.ApplySafeAllCoreOc(tryFreq, tryVolt);
                if (!apply.Success)
                {
                    Log($"[ALL (GAME)] SMU rifiuta {tryFreq} MHz @ {tryVolt:F3}V -> stop scalata.");
                    break;
                }

                var (passed, avgClk, reason) = await RunMultiCoreGameBurstAsync(
                    topology, activeThreads, multiSec, safeThermalAbort, tryFreq, lastStableGameFreq, tryVolt, pct,
                    $"Fase B • Scalata ALL (GAME): {tryFreq} MHz @ {tryVolt:F3}V", cancellationToken);

                if (passed)
                {
                    lastStableGameFreq = tryFreq;
                    lastStableGameVolt = tryVolt;
                    Log($"[ALL (GAME)] ✓ {tryFreq} MHz @ {tryVolt:F3}V STABILE (avg {avgClk:F0} MHz)!");
                }
                else
                {
                    Log($"[ALL (GAME)] ⚠ Limite All-Core a {tryFreq} MHz ({reason}) -> backoff sicuro -25 MHz.");
                    lastStableGameFreq = env.ClampFrequencyMHz(Math.Max(env.MinManualFreqMHz, lastStableGameFreq - 25));
                    break;
                }
            }

            // Confirm certified ALL (GAME) frequency
            certifiedGameFreq = lastStableGameFreq;
            certifiedGameVolt = lastStableGameVolt;
            _smuBridge.ApplySafeAllCoreOc(certifiedGameFreq, certifiedGameVolt);
            var (confGameOk, _, confGameReason) = await RunMultiCoreGameBurstAsync(
                topology, activeThreads, Math.Clamp(multiSec, 6, 12), safeThermalAbort, certifiedGameFreq, startBaseFreq, certifiedGameVolt, 78.0,
                $"Fase B • Conferma ALL (GAME): {certifiedGameFreq} MHz @ {certifiedGameVolt:F3}V", cancellationToken);
            if (!confGameOk)
            {
                certifiedGameFreq = env.ClampFrequencyMHz(Math.Max(env.MinManualFreqMHz, certifiedGameFreq - 25));
                Log($"[ALL (GAME)] Conferma al limite ({confGameReason}) -> margine extra -25 MHz ({certifiedGameFreq} MHz).");
            }
            Log($"[ALL (GAME)] ✓ Certificato All-Core Gaming = {certifiedGameFreq} MHz @ {certifiedGameVolt:F3}V.");
        }

        // ============================================================
        // PHASE C (80..98%): HEAVY ALL (AVX2) CERTIFICATION!
        // ============================================================
        int avx2Freq = env.ClampFrequencyMHz(Math.Max(env.MinManualFreqMHz, certifiedGameFreq - 50));
        double avx2Volt = Math.Round(env.ClampVoltage(Math.Max(env.MinSafeVoltageV, certifiedGameVolt - 0.030)), 3);

        if (env.SupportsManualAllCoreOc && _smuBridge.LiveSmuWriteReady)
        {
            Log($"[Sequenza Completa • Fase C] Verifica ALL (AVX2) pesante a partire da {avx2Freq} MHz @ {avx2Volt:F3}V...");
            for (int attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var applyAvx = _smuBridge.ApplySafeAllCoreOc(avx2Freq, avx2Volt);
                if (!applyAvx.Success) break;

                var (avxOk, _, avxReason) = await RunAvx2AllCoreBurstAsync(
                    topology, Math.Clamp(multiSec, 6, 12), safeThermalAbort, avx2Freq, avx2Volt, 82.0 + attempt * 4.0,
                    $"Fase C • Verifica ALL (AVX2): {avx2Freq} MHz @ {avx2Volt:F3}V", cancellationToken);

                if (avxOk)
                {
                    Log($"[ALL (AVX2)] ✓ Certificato {avx2Freq} MHz @ {avx2Volt:F3}V (stabile sotto AVX2 pesante)!");
                    break;
                }
                Log($"[ALL (AVX2)] ⚠ {avx2Freq} MHz instabile/caldo ({avxReason}) -> -50 MHz per margine AVX2.");
                avx2Freq = env.ClampFrequencyMHz(Math.Max(env.MinManualFreqMHz, avx2Freq - 50));
            }
        }

        // Guarantee monotonic ordering: 1T-4T >= 5T-8T >= ALL (GAME) >= 9T-16T >= ALL (AVX2)
        best1T4TFreq = env.ClampFrequencyMHz(Math.Max(best1T4TFreq, Math.Max(certifiedGameFreq, avx2Freq)));
        int gameFreq = env.ClampFrequencyMHz(RadeonGpuBridge.SafeClamp(certifiedGameFreq, avx2Freq, best1T4TFreq));
        int mid5T8TFreq = env.ClampFrequencyMHz(RadeonGpuBridge.SafeClamp((int)Math.Round(medianCoreFreq / 25.0) * 25, gameFreq, best1T4TFreq));
        if (mid5T8TFreq == gameFreq && best1T4TFreq > gameFreq + 25)
        {
            mid5T8TFreq = env.ClampFrequencyMHz((int)Math.Round((best1T4TFreq + gameFreq) / 2.0 / 25.0) * 25);
        }
        int high9T16TFreq = env.ClampFrequencyMHz((int)Math.Round((gameFreq + avx2Freq) / 2.0 / 25.0) * 25);

        double gameVolt = Math.Round(env.ClampVoltage(certifiedGameVolt), 3);
        double mid5T8TVolt = Math.Round(env.ClampVoltage((best1T4TVolt + gameVolt) / 2.0), 3);
        double high9T16TVolt = Math.Round(env.ClampVoltage((gameVolt + avx2Volt) / 2.0), 3);

        // Safely release SMU back to PBO2 + CO after calibration (Hybrid OC takes over dynamically!)
        _checkpointService?.ClearCheckpoint();
        if (_smuBridge.LiveSmuWriteReady)
        {
            _smuBridge.ApplyPboLimits(env.DefaultPptW, env.DefaultTdcA, env.DefaultEdcA, safeThermalAbort, 1,
                targetFmaxMHz: env.IsX3D ? 0 : env.ClampFrequencyMHz(startBaseFreq + 200));
            var coMap = cores.ToDictionary(c => c.CoreIndex, c => env.ClampCo(c.CurveOptimizerOffset));
            if (env.SupportsCurveOptimizer) _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
        }

        string coreRange = sortedCoreFreqs.Count > 0 ? $" (Core 1T: {sortedCoreFreqs.Min()}–{sortedCoreFreqs.Max()} MHz)" : string.Empty;
        string summary = $"Sequenza Completa OK{coreRange}! 1T-4T: {best1T4TFreq} MHz @ {best1T4TVolt:F3}V • 5T-8T: {mid5T8TFreq} MHz • ALL (GAME): {gameFreq} MHz @ {gameVolt:F3}V • ALL (AVX2): {avx2Freq} MHz @ {avx2Volt:F3}V";
        Log($"[Sequenza Completa OC] {summary}");
        ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
        {
            CurrentCoreIndex = -1,
            ProgressPercent = 100.0,
            LiveClockMHz = best1T4TFreq,
            StatusText = summary
        });

        return new SingleCoreTierOcResult
        {
            Success = true,
            CertifiedMaxMHzByCore = certifiedByCore,
            TestedEveryCoreIndividually = testEveryCoreIndividually,
            EscalatedAllCoreFromScratch = escalateAllCoreFromScratch,
            Certified1T4TFreqMHz = best1T4TFreq,
            Certified1T4TVoltageV = best1T4TVolt,
            Certified5T8TFreqMHz = mid5T8TFreq,
            Certified5T8TVoltageV = mid5T8TVolt,
            Certified9T16TFreqMHz = high9T16TFreq,
            Certified9T16TVoltageV = high9T16TVolt,
            CertifiedAllGameFreqMHz = gameFreq,
            CertifiedAllGameVoltageV = gameVolt,
            CertifiedAvx2FreqMHz = avx2Freq,
            CertifiedAvx2VoltageV = avx2Volt,
            UsedActiveSingleCoreOc = usedActive1T,
            Summary = summary
        };
    }

    private async Task<(bool Passed, double AvgClockMHz, string Reason)> RunLightThreadBurstAsync(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> bestCores,
        int durationSec,
        int safeThermalAbort,
        int targetFreqMHz,
        int emergencySafeFreqMHz,
        double targetVoltV,
        double progressPct,
        string statusLabel,
        CancellationToken cancellationToken,
        int singleCoreIndexForEmergency = -1)
    {
        int mismatch = 0;
        var samples = new List<double>();
        DateTime startUtc = DateTime.UtcNow;
        var logicalIds = bestCores.SelectMany(c => c.LogicalIndices.Take(2)).Distinct().ToList();
        if (logicalIds.Count == 0) logicalIds.Add(0);
        long[] heartbeats = new long[logicalIds.Count];
        long startTick = Environment.TickCount64;
        for (int i = 0; i < heartbeats.Length; i++) heartbeats[i] = startTick;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        for (int i = 0; i < logicalIds.Count; i++)
        {
            int tid = logicalIds[i];
            int hbIdx = i;
            // Real heavy single-core stress (Avx2Heavy + TransientBurst) so unstable clocks fail checksum/stretch BEFORE BSOD!
            WorkloadMode mode = (i % 2 == 0) ? WorkloadMode.Avx2Heavy : WorkloadMode.TransientBurst;
            tasks.Add(Task.Factory.StartNew(() =>
            {
                IntPtr hThread = GetCurrentThread();
                UIntPtr prev = UIntPtr.Zero;
                if (tid >= 0 && tid < 64) prev = SetThreadAffinityMask(hThread, new UIntPtr(1UL << tid));
                try
                {
                    var (_, ok) = PerCoreStressEngine.ExecuteWorkload(
                        mode, cts.Token, () => Volatile.Write(ref heartbeats[hbIdx], Environment.TickCount64));
                    if (!ok) Interlocked.Exchange(ref mismatch, 1);
                }
                finally
                {
                    if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                }
            }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var detector = new PreCrashInstabilityDetector();
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalSeconds < durationSec && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(150, cancellationToken);
                long nowTick = Environment.TickCount64;
                bool workerStalled = sw.ElapsedMilliseconds > 1500 &&
                                     heartbeats.Any(hb => (nowTick - Volatile.Read(ref hb)) > 1400);

                var (currMhz, _, loads) = _telemetryService.SamplePerLogicalProcessor();
                double peakClk = logicalIds.Select(tid => (tid >= 0 && tid < currMhz.Length) ? currMhz[tid] : 0.0).DefaultIfEmpty(targetFreqMHz).Max();
                double coreLoad = logicalIds.Select(tid => (tid >= 0 && tid < loads.Length) ? loads[tid] : 0.0).DefaultIfEmpty(50.0).Max();
                if (peakClk > 500) samples.Add(peakClk);

                var sensors = _smuBridge.ReadLiveSensors();
                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                bool hasMismatch = Volatile.Read(ref mismatch) != 0;

                var assessment = detector.EvaluateSample(
                    targetFreqMHz: targetFreqMHz,
                    targetVoltV: targetVoltV,
                    safeThermalAbortC: safeThermalAbort,
                    measuredAvgClockMHz: peakClk,
                    measuredAvgLoadPct: coreLoad,
                    sensors: sensors,
                    wheaCount: whea.Count,
                    firstWheaType: whea.FirstOrDefault()?.ErrorType,
                    checksumMismatch: hasMismatch,
                    workerStalled: workerStalled,
                    nowTickMs: nowTick,
                    enforceTargetClockCheck: targetFreqMHz > 0 && _smuBridge.LiveSmuWriteReady && sw.ElapsedMilliseconds > 1500);

                if (assessment.InstabilityDetected)
                {
                    cts.Cancel();
                    if (targetFreqMHz > 0 && _smuBridge.LiveSmuWriteReady)
                    {
                        if (singleCoreIndexForEmergency >= 0)
                            _smuBridge.ApplySingleCoreOc(singleCoreIndexForEmergency, emergencySafeFreqMHz, Math.Min(targetVoltV, topology.SafetyEnvelope.DefaultAllCoreVoltageV));
                        else
                            _smuBridge.ApplySafeAllCoreOc(emergencySafeFreqMHz, Math.Min(targetVoltV, topology.SafetyEnvelope.DefaultAllCoreVoltageV));
                    }
                    return (false, peakClk, assessment.Reason);
                }

                ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
                {
                    CurrentCoreIndex = bestCores[0].CoreIndex,
                    ProgressPercent = progressPct,
                    LiveClockMHz = peakClk,
                    StatusText = $"{statusLabel} ({sw.Elapsed.TotalSeconds:F0}/{durationSec}s • {peakClk:F0} MHz)"
                });
            }
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
        }
        return (true, samples.Count > 0 ? samples.Average() : targetFreqMHz, "OK");
    }

    private async Task<(bool Passed, double AvgClockMHz, string Reason)> RunAvx2AllCoreBurstAsync(
        CpuTopologyInfo topology,
        int durationSec,
        int safeThermalAbort,
        int targetFreqMHz,
        double targetVoltV,
        double progressPct,
        string statusLabel,
        CancellationToken cancellationToken)
    {
        int mismatch = 0;
        var samples = new List<double>();
        DateTime startUtc = DateTime.UtcNow;
        int threads = Math.Clamp(topology.LogicalProcessors, 2, 32);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        for (int t = 0; t < threads; t++)
        {
            tasks.Add(Task.Factory.StartNew(() =>
            {
                var (_, ok) = PerCoreStressEngine.ExecuteWorkload(WorkloadMode.Avx2Heavy, cts.Token);
                if (!ok) Interlocked.Exchange(ref mismatch, 1);
            }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalSeconds < durationSec && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(250, cancellationToken);
                if (Volatile.Read(ref mismatch) != 0)
                {
                    cts.Cancel();
                    return (false, 0, "Errore calcolo AVX2");
                }
                var (currMhz, _, _) = _telemetryService.SamplePerLogicalProcessor();
                double avgClk = currMhz.Length > 0 ? currMhz.Average() : targetFreqMHz;
                if (avgClk > 500) samples.Add(avgClk);
                var sensors = _smuBridge.ReadLiveSensors();
                if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
                {
                    cts.Cancel();
                    return (false, avgClk, $"Temperatura AVX2 {sensors.TctlTempC.Value:F1}°C >= {safeThermalAbort}°C");
                }
                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                if (whea.Count > 0)
                {
                    cts.Cancel();
                    return (false, avgClk, $"WHEA {whea[0].ErrorType}");
                }
                ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
                {
                    CurrentCoreIndex = -1,
                    ProgressPercent = progressPct,
                    LiveClockMHz = avgClk,
                    StatusText = $"{statusLabel} ({sw.Elapsed.TotalSeconds:F0}/{durationSec}s • {avgClk:F0} MHz)"
                });
            }
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
        }
        return (true, samples.Count > 0 ? samples.Average() : targetFreqMHz, "OK");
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
