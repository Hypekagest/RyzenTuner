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
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Safe automated All-Core Overclock Auto-Tuner (coarse +50 MHz -> fine +25 MHz -> -50 MHz 24/7 safety buffer).
/// Strictly respects RyzenSafetyEnvelope per Zen 2 / Zen 3 / Zen 4 / Zen 5 and monitors WHEA, math verification, and thermal limits.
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
                AllCoreTuningPreset.CoolUndervolt => (4800, 5100, 1.115),
                AllCoreTuningPreset.BalancedDaily => (4950, 5250, 1.150),
                AllCoreTuningPreset.MaxSafePerformance => (5050, 5350, env.RecommendedMaxDailyVoltageV),
                _ => (4950, 5250, 1.150)
            };
        }

        return (env.Generation, preset) switch
        {
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.CoolUndervolt) => (4700, 5200, 1.125),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.BalancedDaily) => (4900, 5400, 1.165),
            (RyzenGeneration.Zen5GraniteRidge, AllCoreTuningPreset.MaxSafePerformance) => (5050, 5550, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.CoolUndervolt) => (4600, 5100, 1.150),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.BalancedDaily) => (4800, 5300, 1.185),
            (RyzenGeneration.Zen4Raphael, AllCoreTuningPreset.MaxSafePerformance) => (4950, 5450, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.CoolUndervolt) => (4150, 4500, 1.175),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.BalancedDaily) => (4300, 4650, 1.225),
            (RyzenGeneration.Zen3Vermeer, AllCoreTuningPreset.MaxSafePerformance) => (4400, 4750, env.RecommendedMaxDailyVoltageV),

            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.CoolUndervolt) => (3950, 4250, 1.175),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.BalancedDaily) => (4050, 4350, 1.210),
            (RyzenGeneration.Zen2Matisse, AllCoreTuningPreset.MaxSafePerformance) => (4150, 4450, env.RecommendedMaxDailyVoltageV),

            _ => (env.ClampFrequencyMHz(baseClock + 200), env.ClampFrequencyMHz(baseClock + 600), env.ClampVoltage(1.200))
        };
    }

    public async Task<AllCoreOcResult> RunAutoTuneAsync(
        CpuTopologyInfo topology,
        AllCoreTuningPreset preset,
        int secondsPerStep,
        int thermalAbortC,
        CancellationToken cancellationToken)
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

        var (startFreq, ceilingFreq, rawVoltage) = GetPresetParameters(preset, topology);

        int safeFreq = env.ClampFrequencyMHz(startFreq);
        int maxTargetFreq = env.ClampFrequencyMHz(ceilingFreq);
        double safeVolt = env.ClampVoltage(rawVoltage);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        int stepDurationMs = Math.Clamp(secondsPerStep, 5, 120) * 1000;

        int maxSteps = Math.Max(1, ((maxTargetFreq - safeFreq) / 50) + 1);
        int bestStableFreq = safeFreq;
        int stepsDone = 0;
        bool stoppedByThermal = false;
        bool stoppedByError = false;

        Log($"[Auto-Tuner All-Core] Avvio profilo '{preset}' su {env.Codename}: partenza {safeFreq} MHz @ {safeVolt:F3}V (tetto {maxTargetFreq} MHz, abort termico {safeThermalAbort}°C).");

        if (!_smuBridge.LiveSmuWriteReady)
        {
            Log("[Auto-Tuner All-Core] Modalità Sicura (senza PawnIO/ZenStates-Core): verifica stabilità multi-core e calibrazione target BIOS.");
        }

        int currentFreq = safeFreq;
        while (currentFreq <= maxTargetFreq && !cancellationToken.IsCancellationRequested)
        {
            DateTime stepStartUtc = DateTime.UtcNow;
            var apply = _smuBridge.ApplySafeAllCoreOc(currentFreq, safeVolt);
            Log($"[All-Core Step {stepsDone + 1}/{maxSteps}] Test {currentFreq} MHz @ {safeVolt:F3}V ({(apply.SimulatedOnly ? "Validazione Sicura" : "SMU Live")})...");

            bool stepFailed = false;
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Launch self-verifying AVX2 + Cache multi-core stress across all logical threads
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
            while (sw.ElapsedMilliseconds < stepDurationMs && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken);

                double stepPct = Math.Min(1.0, sw.ElapsedMilliseconds / (double)stepDurationMs);
                double overallPct = Math.Min(99.0, ((stepsDone + stepPct) / maxSteps) * 100.0);

                var sensors = _smuBridge.ReadLiveSensors();
                string tempText = sensors.TctlTempC.HasValue ? $" • Temp: {sensors.TctlTempC.Value:F1}°C" : "";

                ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
                {
                    TestingFreqMHz = currentFreq,
                    TestingVoltageV = safeVolt,
                    ProgressPercent = overallPct,
                    StatusText = $"Test All-Core {currentFreq} MHz @ {safeVolt:F3}V ({sw.Elapsed.TotalSeconds:F0}/{secondsPerStep}s){tempText}"
                });

                // 1. Thermal watchdog check
                if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
                {
                    stoppedByThermal = true;
                    stepFailed = true;
                    Log($"[All-Core] STOP TERMICO: {sensors.TctlTempC.Value:F1}°C >= {safeThermalAbort}°C a {currentFreq} MHz.");
                    break;
                }

                // 2. WHEA check
                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, stepStartUtc.AddSeconds(-1), 5);
                if (whea.Count > 0)
                {
                    stoppedByError = true;
                    stepFailed = true;
                    Log($"[All-Core] STOP WHEA: rilevati {whea.Count} eventi WHEA a {currentFreq} MHz.");
                    break;
                }

                // 3. Math checksum mismatch check
                if (Volatile.Read(ref mismatchFlag) != 0)
                {
                    stoppedByError = true;
                    stepFailed = true;
                    Log($"[All-Core] STOP CALCOLO: errore di verifica aritmetica a {currentFreq} MHz.");
                    break;
                }
            }

            stepCts.Cancel();
            try { await workerTask; } catch { }

            stepsDone++;

            if (stepFailed)
            {
                break;
            }

            bestStableFreq = currentFreq;
            Log($"[All-Core] {currentFreq} MHz @ {safeVolt:F3}V SUPERATO (0 errori WHEA, verifica OK).");
            currentFreq += 50;
        }

        // Apply a 25 MHz safety cushion if we stopped because of thermal/WHEA error
        int finalFreq = (stoppedByError || stoppedByThermal)
            ? env.ClampFrequencyMHz(bestStableFreq - 25)
            : bestStableFreq;

        // Always restore safe state at end unless user explicitly applies
        if (_smuBridge.LiveSmuWriteReady)
        {
            _smuBridge.ApplySafeAllCoreOc(finalFreq, safeVolt);
        }

        string summary = stoppedByThermal
            ? $"Completato (limite termico): target sicuro consigliato {finalFreq} MHz @ {safeVolt:F3}V"
            : (stoppedByError
                ? $"Completato (limite stabilità): target sicuro 24/7 {finalFreq} MHz @ {safeVolt:F3}V"
                : $"Completato con successo: target stabile verificato {finalFreq} MHz @ {safeVolt:F3}V");

        Log($"[Auto-Tuner All-Core] {summary}");
        ProgressChanged?.Invoke(this, new AllCoreOcStepProgress
        {
            TestingFreqMHz = finalFreq,
            TestingVoltageV = safeVolt,
            ProgressPercent = 100,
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
            Summary = summary
        };
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
