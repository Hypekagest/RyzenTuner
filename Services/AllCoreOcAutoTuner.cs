using System.Diagnostics;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public enum AllCoreTuningPreset
{
    CoolUndervolt,
    BalancedDaily,
    MaxSafePerformance
}

public sealed class AllCoreOcStepProgress : EventArgs
{
    public int TestingFreqMHz { get; init; }
    public double TestingVoltageV { get; init; }
    public double ProgressPercent { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

public sealed class AllCoreOcResult
{
    public bool Success { get; init; }
    public int RecommendedFreqMHz { get; init; }
    public double RecommendedVoltageV { get; init; }
    public int StepsCompleted { get; init; }
    public bool StoppedByThermal { get; init; }
    public bool StoppedByWheaOrError { get; init; }
    public bool DoubleConfirmed { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Safe automated All-Core Overclock Auto-Tuner with:
///   - Selectable 25 MHz / 50 MHz step size
///   - Atomic crash-recovery checkpoints flushed to disk BEFORE every SMU apply
///   - "Phoenix-style" PreCrashInstabilityDetector (150ms WHEA-19/18, Clock Stretching, Vdroop, Thermal slope, Thread Stall)
///     with instant emergency SMU frequency cut BEFORE a BSOD occurs
///   - Exact backoff -25 MHz + 2/2 consecutive confirmation verification loop.
/// </summary>
public sealed class AllCoreOcAutoTuner
{
    private readonly WheaMonitorService _wheaMonitor;
    private readonly RyzenSmuBridge _smuBridge;
    private readonly NativeTelemetryService? _telemetryService;
    private readonly TuningCheckpointService? _checkpointService;

    public event EventHandler<AllCoreOcStepProgress>? ProgressChanged;
    public event EventHandler<string>? LogMessage;

    public AllCoreOcAutoTuner(
        WheaMonitorService wheaMonitor,
        RyzenSmuBridge smuBridge,
        NativeTelemetryService? telemetryService = null,
        TuningCheckpointService? checkpointService = null)
    {
        _wheaMonitor = wheaMonitor;
        _smuBridge = smuBridge;
        _telemetryService = telemetryService;
        _checkpointService = checkpointService;
    }

    public static int NormalizeStepMHz(int stepMHz) => stepMHz == 25 ? 25 : 50;

    public static (int FinalFreqMHz, bool HitInstability, bool DoubleConfirmed) RunEscalationDoubleConfirmSimulation(
        int startFreqMHz,
        int ceilingFreqMHz,
        int minFreqMHz,
        int stepMHz,
        Func<int, int, bool> testPassPredicate)
    {
        int step = NormalizeStepMHz(stepMHz);
        int current = startFreqMHz;
        int lastStable = startFreqMHz;
        bool hitInstability = false;
        int attemptNum = 0;

        while (current <= ceilingFreqMHz)
        {
            attemptNum++;
            if (testPassPredicate(current, attemptNum))
            {
                lastStable = current;
                current += step;
            }
            else
            {
                hitInstability = true;
                break;
            }
        }

        int verifyFreq = hitInstability
            ? Math.Max(minFreqMHz, current - 25)
            : lastStable;

        while (verifyFreq >= minFreqMHz)
        {
            attemptNum++;
            bool pass1 = testPassPredicate(verifyFreq, attemptNum);
            if (!pass1)
            {
                verifyFreq -= 25;
                continue;
            }

            attemptNum++;
            bool pass2 = testPassPredicate(verifyFreq, attemptNum);
            if (pass2)
            {
                return (verifyFreq, hitInstability, true);
            }

            verifyFreq -= 25;
        }

        return (minFreqMHz, hitInstability, false);
    }

    public static (int StartFreqMHz, int CeilingFreqMHz, double SafeVoltageV) GetPresetParameters(
        AllCoreTuningPreset preset,
        CpuTopologyInfo topology)
    {
        var env = topology.SafetyEnvelope;
        int baseClock = topology.BaseClockMHz > 2000 ? topology.BaseClockMHz : env.MinManualFreqMHz;

        if (env.Generation == RyzenGeneration.Zen5GraniteRidge && env.IsX3D)
        {
            return preset switch
            {
                AllCoreTuningPreset.CoolUndervolt => (4800, env.HardMaxManualFreqMHz, Math.Min(1.100, env.RecommendedMaxDailyVoltageV)),
                AllCoreTuningPreset.BalancedDaily => (4950, env.HardMaxManualFreqMHz, Math.Min(1.120, env.RecommendedMaxDailyVoltageV)),
                AllCoreTuningPreset.MaxSafePerformance => (5050, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),
                _ => (4950, env.HardMaxManualFreqMHz, Math.Min(1.120, env.RecommendedMaxDailyVoltageV))
            };
        }

        return (env.Generation, preset) switch
        {
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.CoolUndervolt) => (4700, env.HardMaxManualFreqMHz, Math.Min(1.115, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.BalancedDaily) => (4900, env.HardMaxManualFreqMHz, Math.Min(1.140, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.MaxSafePerformance) => (5050, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.CoolUndervolt) => (4600, env.HardMaxManualFreqMHz, Math.Min(1.125, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.BalancedDaily) => (4800, env.HardMaxManualFreqMHz, Math.Min(1.155, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.MaxSafePerformance) => (4950, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.CoolUndervolt) => (4150, env.HardMaxManualFreqMHz, Math.Min(1.150, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.BalancedDaily) => (4300, env.HardMaxManualFreqMHz, Math.Min(1.185, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.MaxSafePerformance) => (4400, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.CoolUndervolt) => (3950, env.HardMaxManualFreqMHz, Math.Min(1.140, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.BalancedDaily) => (4050, env.HardMaxManualFreqMHz, Math.Min(1.165, env.RecommendedMaxDailyVoltageV)),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.MaxSafePerformance) => (4150, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            _ => (env.ClampFrequencyMHz(baseClock + 200), env.HardMaxManualFreqMHz, env.ClampVoltage(env.RecommendedMaxDailyVoltageV))
        };
    }

    public async Task<AllCoreOcResult> RunAutoTuneAsync(
        CpuTopologyInfo topology,
        AllCoreTuningPreset preset,
        int secondsPerStep,
        int thermalAbortC,
        CancellationToken cancellationToken,
        int stepMHz = 50,
        TuningCheckpoint? resumeFromCrash = null)
    {
        var env = topology.SafetyEnvelope;
        if (!env.SupportsManualAllCoreOc)
        {
            Log($"[Auto-Tuner All-Core] {env.X3DProtectionNote}");
            return new AllCoreOcResult
            {
                Success = false,
                RecommendedFreqMHz = env.DefaultAllCoreFreqMHz,
                RecommendedVoltageV = env.DefaultAllCoreVoltageV,
                Summary = env.X3DProtectionNote
            };
        }

        // P0-05 HARD GUARD: Reject incompatible checkpoints (e.g. SingleCoreTableOc, GamingOc, wrong CPU/topology)
        // BEFORE reading single-core frequency/voltage or touching hardware!
        if (resumeFromCrash != null)
        {
            var (cpOk, cpStatus, cpReason) = TuningCheckpointService.ValidateCheckpoint(resumeFromCrash, topology);
            if (!cpOk || !resumeFromCrash.TunerKind.Equals("AllCoreOc", StringComparison.OrdinalIgnoreCase))
            {
                string rejectMsg = $"[All-Core Auto-Tuner] Checkpoint rifiutato ({cpStatus}, kind='{resumeFromCrash.TunerKind}'): {cpReason}";
                Log(rejectMsg);
                return new AllCoreOcResult
                {
                    Success = false,
                    RecommendedFreqMHz = env.DefaultAllCoreFreqMHz,
                    RecommendedVoltageV = env.DefaultAllCoreVoltageV,
                    Summary = rejectMsg
                };
            }
        }

        int step = NormalizeStepMHz(stepMHz);
        var (startFreq, ceilingFreq, rawVoltage) = GetPresetParameters(preset, topology);

        int safeFreq = env.ClampFrequencyMHz(startFreq);
        int maxTargetFreq = env.ClampFrequencyMHz(ceilingFreq);
        double safeVolt = resumeFromCrash != null && resumeFromCrash.LastStableWasVerified && resumeFromCrash.LastStableVoltageV > 0.8
            ? env.ClampVoltage(resumeFromCrash.LastStableVoltageV)
            : env.ClampVoltage(rawVoltage);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        int stepDurationMs = Math.Clamp(secondsPerStep, 5, 120) * 1000;

        int estSteps = Math.Max(2, ((maxTargetFreq - safeFreq) / step) + 3);
        int bestStableFreq = resumeFromCrash != null && resumeFromCrash.LastStableWasVerified && resumeFromCrash.LastStableFreqMHz > 500
            ? env.ClampFrequencyMHz(resumeFromCrash.LastStableFreqMHz)
            : safeFreq;
        int stepsDone = 0;
        bool stoppedByThermal = false;
        bool stoppedByError = resumeFromCrash != null;

        var cp = new TuningCheckpoint
        {
            Active = true,
            TunerKind = "AllCoreOc",
            CpuModelKey = SiliconMlEngine.ExtractCpuModelKey(topology.ProcessorName),
            PhysicalCores = topology.PhysicalCores,
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            LastStableWasVerified = resumeFromCrash?.LastStableWasVerified ?? false,
            StepMHz = step,
            SecondsPerStep = secondsPerStep,
            ThermalAbortC = safeThermalAbort,
            AllCorePresetName = preset.ToString(),
            LastStableFreqMHz = bestStableFreq,
            LastStableVoltageV = safeVolt
        };

        int currentFreq = safeFreq;
        bool doubleConfirmed = false;
        int finalFreq = bestStableFreq;

        try
        {
        if (resumeFromCrash != null)
        {
            int resumeFreq = TuningCheckpointService.ComputeResumeVerifyFreqMHz(resumeFromCrash, env);
            Log($"[All-Core Crash Recovery] Ripresa automatica dopo riavvio a {resumeFromCrash.AttemptedFreqMHz} MHz -> parto direttamente dalla doppia verifica 2/2 a {resumeFreq} MHz!");
            currentFreq = resumeFreq + 25; // Phase 2 starts at currentFreq - 25 = resumeFreq
        }
        else
        {
            Log($"[Auto-Tuner All-Core] Avvio profilo '{preset}' su {env.Codename}: partenza {safeFreq} MHz @ {safeVolt:F3}V, step +{step} MHz, Phoenix Pre-Crash Guard + Checkpoint atomici attivi.");

            // ============================================================
            // PHASE 1: Escalate +step MHz until instability or ceiling
            // ============================================================
            while (currentFreq <= maxTargetFreq && !cancellationToken.IsCancellationRequested)
            {
                cp.Phase = "Stage2Escalate";
                cp.AttemptedFreqMHz = currentFreq;
                cp.AttemptedVoltageV = safeVolt;
                cp.LastStableFreqMHz = bestStableFreq;
                cp.LastStableVoltageV = safeVolt;
                _checkpointService?.SaveCheckpoint(cp);

                var (passed, thermalHit, errHit, reason) = await RunSingleAllCorePassAsync(
                    topology, currentFreq, bestStableFreq, safeVolt, stepDurationMs, safeThermalAbort,
                    stepsDone, estSteps, $"Salita +{step}MHz", cancellationToken);

                stepsDone++;
                if (!passed)
                {
                    stoppedByThermal = thermalHit;
                    stoppedByError = errHit;
                    Log($"[Auto-Tuner All-Core] Instabilità intercettata a {currentFreq} MHz ({reason}) -> backoff -25 MHz + doppia verifica 2/2!");
                    break;
                }

                bestStableFreq = currentFreq;
                cp.LastStableFreqMHz = bestStableFreq;
                cp.LastStableVoltageV = safeVolt;
                cp.LastStableWasVerified = true;
                _checkpointService?.SaveCheckpoint(cp);

                Log($"[All-Core] {currentFreq} MHz @ {safeVolt:F3}V SUPERATO (0 WHEA, Pre-Crash Guard OK) -> provo +{step} MHz.");
                currentFreq += step;
            }
        }

        // ============================================================
        // PHASE 2: Step back -25 MHz & Double-Confirmation Loop (2/2)
        // ============================================================
        int verifyFreq = (stoppedByThermal || stoppedByError)
            ? env.ClampFrequencyMHz(currentFreq - 25)
            : bestStableFreq;

        finalFreq = verifyFreq;

        while (verifyFreq >= env.MinManualFreqMHz && !cancellationToken.IsCancellationRequested)
        {
            int emergencyFallback = env.ClampFrequencyMHz(Math.Min(bestStableFreq, verifyFreq - 25));

            cp.Phase = "Stage2Verify1";
            cp.AttemptedFreqMHz = verifyFreq;
            cp.AttemptedVoltageV = safeVolt;
            cp.LastStableFreqMHz = bestStableFreq;
            _checkpointService?.SaveCheckpoint(cp);

            Log($"[All-Core Verifica 1/2] Test stabilità a {verifyFreq} MHz @ {safeVolt:F3}V...");
            var (pass1, thm1, err1, reason1) = await RunSingleAllCorePassAsync(
                topology, verifyFreq, emergencyFallback, safeVolt, stepDurationMs, safeThermalAbort,
                Math.Max(estSteps - 2, stepsDone), Math.Max(estSteps, stepsDone + 2),
                "Verifica 1/2", cancellationToken);
            stepsDone++;

            if (!pass1)
            {
                stoppedByThermal |= thm1;
                stoppedByError |= err1;
                Log($"[All-Core Verifica 1/2] Fallita a {verifyFreq} MHz ({reason1}) -> scendo ancora di -25 MHz.");
                verifyFreq -= 25;
                continue;
            }

            cp.Phase = "Stage2Verify2";
            cp.AttemptedFreqMHz = verifyFreq;
            cp.LastStableFreqMHz = verifyFreq;
            _checkpointService?.SaveCheckpoint(cp);

            Log($"[All-Core Verifica 2/2] Pass 1 OK! Ripeto il test alla stessa frequenza {verifyFreq} MHz @ {safeVolt:F3}V per conferma definitiva...");
            var (pass2, thm2, err2, reason2) = await RunSingleAllCorePassAsync(
                topology, verifyFreq, emergencyFallback, safeVolt, stepDurationMs, safeThermalAbort,
                Math.Max(estSteps - 1, stepsDone), Math.Max(estSteps, stepsDone + 1),
                "Conferma 2/2", cancellationToken);
            stepsDone++;

            if (pass2)
            {
                finalFreq = verifyFreq;
                doubleConfirmed = true;
                Log($"[All-Core Conferma 2/2] CONFERMATO STABILE 2/2 a {finalFreq} MHz @ {safeVolt:F3}V!");
                break;
            }

            stoppedByThermal |= thm2;
            stoppedByError |= err2;
            Log($"[All-Core Verifica 2/2] Instabile alla seconda verifica a {verifyFreq} MHz ({reason2}) -> scendo di -25 MHz e riprovo.");
            verifyFreq -= 25;
        }
        }
        catch (OperationCanceledException)
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.RevertToSafeStock();
            }
            _checkpointService?.ClearCheckpoint();
            throw;
        }
        catch
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.RevertToSafeStock();
            }
            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.RevertToSafeStock();
            }
            _checkpointService?.ClearCheckpoint();
            return new AllCoreOcResult
            {
                Success = false,
                RecommendedFreqMHz = env.ClampFrequencyMHz(bestStableFreq),
                RecommendedVoltageV = safeVolt,
                StepsCompleted = stepsDone,
                Summary = "Auto-Tuner All-Core interrotto dall'utente (SMU ripristinato in sicurezza a PBO Stock)."
            };
        }

        finalFreq = env.ClampFrequencyMHz(finalFreq);

        // Clean completion -> clear crash recovery checkpoint!
        _checkpointService?.ClearCheckpoint();

        if (!doubleConfirmed)
        {
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.RevertToSafeStock();
            }
            string failSummary = $"All-Core OC non confermato 2/2 ({finalFreq} MHz @ {safeVolt:F3}V non verificato stabilmente): SMU ripristinato in sicurezza a PBO Stock.";
            Log($"[Auto-Tuner All-Core] {failSummary}");
            ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
            {
                TestingFreqMHz = finalFreq,
                TestingVoltageV = safeVolt,
                ProgressPercent = 100.0,
                StatusText = failSummary
            });
            return new AllCoreOcResult
            {
                Success = false,
                RecommendedFreqMHz = finalFreq,
                RecommendedVoltageV = safeVolt,
                StepsCompleted = stepsDone,
                StoppedByThermal = stoppedByThermal,
                StoppedByWheaOrError = stoppedByError,
                DoubleConfirmed = false,
                Summary = failSummary
            };
        }

        if (!_smuBridge.LiveSmuWriteReady)
        {
            return new AllCoreOcResult
            {
                Success = false,
                RecommendedFreqMHz = finalFreq,
                RecommendedVoltageV = safeVolt,
                StepsCompleted = stepsDone,
                DoubleConfirmed = false,
                Summary = "All-Core OC non certificabile: SMU Live non connesso (modalità simulata)."
            };
        }

        var finalApply = _smuBridge.ApplySafeAllCoreOc(finalFreq, safeVolt, ProfileRowScope.AllCoreAvx2);
        if (!finalApply.IsFullyVerified)
        {
            _smuBridge.RevertToSafeStock();
            return new AllCoreOcResult
            {
                Success = false,
                RecommendedFreqMHz = finalFreq,
                RecommendedVoltageV = safeVolt,
                StepsCompleted = stepsDone,
                DoubleConfirmed = false,
                Summary = $"All-Core OC fallito/non verificato in applicazione finale ({finalApply.Status}: {finalApply.Message}): ripristinato Stock."
            };
        }

        string confirmTag = " (Doppia verifica 2/2 SUPERATA)";
        string summary = $"All-Core OC completato{confirmTag}: {finalFreq} MHz @ {safeVolt:F3}V salvato e applicato!";
        Log($"[Auto-Tuner All-Core] {summary}");

        ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
        {
            TestingFreqMHz = finalFreq,
            TestingVoltageV = safeVolt,
            ProgressPercent = 100.0,
            StatusText = summary
        });

        return new AllCoreOcResult
        {
            Success = true,
            RecommendedFreqMHz = finalFreq,
            RecommendedVoltageV = safeVolt,
            StepsCompleted = stepsDone,
            StoppedByThermal = stoppedByThermal,
            StoppedByWheaOrError = stoppedByError,
            DoubleConfirmed = true,
            Summary = summary
        };
    }

    /// <summary>
    /// P1-01: Pure evaluator requiring valid loaded CPU windows (clock + real load + live non-cached temp + active workers)
    /// covering >= 65% of the requested duration before declaring an All-Core step passed.
    /// </summary>
    public static (bool Passed, string Reason) EvaluateAllCorePassTelemetry(
        int validLoadedWindows,
        int minRequiredWindows,
        double activeLoadedMs,
        int requiredDurationMs,
        bool workerFaulted,
        string? workerError,
        bool canceled)
    {
        if (canceled) return (false, "Annullato dall'utente");
        if (workerFaulted) return (false, $"Eccezione worker All-Core: {workerError ?? "errore sconosciuto"}");
        if (validLoadedWindows < minRequiredWindows)
            return (false, $"Inconclusive: finestre telemetria sotto carico insufficienti ({validLoadedWindows}/{minRequiredWindows}, richiesti clock>500MHz, carico>=50% e sensori live).");
        double minActiveMs = Math.Max(500.0, requiredDurationMs * 0.65);
        if (activeLoadedMs < minActiveMs)
            return (false, $"Inconclusive: durata utile sotto carico insufficiente ({activeLoadedMs / 1000.0:F1}s su {requiredDurationMs / 1000.0:F1}s richiesti).");
        return (true, "OK");
    }

    private async Task<(bool Passed, bool ThermalHit, bool ErrorHit, string Reason)> RunSingleAllCorePassAsync(
        CpuTopologyInfo topology,
        int freqMHz,
        int emergencySafeFreqMHz,
        double voltV,
        int durationMs,
        int safeThermalAbort,
        int stepIndex,
        int totalEstSteps,
        string phaseLabel,
        CancellationToken cancellationToken)
    {
        DateTime stepStartUtc = DateTime.UtcNow;
        var apply = _smuBridge.ApplySafeAllCoreOc(freqMHz, voltV);
        Log($"[All-Core • {phaseLabel}] Applico {freqMHz} MHz @ {voltV:F3}V ({(apply.SimulatedOnly ? "Simulato" : "SMU Live")})...");
        if (!apply.Success || apply.SimulatedOnly)
        {
            return (false, false, true, apply.SimulatedOnly
                ? "SMU non disponibile (modalità simulata: certificazione live bloccata)"
                : $"SMU rifiutato: {apply.Message}");
        }

        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int threadCount = Math.Max(1, topology.LogicalProcessors);
        int mismatchFlag = 0;
        long[] heartbeats = new long[threadCount];
        long startTick = Environment.TickCount64;
        for (int i = 0; i < threadCount; i++) heartbeats[i] = startTick;

        var workerTask = Task.Run(() =>
        {
            Parallel.For(0, threadCount, new ParallelOptions { MaxDegreeOfParallelism = threadCount }, idx =>
            {
                WorkloadMode mode = (idx % 2 == 0) ? WorkloadMode.Avx2Heavy : WorkloadMode.MixedFloatInt;
                var (_, ok) = PerCoreStressEngine.ExecuteWorkload(
                    mode, stepCts.Token, () => Volatile.Write(ref heartbeats[idx], Environment.TickCount64));
                if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
            });
        }, CancellationToken.None);

        var detector = new PreCrashInstabilityDetector();
        var sw = Stopwatch.StartNew();
        int validLoadedWindows = 0;
        double activeLoadedMs = 0;
        long prevLoopTick = Environment.TickCount64;
        try
        {
            while (sw.ElapsedMilliseconds < durationMs && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(150, cancellationToken);

                long nowTick = Environment.TickCount64;
                double dtMs = Math.Clamp(nowTick - prevLoopTick, 50, 1000);
                prevLoopTick = nowTick;

                bool workerStalled = sw.ElapsedMilliseconds > 1500 &&
                                     heartbeats.Any(hb => (nowTick - Volatile.Read(ref hb)) > 1400);

                double avgClock = 0;
                double avgLoad = 0;
                if (_telemetryService != null)
                {
                    var (currMhz, _, loads) = _telemetryService.SamplePerLogicalProcessor();
                    if (currMhz.Length > 0) avgClock = currMhz.Average();
                    if (loads.Length > 0) avgLoad = loads.Average();
                }

                var sensors = _smuBridge.ReadLiveSensors();
                bool freshTempOk = sensors.IsLiveSmuData && !sensors.IsCachedFallback && sensors.TctlTempC.HasValue;
                if (avgClock > 500 && avgLoad >= 50.0 && freshTempOk && !workerStalled)
                {
                    validLoadedWindows++;
                    activeLoadedMs += dtMs;
                }
                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, stepStartUtc.AddSeconds(-1), 5);
                bool mismatch = Volatile.Read(ref mismatchFlag) != 0;

                var assessment = detector.EvaluateSample(
                    targetFreqMHz: freqMHz,
                    targetVoltV: voltV,
                    safeThermalAbortC: safeThermalAbort,
                    measuredAvgClockMHz: avgClock,
                    measuredAvgLoadPct: avgLoad,
                    sensors: sensors,
                    wheaCount: whea.Count,
                    firstWheaType: whea.FirstOrDefault()?.ErrorType,
                    checksumMismatch: mismatch,
                    workerStalled: workerStalled,
                    nowTickMs: nowTick,
                    enforceTargetClockCheck: _smuBridge.LiveSmuWriteReady && avgClock > 500 && sw.ElapsedMilliseconds > 1500);

                if (assessment.InstabilityDetected)
                {
                    // EMERGENCY SMU CUT BEFORE BSOD!
                    if (_smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplySafeAllCoreOc(emergencySafeFreqMHz, voltV);
                    }
                    return (false, assessment.IsThermalTrigger, !assessment.IsThermalTrigger, assessment.Reason);
                }

                double stepFrac = Math.Min(1.0, sw.ElapsedMilliseconds / (double)durationMs);
                double overallPct = Math.Min(98.0, ((stepIndex + stepFrac) / Math.Max(1, totalEstSteps)) * 100.0);
                string tempText = freshTempOk ? $" • Temp: {sensors.TctlTempC!.Value:F1}°C" : " • Temp: N/D";

                ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
                {
                    TestingFreqMHz = freqMHz,
                    TestingVoltageV = voltV,
                    ProgressPercent = overallPct,
                    StatusText = $"{phaseLabel}: {freqMHz} MHz @ {voltV:F3}V ({sw.Elapsed.TotalSeconds:F0}/{durationMs / 1000}s){tempText}"
                });
            }
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested && _smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplySafeAllCoreOc(emergencySafeFreqMHz, voltV);
            }
            stepCts.Cancel();
            try { await workerTask; } catch { }
        }

        int minSamples = ConfigCatalogService.Hardware.AutoTunerPolicy.MinTelemetrySamplesPerBurst;
        var (evalPassed, evalReason) = EvaluateAllCorePassTelemetry(
            validLoadedWindows, minSamples, activeLoadedMs, durationMs,
            workerTask.IsFaulted, workerTask.Exception?.GetBaseException().Message,
            cancellationToken.IsCancellationRequested);
        return (evalPassed, false, !evalPassed && !cancellationToken.IsCancellationRequested, evalReason);
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
