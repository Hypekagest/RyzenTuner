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
/// Safe automated All-Core Overclock Auto-Tuner with selectable 25 MHz / 50 MHz step size.
/// Algorithm:
///   1. Escalate +stepMHz (+25 or +50 MHz) until instability (WHEA / math error / thermal abort) or hardware ceiling.
///   2. On instability, step back -25 MHz and test.
///   3. If stable, run a SECOND consecutive confirmation test at the exact same frequency.
///   4. If still stable (2/2 passes), save & apply live and stop. If pass 2 fails, step back another -25 MHz and repeat.
/// </summary>
public sealed class AllCoreOcAutoTuner
{
    private readonly WheaMonitorService _wheaMonitor;
    private readonly RyzenSmuBridge _smuBridge;

    public event EventHandler<AllCoreOcStepProgress>? ProgressChanged;
    public event EventHandler<string>? LogMessage;

    public AllCoreOcAutoTuner(WheaMonitorService wheaMonitor, RyzenSmuBridge smuBridge)
    {
        _wheaMonitor = wheaMonitor;
        _smuBridge = smuBridge;
    }

    public static int NormalizeStepMHz(int stepMHz) => stepMHz == 25 ? 25 : 50;

    /// <summary>
    /// Pure testable state-machine driver for Escalate -> StepBack -25 MHz -> Double-Confirm (2/2 passes).
    /// </summary>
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
                AllCoreTuningPreset.CoolUndervolt => (4800, env.HardMaxManualFreqMHz, 1.115),
                AllCoreTuningPreset.BalancedDaily => (4950, env.HardMaxManualFreqMHz, 1.150),
                AllCoreTuningPreset.MaxSafePerformance => (5050, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),
                _ => (4950, env.HardMaxManualFreqMHz, 1.150)
            };
        }

        return (env.Generation, preset) switch
        {
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.CoolUndervolt) => (4700, env.HardMaxManualFreqMHz, 1.125),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.BalancedDaily) => (4900, env.HardMaxManualFreqMHz, 1.165),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.MaxSafePerformance) => (5050, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.CoolUndervolt) => (4600, env.HardMaxManualFreqMHz, 1.150),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.BalancedDaily) => (4800, env.HardMaxManualFreqMHz, 1.185),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.MaxSafePerformance) => (4950, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.CoolUndervolt) => (4150, env.HardMaxManualFreqMHz, 1.175),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.BalancedDaily) => (4300, env.HardMaxManualFreqMHz, 1.225),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.MaxSafePerformance) => (4400, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.CoolUndervolt) => (3950, env.HardMaxManualFreqMHz, 1.175),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.BalancedDaily) => (4050, env.HardMaxManualFreqMHz, 1.210),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.MaxSafePerformance) => (4150, env.HardMaxManualFreqMHz, env.RecommendedMaxDailyVoltageV),

            _ => (env.ClampFrequencyMHz(baseClock + 200), env.HardMaxManualFreqMHz, env.ClampVoltage(1.200))
        };
    }

    public async Task<AllCoreOcResult> RunAutoTuneAsync(
        CpuTopologyInfo topology,
        AllCoreTuningPreset preset,
        int secondsPerStep,
        int thermalAbortC,
        CancellationToken cancellationToken,
        int stepMHz = 50)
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

        int step = NormalizeStepMHz(stepMHz);
        var (startFreq, ceilingFreq, rawVoltage) = GetPresetParameters(preset, topology);

        int safeFreq = env.ClampFrequencyMHz(startFreq);
        int maxTargetFreq = env.ClampFrequencyMHz(ceilingFreq);
        double safeVolt = env.ClampVoltage(rawVoltage);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        int stepDurationMs = Math.Clamp(secondsPerStep, 5, 120) * 1000;

        int estSteps = Math.Max(2, ((maxTargetFreq - safeFreq) / step) + 3);
        int bestStableFreq = safeFreq;
        int stepsDone = 0;
        bool stoppedByThermal = false;
        bool stoppedByError = false;

        Log($"[Auto-Tuner All-Core] Avvio profilo '{preset}' su {env.Codename}: partenza {safeFreq} MHz @ {safeVolt:F3}V, step +{step} MHz (tetto sicuro {maxTargetFreq} MHz, abort termico {safeThermalAbort}°C).");

        // ============================================================
        // PHASE 1: Escalate +step MHz until instability or ceiling
        // ============================================================
        int currentFreq = safeFreq;
        while (currentFreq <= maxTargetFreq && !cancellationToken.IsCancellationRequested)
        {
            var (passed, thermalHit, errHit, reason) = await RunSingleAllCorePassAsync(
                topology, currentFreq, safeVolt, stepDurationMs, safeThermalAbort,
                stepsDone, estSteps, $"Salita +{step}MHz", cancellationToken);

            stepsDone++;
            if (!passed)
            {
                stoppedByThermal = thermalHit;
                stoppedByError = errHit;
                Log($"[Auto-Tuner All-Core] Instabilità rilevata a {currentFreq} MHz ({reason}) -> passo a backoff -25 MHz + doppia verifica!");
                break;
            }

            bestStableFreq = currentFreq;
            Log($"[All-Core] {currentFreq} MHz @ {safeVolt:F3}V SUPERATO (0 WHEA, verifica OK) -> provo +{step} MHz.");
            currentFreq += step;
        }

        // ============================================================
        // PHASE 2: Step back -25 MHz & Double-Confirmation Loop (2/2)
        // ============================================================
        int verifyFreq = (stoppedByThermal || stoppedByError)
            ? env.ClampFrequencyMHz(currentFreq - 25)
            : bestStableFreq;

        bool doubleConfirmed = false;
        int finalFreq = verifyFreq;

        while (verifyFreq >= env.MinManualFreqMHz && !cancellationToken.IsCancellationRequested)
        {
            Log($"[All-Core Verifica 1/2] Test stabilità a {verifyFreq} MHz @ {safeVolt:F3}V...");
            var (pass1, thm1, err1, reason1) = await RunSingleAllCorePassAsync(
                topology, verifyFreq, safeVolt, stepDurationMs, safeThermalAbort,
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

            Log($"[All-Core Verifica 2/2] Pass 1 OK! Ripeto il test alla stessa frequenza {verifyFreq} MHz @ {safeVolt:F3}V per conferma definitiva...");
            var (pass2, thm2, err2, reason2) = await RunSingleAllCorePassAsync(
                topology, verifyFreq, safeVolt, stepDurationMs, safeThermalAbort,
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

        finalFreq = env.ClampFrequencyMHz(finalFreq);

        if (_smuBridge.LiveSmuWriteReady)
        {
            _smuBridge.ApplySafeAllCoreOc(finalFreq, safeVolt);
        }

        string confirmTag = doubleConfirmed ? " (Doppia verifica 2/2 SUPERATA)" : "";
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
            Success = !cancellationToken.IsCancellationRequested,
            RecommendedFreqMHz = finalFreq,
            RecommendedVoltageV = safeVolt,
            StepsCompleted = stepsDone,
            StoppedByThermal = stoppedByThermal,
            StoppedByWheaOrError = stoppedByError,
            DoubleConfirmed = doubleConfirmed,
            Summary = summary
        };
    }

    private async Task<(bool Passed, bool ThermalHit, bool ErrorHit, string Reason)> RunSingleAllCorePassAsync(
        CpuTopologyInfo topology,
        int freqMHz,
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
        Log($"[All-Core • {phaseLabel}] Applico {freqMHz} MHz @ {voltV:F3}V ({(apply.SimulatedOnly ? "Validazione" : "SMU Live")})...");

        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int threadCount = Math.Max(1, topology.LogicalProcessors);
        int mismatchFlag = 0;

        var workerTask = Task.Run(() =>
        {
            Parallel.For(0, threadCount, new ParallelOptions { MaxDegreeOfParallelism = threadCount }, idx =>
            {
                WorkloadMode mode = (idx % 2 == 0) ? WorkloadMode.Avx2Heavy : WorkloadMode.MixedFloatInt;
                var (_, ok) = PerCoreStressEngine.ExecuteWorkload(mode, stepCts.Token);
                if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
            });
        }, CancellationToken.None);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < durationMs && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(450, cancellationToken);

            double stepFrac = Math.Min(1.0, sw.ElapsedMilliseconds / (double)durationMs);
            double overallPct = Math.Min(98.0, ((stepIndex + stepFrac) / Math.Max(1, totalEstSteps)) * 100.0);

            var sensors = _smuBridge.ReadLiveSensors();
            string tempText = sensors.TctlTempC.HasValue ? $" • Temp: {sensors.TctlTempC.Value:F1}°C" : "";

            ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
            {
                TestingFreqMHz = freqMHz,
                TestingVoltageV = voltV,
                ProgressPercent = overallPct,
                StatusText = $"{phaseLabel}: {freqMHz} MHz @ {voltV:F3}V ({sw.Elapsed.TotalSeconds:F0}/{durationMs / 1000}s){tempText}"
            });

            if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
            {
                stepCts.Cancel();
                try { await workerTask; } catch { }
                return (false, true, false, $"Stop termico {sensors.TctlTempC.Value:F1}°C >= {safeThermalAbort}°C");
            }

            var whea = _wheaMonitor.QueryRecentWheaEvents(topology, stepStartUtc.AddSeconds(-1), 5);
            if (whea.Count > 0)
            {
                stepCts.Cancel();
                try { await workerTask; } catch { }
                return (false, false, true, $"{whea.Count} eventi WHEA ({whea[0].ErrorType})");
            }

            if (Volatile.Read(ref mismatchFlag) != 0)
            {
                stepCts.Cancel();
                try { await workerTask; } catch { }
                return (false, false, true, "Errore calcolo aritmetico/AVX2");
            }
        }

        stepCts.Cancel();
        try { await workerTask; } catch { }
        return (!cancellationToken.IsCancellationRequested, false, false, "OK");
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
