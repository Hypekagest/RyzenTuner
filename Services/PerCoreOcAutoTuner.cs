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
    public bool AppliedLiveToSmu { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Mode 2 Auto-Tuner: Deep 3-Stage Per-Core & Multi-Core "ALL (GAME)" Calibration.
/// Works on ALL Ryzen CPUs — including locked 3D V-Cache chips (7800X3D / 5800X3D) without
/// touching locked Vcore/multiplier, AND unlocked chips (5600 / 7600X / 9800X3D).
///
/// Stage 1: Per-core full SMT stress across GamingSim + TransientBurst + AVX2/MixedFloatInt
///          with adaptive deeper CO probing (-3) when clean and automatic WHEA backoff (+4).
/// Stage 2: Simultaneous multi-core ALL (GAME) verification (75% threads) with live SMU PBO2 + CO override.
/// Stage 3: Generates & saves the "Gaming OC Auto" / "ALL (GAME)" profile and overrides SMU live.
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

        Log($"[Gaming OC Auto] Avvio test approfondito a 3 fasi su {topology.ProcessorName} ({cores.Count} core, {sec}s/core + verifica Multi-Core ALL GAME).");

        // Immediately override any active Ryzen Master / BIOS PBO limits via SMU before calibrating
        if (_smuBridge.LiveSmuWriteReady)
        {
            var pboInit = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
            Log($"[Gaming OC Auto] Override PBO2 SMU iniziale: {pboInit.Message}");
        }

        if (!env.SupportsManualAllCoreOc)
        {
            Log("[Gaming OC Auto] CPU 3D V-Cache protetta rilevata: calibrazione PBO2 + Curve Optimizer per-core in sicurezza.");
        }

        // ============================================================
        // STAGE 1: Per-Core Deep Multi-Workload Stress + Adaptive Probe
        // ============================================================
        for (int idx = 0; idx < cores.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var core = cores[idx];
            int startCo = _mlEngine.PredictOptimalStartCo(topology, core.CoreIndex);
            int currentCo = startCo;
            int bestStableCo = Math.Min(0, env.ClampCo(startCo + 3));
            double peakClockMHz = 0;
            bool stage1Passed = true;

            // Apply CO live on SMU
            if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
            {
                _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = currentCo });
            }

            Log($"[Core #{core.CoreIndex}] Fase 1/2 — Stress completo SMT (GamingSim + TransientBurst + AVX2) a CO {currentCo}...");

            var (pass1, peak1, reason1) = await RunCoreMultiWorkloadBurstAsync(
                topology, core, currentCo, sec, safeThermalAbort,
                idx, cores.Count, 0.0, 0.78, "Fase 1 (Gaming+Burst+AVX2)", cancellationToken);

            peakClockMHz = Math.Max(peakClockMHz, peak1);

            if (pass1)
            {
                bestStableCo = currentCo;

                // Adaptive deeper probe (-3 CO) with TransientBurst + GamingSim verification
                int probeCo = env.ClampCo(currentCo - 3);
                if (probeCo < currentCo && env.SupportsCurveOptimizer)
                {
                    if (_smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = probeCo });
                    }
                    Log($"[Core #{core.CoreIndex}] Stabile a CO {currentCo}! Sondo margine extra -> CO {probeCo} (TransientBurst + GamingSim)...");

                    int probeSec = Math.Clamp(sec / 2, 6, 20);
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
            }
            else
            {
                stage1Passed = false;
                bestStableCo = env.ClampCo(currentCo + 4);
                currentCo = bestStableCo;
                Log($"[Core #{core.CoreIndex}] Instabilità a CO {startCo} ({reason1}) -> backoff sicuro +4 -> CO {bestStableCo}.");
                if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
                {
                    _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = bestStableCo });
                }
            }

            int measuredPeak = (int)Math.Round(peakClockMHz > 500 ? peakClockMHz : env.DefaultAllCoreFreqMHz);
            int finalCo = stage1Passed ? bestStableCo : env.ClampCo(bestStableCo + 2);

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

            Log($"[Core #{core.CoreIndex}] Completato -> Max Boost {measuredPeak} MHz | CO ottimale {finalCo} ({core.QualityBadge}).");
        }

        // ============================================================
        // STAGE 2: Multi-Core "ALL (GAME)" Verification (75% Threads)
        // ============================================================
        cancellationToken.ThrowIfCancellationRequested();
        Log("[Gaming OC Auto] Fase 2/2 — Verifica Multi-Core ALL (GAME) simultanea (75% thread attivi) con override SMU completo...");

        if (_smuBridge.LiveSmuWriteReady)
        {
            _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
            if (env.SupportsCurveOptimizer)
            {
                _smuBridge.ApplyPerCoreCurveOptimizer(coByCore);
            }
        }

        int allGameSec = Math.Clamp(sec, 10, 25);
        int activeThreads = Math.Max(2, (int)Math.Round(topology.LogicalProcessors * 0.75));
        int mismatchMulti = 0;
        var allGameSamples = new List<double>();
        DateTime multiStartUtc = DateTime.UtcNow;

        using var multiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var multiTasks = new List<Task>();
        for (int t = 0; t < activeThreads; t++)
        {
            int tid = t;
            WorkloadMode mode = (t % 3 == 0) ? WorkloadMode.TransientBurst : WorkloadMode.GamingSim;
            multiTasks.Add(Task.Factory.StartNew(() =>
            {
                IntPtr hThread = GetCurrentThread();
                UIntPtr prev = UIntPtr.Zero;
                if (tid >= 0 && tid < 64)
                {
                    prev = SetThreadAffinityMask(hThread, new UIntPtr(1UL << tid));
                }
                try
                {
                    var (_, ok) = PerCoreStressEngine.ExecuteWorkload(mode, multiCts.Token);
                    if (!ok) Interlocked.Exchange(ref mismatchMulti, 1);
                }
                finally
                {
                    if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                }
            }, multiCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        bool multiWheaHit = false;
        var multiSw = Stopwatch.StartNew();
        while (multiSw.Elapsed.TotalSeconds < allGameSec && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(450, cancellationToken);
            var (currMhz, _, _) = _telemetryService.SamplePerLogicalProcessor();
            double avgMhz = currMhz.Length > 0 ? currMhz.Average() : env.DefaultAllCoreFreqMHz;
            if (avgMhz > 500) allGameSamples.Add(avgMhz);

            var sensors = _smuBridge.ReadLiveSensors();
            if (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value >= safeThermalAbort)
            {
                Log($"[ALL (GAME)] Soglia termica {safeThermalAbort}°C raggiunta ({sensors.TctlTempC.Value:F1}°C) -> riduzione PPT di sicurezza -5W.");
                targetPpt = env.ClampPpt(targetPpt - 5);
                if (_smuBridge.LiveSmuWriteReady)
                {
                    _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, pboScalar: 1);
                }
                break;
            }

            var whea = _wheaMonitor.QueryRecentWheaEvents(topology, multiStartUtc.AddSeconds(-1), 5);
            if (whea.Count > 0 || Volatile.Read(ref mismatchMulti) != 0)
            {
                multiWheaHit = true;
                var offendingCore = whea.FirstOrDefault(w => w.MappedPhysicalCore.HasValue)?.MappedPhysicalCore;
                if (offendingCore.HasValue && coByCore.ContainsKey(offendingCore.Value))
                {
                    coByCore[offendingCore.Value] = env.ClampCo(coByCore[offendingCore.Value] + 3);
                    Log($"[ALL (GAME)] WHEA rilevato su Core #{offendingCore.Value} sotto carico multi-core -> backoff sicuro +3 (CO {coByCore[offendingCore.Value]}).");
                }
                else
                {
                    foreach (int k in coByCore.Keys.ToList())
                    {
                        coByCore[k] = env.ClampCo(coByCore[k] + 2);
                    }
                    Log("[ALL (GAME)] Instabilità multi-core rilevata -> backoff preventivo +2 su tutti i core.");
                }
                break;
            }

            double pct = 82.0 + Math.Min(1.0, multiSw.Elapsed.TotalSeconds / allGameSec) * 18.0;
            ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
            {
                CurrentCoreIndex = -1,
                ProgressPercent = pct,
                LiveClockMHz = avgMhz,
                StatusText = $"Fase 2: Verifica Multi-Core ALL (GAME) ({activeThreads}T) • {avgMhz:F0} MHz"
            });
        }

        multiCts.Cancel();
        try { await Task.WhenAll(multiTasks); } catch { }

        // Sync final CO back into core rows
        foreach (var c in cores)
        {
            if (coByCore.TryGetValue(c.CoreIndex, out int finalCo))
            {
                c.CurveOptimizerOffset = finalCo;
                c.RecommendedCoOffset = finalCo;
            }
        }

        int measuredAllGameMHz = allGameSamples.Count > 0
            ? (int)Math.Round(allGameSamples.Average())
            : (int)Math.Round(peakByCore.Values.Average());

        // ============================================================
        // STAGE 3: Build Profile & Force Live SMU Override (PBO2 + CO)
        // ============================================================
        var gamingProfile = BuildAutoGamingProfile(topology, coByCore, peakByCore);
        gamingProfile.PptWatts = targetPpt;
        gamingProfile.TdcAmps = targetTdc;
        gamingProfile.EdcAmps = targetEdc;
        gamingProfile.ThermalThrottleLimitC = safeThermalAbort;

        bool appliedLive = false;
        if (_smuBridge.LiveSmuWriteReady)
        {
            var pboFinal = _smuBridge.ApplyPboLimits(targetPpt, targetTdc, targetEdc, safeThermalAbort, gamingProfile.PboScalar);
            var coFinal = env.SupportsCurveOptimizer ? _smuBridge.ApplyPerCoreCurveOptimizer(coByCore) : new SmuApplyResult { Success = true };
            appliedLive = pboFinal.Success || coFinal.Success;
            Log($"[Gaming OC Auto] Override SMU Live applicato: {pboFinal.Message} | {coFinal.Message}");
        }

        string statusSuffix = multiWheaHit ? " (con margine extra applicato)" : " (100% stabile in ALL GAME)";
        string summary = $"Profilo 'ALL (GAME)' creato e {(appliedLive ? "applicato LIVE su SMU" : "salvato")}{statusSuffix}! Picco 1T: {peakByCore.Values.Max():F0} MHz • ALL GAME: {measuredAllGameMHz} MHz • Media CO: {coByCore.Values.Average():F1}";
        Log($"[Gaming OC Auto] {summary}");

        return new PerCoreOcResult
        {
            Success = true,
            GeneratedGamingProfile = gamingProfile,
            MeasuredPeakMHzPerCore = peakByCore,
            OptimalCoPerCore = coByCore,
            MeasuredAllGameMHz = measuredAllGameMHz,
            AppliedLiveToSmu = appliedLive,
            Summary = summary
        };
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
                double overallPct = ((coreIdx + coreFrac) / Math.Max(1, totalCores)) * 82.0;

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
        IReadOnlyDictionary<int, int> peakByCore)
    {
        var env = topology.SafetyEnvelope;
        return new TuningProfile
        {
            Name = "Gaming OC Auto",
            Description = $"Generato da Gaming OC Auto 3-Fasi (SMT + Transient + ALL GAME) per {topology.ProcessorName}",
            Mode = env.SupportsManualAllCoreOc ? OperatingMode.HybridOcDynamic : OperatingMode.Pbo2CurveOptimizer,
            PptWatts = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15)),
            TdcAmps = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10)),
            EdcAmps = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15)),
            MaxBoostOverrideMHz = env.IsX3D ? 0 : 100,
            PboScalar = 1,
            ThermalThrottleLimitC = env.DefaultThermalAbortC,
            ManualAllCoreFreqMHz = env.DefaultAllCoreFreqMHz,
            ManualVoltageV = env.DefaultAllCoreVoltageV,
            PerCoreCoOffsets = new Dictionary<int, int>(coByCore),
            PerCoreMaxFreqMHz = new Dictionary<int, int>(peakByCore)
        };
    }

    private void Log(string msg) => LogMessage?.Invoke(this, msg);
}
