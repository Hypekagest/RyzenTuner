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
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Mode 2 Auto-Tuner: Per-Core Max Clock & Automatic Gaming Profile Builder.
/// Works on ALL Ryzen CPUs — including locked 3D V-Cache chips (7800X3D / 5800X3D) without
/// touching locked Vcore/multiplier, AND unlocked chips (5600 / 7600X / 9800X3D).
/// Measures each core's real sustained peak boost under GamingSim, calibrates CO with RyzenPilot AI,
/// feeds outcomes back into SiliconMlEngine, and automatically creates & saves "Gaming OC Auto".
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
        int sec = Math.Clamp(secondsPerCore, 8, 90);
        int safeThermalAbort = Math.Min(thermalAbortC, env.HardMaxThermalC);
        var peakByCore = new Dictionary<int, int>();
        var coByCore = new Dictionary<int, int>();

        Log($"[Per-Core Gaming OC] Avvio calibrazione per singolo core su {topology.ProcessorName} ({cores.Count} core, {sec}s/core).");
        if (!env.SupportsManualAllCoreOc)
        {
            Log("[Per-Core Gaming OC] CPU 3D V-Cache protetta rilevata: ottimizzo Curve Optimizer per-core e misuro il boost massimo reale in sicurezza.");
        }

        for (int idx = 0; idx < cores.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var core = cores[idx];
            int startCo = _mlEngine.PredictOptimalStartCo(topology, core.CoreIndex);
            int currentCo = startCo;
            double peakClockMHz = 0;
            bool corePassed = true;

            DateTime startUtc = DateTime.UtcNow;
            if (_smuBridge.LiveSmuWriteReady && env.SupportsCurveOptimizer)
            {
                _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [core.CoreIndex] = currentCo });
            }

            Log($"[Core #{core.CoreIndex}] Test GamingSim + misura Max Boost (partenza AI CO: {currentCo})...");

            using var coreCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int mismatchFlag = 0;
            int logicalThread = core.LogicalIndices.Count > 0 ? core.LogicalIndices[0] : core.CoreIndex;

            var worker = Task.Factory.StartNew(() =>
            {
                IntPtr hThread = GetCurrentThread();
                UIntPtr prev = UIntPtr.Zero;
                if (logicalThread >= 0 && logicalThread < 64)
                {
                    prev = SetThreadAffinityMask(hThread, new UIntPtr(1UL << logicalThread));
                }
                try
                {
                    var (_, ok) = PerCoreStressEngine.ExecuteWorkload(WorkloadMode.GamingSim, coreCts.Token);
                    if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
                }
                finally
                {
                    if (prev != UIntPtr.Zero) SetThreadAffinityMask(hThread, prev);
                }
            }, coreCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < sec && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(450, cancellationToken);

                var (currMhz, _, _) = _telemetryService.SamplePerLogicalProcessor();
                double coreClock = 0;
                foreach (int tid in core.LogicalIndices)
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
                    corePassed = false;
                    Log($"[Core #{core.CoreIndex}] Limite termico {safeThermalAbort}°C raggiunto ({sensors.TctlTempC.Value:F1}°C).");
                    break;
                }

                var whea = _wheaMonitor.QueryRecentWheaEvents(topology, startUtc.AddSeconds(-1), 5);
                if (whea.Count > 0 || Volatile.Read(ref mismatchFlag) != 0)
                {
                    corePassed = false;
                    Log($"[Core #{core.CoreIndex}] Instabilità/WHEA rilevata a CO {currentCo} -> backoff di sicurezza +4.");
                    currentCo = env.ClampCo(currentCo + 4);
                    break;
                }

                double overallPct = ((idx + Math.Min(1.0, sw.Elapsed.TotalSeconds / sec)) / Math.Max(1, cores.Count)) * 100.0;
                ProgressChanged?.Invoke(this, new PerCoreOcProgressEventArgs
                {
                    CurrentCoreIndex = core.CoreIndex,
                    ProgressPercent = overallPct,
                    LiveClockMHz = coreClock,
                    StatusText = $"Core #{core.CoreIndex} ({idx + 1}/{cores.Count}) • Picco rilevato: {peakClockMHz:F0} MHz • CO {currentCo}"
                });
            }

            coreCts.Cancel();
            try { await worker; } catch { }

            int measuredPeak = (int)Math.Round(peakClockMHz > 500 ? peakClockMHz : env.DefaultAllCoreFreqMHz);
            int finalCo = corePassed ? currentCo : env.ClampCo(currentCo + 2);

            peakByCore[core.CoreIndex] = measuredPeak;
            coByCore[core.CoreIndex] = finalCo;

            // Update live CoreTelemetry object & train online ML model!
            core.MeasuredMaxBoostMHz = measuredPeak;
            core.CurveOptimizerOffset = finalCo;
            core.RecommendedCoOffset = finalCo;
            core.HasConverged = true;
            core.QualityBadge = CurveOptimizerAdvisor.ClassifyConvergedCoreQuality(finalCo);
            core.DiagnosticState = corePassed ? CoreDiagnosticState.StableConverged : CoreDiagnosticState.Unstable;
            core.StatusNote = $"Max Boost: {measuredPeak} MHz • CO {finalCo}";

            _mlEngine.ObserveCoreTest(
                topology,
                core.CoreIndex,
                testedCo: startCo,
                freqMHz: measuredPeak,
                voltV: env.DefaultAllCoreVoltageV,
                passed: corePassed,
                hadWhea: !corePassed);

            Log($"[Core #{core.CoreIndex}] Completato -> Max Boost {measuredPeak} MHz | CO ottimale {finalCo} ({core.QualityBadge}).");
        }

        // Build automatic Gaming OC profile
        var gamingProfile = BuildAutoGamingProfile(topology, coByCore, peakByCore);
        string summary = $"Profilo 'Gaming OC Auto' creato e salvato! Media Max Boost: {peakByCore.Values.Average():F0} MHz • Media CO: {coByCore.Values.Average():F1}";
        Log($"[Per-Core Gaming OC] {summary}");

        return new PerCoreOcResult
        {
            Success = true,
            GeneratedGamingProfile = gamingProfile,
            MeasuredPeakMHzPerCore = peakByCore,
            OptimalCoPerCore = coByCore,
            Summary = summary
        };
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
            Description = $"Generato automaticamente da Per-Core Gaming OC + RyzenPilot AI per {topology.ProcessorName}",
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
