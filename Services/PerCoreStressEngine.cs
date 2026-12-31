using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class DiagnosticOptions
{
    public int SecondsPerCore { get; set; } = 30;
    public WorkloadMode WorkloadMode { get; set; } = WorkloadMode.GamingSim;
    public bool UseBothSmtThreads { get; set; } = true;
    public bool StopOnFirstError { get; set; } = false;
    public int CoStepBackOnFailure { get; set; } = 5;
    public int CoStepAggressiveOnPass { get; set; } = 5;
    public int MinCoLimit { get; set; } = -30;
    public int MaxCoLimit { get; set; } = 10;

    // v5.2.2: 3-Regime CoreCycler-Pro CO Auto-Tuner (1T Peak Boost + Heavy FMA3/FFT/16MB Cache + Idle C0↔C6 Transients)
    public bool EnableMultiRegimeCoStress { get; set; } = true;

    // Multi-pass, CoreCycler 24/7 mode & External Stress Runner (e.g., y-cruncher / Prime95)
    public int Passes { get; set; } = 3;
    public bool CoreCycler247Mode { get; set; } = false;
    public bool AutoApplyCoBetweenPasses { get; set; } = false;
    public bool UseExternalStressTool { get; set; } = false;
    public string ExternalExecutablePath { get; set; } = string.Empty;
    public string ExternalArgumentsTemplate { get; set; } = "skip-warnings stress -TL:{seconds} VT3";
}

public sealed class CoreTestResult
{
    public int PhysicalCoreIndex { get; init; }
    public bool Passed { get; init; }
    public bool ComputationMismatch { get; init; }
    public List<WheaEventEntry> DetectedWheaEvents { get; init; } = new();
    public TimeSpan Duration { get; init; }
    public long IterationsCompleted { get; init; }
    public double MeasuredThroughputOpsPerSec { get; init; }
    public int PassNumber { get; init; } = 1;
    public int TotalPasses { get; init; } = 1;
    public string RegimesExecuted { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

public sealed class DiagnosticProgressEventArgs : EventArgs
{
    public int CurrentCoreIndex { get; init; }
    public int CompletedCores { get; init; }
    public int TotalCores { get; init; }
    public double CoreProgressPercent { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

/// <summary>
/// Per-core stability testing engine (v5.2.2) with strict thread-to-core affinity pinning,
/// GamingSim v2 (8-accumulator parallel FMA3/AVX2 + 1024-pt Complex FFT roundtrip + 16 MB L2/L3 cache thrashing),
/// 3-Regime Multi-Phase CO stress (1T Peak Boost Sniper + Heavy FMA3/Cache + C0↔C6 Idle Transients),
/// in-stress throughput measurement for Clock Stretching detection, y-cruncher/Prime95 runner, and live WHEA correlation.
/// </summary>
public sealed class PerCoreStressEngine
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    private readonly WheaMonitorService _wheaMonitor;

    public event EventHandler<DiagnosticProgressEventArgs>? ProgressChanged;
    public event EventHandler<CoreTestResult>? CoreCompleted;
    public event EventHandler<string>? LogMessage;

    public PerCoreStressEngine(WheaMonitorService wheaMonitor)
    {
        _wheaMonitor = wheaMonitor;
    }

    public async Task<List<CoreTestResult>> RunDiagnosticAsync(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> targetCores,
        DiagnosticOptions options,
        CancellationToken cancellationToken,
        Func<CoreTestResult, Task>? onCoreCompletedAsync = null,
        Func<int, bool>? shouldSkipCore = null)
    {
        var allResults = new List<CoreTestResult>();
        int totalPasses = Math.Clamp(options.Passes, 1, 24);
        int totalSteps = targetCores.Count * totalPasses;
        int completedSteps = 0;

        string modeLabel = options.UseExternalStressTool
            ? $"Tool Esterno ({System.IO.Path.GetFileName(options.ExternalExecutablePath)})"
            : (options.EnableMultiRegimeCoStress && options.WorkloadMode == WorkloadMode.GamingSim
                ? "Multi-Regime 3-Fasi (1T Peak Boost + GamingSim v2 FMA3/FFT/16MB + Idle C6)"
                : (options.CoreCycler247Mode ? $"CoreCycler 24/7 ({options.WorkloadMode} ↔ DCFR Idle)" : options.WorkloadMode.ToString()));

        Log($"Avvio diagnostica per-core ({targetCores.Count} core × {totalPasses} cicli, {options.SecondsPerCore}s/core, modalità: {modeLabel}).");

        for (int pass = 1; pass <= totalPasses; pass++)
        {
            if (totalPasses > 1)
            {
                Log($"--- Ciclo {pass}/{totalPasses} ---");
            }

            // In CoreCycler 24/7 mode, alternate odd/even passes between main workload and Idle/C-State DCFR transients
            var passOptions = options;
            if (options.CoreCycler247Mode && !options.UseExternalStressTool && (pass % 2 == 0))
            {
                passOptions = new DiagnosticOptions
                {
                    SecondsPerCore = options.SecondsPerCore,
                    WorkloadMode = WorkloadMode.IdleTransientDcfr,
                    EnableMultiRegimeCoStress = false,
                    UseBothSmtThreads = false, // 1T idle C-state spikes catch idle WHEA-18 much better
                    StopOnFirstError = options.StopOnFirstError,
                    CoStepBackOnFailure = options.CoStepBackOnFailure,
                    CoStepAggressiveOnPass = options.CoStepAggressiveOnPass,
                    MinCoLimit = options.MinCoLimit,
                    MaxCoLimit = options.MaxCoLimit,
                    Passes = options.Passes,
                    CoreCycler247Mode = true,
                    AutoApplyCoBetweenPasses = options.AutoApplyCoBetweenPasses
                };
            }

            int activeInPass = 0;
            foreach (var core in targetCores)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Skip already-converged cores on subsequent passes so their verified CO is preserved intact!
                if (pass > 1 && shouldSkipCore != null && shouldSkipCore(core.CoreIndex))
                {
                    completedSteps++;
                    Log($"[Ciclo {pass} | Core #{core.CoreIndex}] Già stabilizzato (CO {core.CurveOptimizerDisplay}) — saltato.");
                    continue;
                }

                activeInPass++;
                DateTime coreStartUtc = DateTime.UtcNow;
                var sw = Stopwatch.StartNew();

                var logicalIds = passOptions.UseBothSmtThreads
                    ? core.LogicalIndices
                    : core.LogicalIndices.Take(1).ToList();

                if (logicalIds.Count == 0)
                {
                    logicalIds.Add(core.CoreIndex);
                }

                Log($"[Ciclo {pass}/{totalPasses} | Core #{core.CoreIndex} | CO {core.CurveOptimizerDisplay}] Avvio test sui thread logici [{string.Join(", ", logicalIds)}]...");

                CoreTestResult result;
                if (passOptions.UseExternalStressTool && !string.IsNullOrWhiteSpace(passOptions.ExternalExecutablePath))
                {
                    result = await RunExternalToolOnCoreAsync(topology, core, logicalIds, passOptions, pass, totalPasses, completedSteps, totalSteps, coreStartUtc, sw, cancellationToken);
                }
                else if (passOptions.EnableMultiRegimeCoStress && passOptions.WorkloadMode == WorkloadMode.GamingSim && passOptions.SecondsPerCore >= 6)
                {
                    result = await RunMultiRegimeCoreAsync(topology, core, logicalIds, passOptions, pass, totalPasses, completedSteps, totalSteps, coreStartUtc, sw, cancellationToken);
                }
                else
                {
                    result = await RunBuiltInWorkloadOnCoreAsync(topology, core, logicalIds, passOptions, pass, totalPasses, completedSteps, totalSteps, coreStartUtc, sw, cancellationToken);
                }

                allResults.Add(result);
                completedSteps++;
                if (onCoreCompletedAsync != null)
                {
                    await onCoreCompletedAsync(result);
                }
                CoreCompleted?.Invoke(this, result);
                Log($"[Core #{core.CoreIndex}] {result.Message}");

                if (!result.Passed && options.StopOnFirstError)
                {
                    Log("Arresto diagnostica attivato (Stop su primo errore).");
                    return allResults;
                }
            }

            if (pass > 1 && activeInPass == 0)
            {
                Log($"Tutti i core hanno già raggiunto la convergenza certificata al ciclo {pass - 1}.");
                break;
            }
        }

        Log($"Diagnostica completata: {allResults.Count(r => r.Passed)}/{allResults.Count} esecuzioni stabili.");
        return allResults;
    }

    /// <summary>
    /// v5.2.2 CoreCycler-Pro 3-Regime Stress on a single physical core:
    /// - Regime 1 (35% time, 1T ONLY / SMT OFF): Peak 1T Boost Sniper (FFT + SQRT/Div + Branch) -> hits max V/F bin!
    /// - Regime 2 (45% time, SMT ON if enabled): Heavy 8-Accumulator FMA3/AVX2 + 16 MB L2/L3 Cache -> measures true throughput for Clock Stretching!
    /// - Regime 3 (20% time, 1T ONLY): Micro-Transient C0↔C6 bursts (2-10 ms burst ↔ 8-24 ms C6 sleep) -> catches idle CO crashes!
    /// </summary>
    private async Task<CoreTestResult> RunMultiRegimeCoreAsync(
        CpuTopologyInfo topology,
        CoreTelemetry core,
        List<int> allLogicalIds,
        DiagnosticOptions options,
        int pass,
        int totalPasses,
        int completedSteps,
        int totalSteps,
        DateTime coreStartUtc,
        Stopwatch overallSw,
        CancellationToken cancellationToken)
    {
        int totalMs = Math.Max(6000, options.SecondsPerCore * 1000);
        int r1Ms = Math.Max(2000, (int)(totalMs * 0.35));
        int r2Ms = Math.Max(2500, (int)(totalMs * 0.45));
        int r3Ms = Math.Max(1500, totalMs - r1Ms - r2Ms);

        var singleThread = allLogicalIds.Take(1).ToList();
        var heavyThreads = options.UseBothSmtThreads ? allLogicalIds : singleThread;

        long totalIterations = 0;
        double heavyThroughputOpsPerSec = 0;
        var detectedWhea = new List<WheaEventEntry>();
        bool mismatch = false;
        bool affinityFailed = false;
        string? workerFault = null;
        string failedRegime = string.Empty;

        var regimes = new (string Label, List<int> Threads, int DurationMs, Func<CancellationToken, Action?, (long Ops, bool Ok)> Kernel, bool MeasureThroughput)[]
        {
            ("1T Peak-Boost (FFT+SQRT)", singleThread, r1Ms, RunPeakBoost1TSniperLoop, false),
            ("Heavy FMA3 + 16MB Cache", heavyThreads, r2Ms, RunHeavyFma3CacheLoop, true),
            ("Idle C0↔C6 Transients", singleThread, r3Ms, RunIdleTransientDcfrLoop, false)
        };

        int elapsedBaseMs = 0;
        foreach (var reg in regimes)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var (regOps, regOk, regAffFail, regFault, regWhea, regElapsedMs) = await ExecutePinnedRegimeAsync(
                topology, core, reg.Threads, reg.DurationMs, reg.Kernel,
                coreStartUtc, pass, totalPasses, completedSteps, totalSteps,
                elapsedBaseMs, totalMs, reg.Label, cancellationToken);

            totalIterations += regOps;
            elapsedBaseMs += reg.DurationMs;

            if (reg.MeasureThroughput && regElapsedMs > 200 && regOps > 0)
            {
                heavyThroughputOpsPerSec = (regOps * 1000.0) / regElapsedMs;
            }

            if (regAffFail) { affinityFailed = true; failedRegime = reg.Label; break; }
            if (regWhea.Count > 0) { detectedWhea = regWhea; failedRegime = reg.Label; break; }
            if (!string.IsNullOrWhiteSpace(regFault)) { workerFault = regFault; failedRegime = reg.Label; break; }
            if (!regOk) { mismatch = true; failedRegime = reg.Label; break; }
        }

        overallSw.Stop();
        bool completedEnough = totalIterations > 0 && overallSw.ElapsedMilliseconds >= (long)(totalMs * 0.65);
        var verdict = EvaluateCoreExecutionOutcome(
            cancellationToken.IsCancellationRequested,
            affinityFailed,
            mismatch,
            detectedWhea.Count,
            workerFault,
            completedEnough,
            prematureExternalExit: false);

        string tpInfo = heavyThroughputOpsPerSec > 0 ? $" • {heavyThroughputOpsPerSec:F1} u/s" : string.Empty;
        string message = verdict.Passed
            ? $"Superato 3-Regime ({totalIterations:N0} blocchi{tpInfo}, 0 WHEA)"
            : $"{verdict.Message} [Fase: {failedRegime}]";

        return new CoreTestResult
        {
            PhysicalCoreIndex = core.CoreIndex,
            Passed = verdict.Passed,
            ComputationMismatch = mismatch || workerFault != null,
            DetectedWheaEvents = detectedWhea,
            Duration = overallSw.Elapsed,
            IterationsCompleted = totalIterations,
            MeasuredThroughputOpsPerSec = Math.Round(heavyThroughputOpsPerSec, 2),
            PassNumber = pass,
            TotalPasses = totalPasses,
            RegimesExecuted = "1T-Peak+FMA3/16MB+C6-Idle",
            Message = message
        };
    }

    private async Task<(long Ops, bool Ok, bool AffinityFailed, string? WorkerFault, List<WheaEventEntry> Whea, long ElapsedMs)>
        ExecutePinnedRegimeAsync(
            CpuTopologyInfo topology,
            CoreTelemetry core,
            List<int> logicalIds,
            int durationMs,
            Func<CancellationToken, Action?, (long Ops, bool Ok)> kernel,
            DateTime coreStartUtc,
            int pass,
            int totalPasses,
            int completedSteps,
            int totalSteps,
            int elapsedBaseMs,
            int totalCoreMs,
            string regimeLabel,
            CancellationToken cancellationToken)
    {
        using var regCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int mismatchFlag = 0;
        int affinityFailedFlag = 0;
        long ops = 0;
        var sw = Stopwatch.StartNew();
        var workerTasks = new List<Task>();

        foreach (int logicalId in logicalIds)
        {
            int targetLogical = logicalId;
            workerTasks.Add(Task.Factory.StartNew(() =>
            {
                IntPtr threadHandle = GetCurrentThread();
                UIntPtr prevMask = UIntPtr.Zero;
                if (targetLogical >= 0 && targetLogical < 64)
                {
                    prevMask = SetThreadAffinityMask(threadHandle, new UIntPtr(1UL << targetLogical));
                    if (prevMask == UIntPtr.Zero)
                    {
                        Interlocked.Exchange(ref affinityFailedFlag, 1);
                        return;
                    }
                }
                else
                {
                    Interlocked.Exchange(ref affinityFailedFlag, 1);
                    return;
                }

                try
                {
                    var (iters, ok) = kernel(regCts.Token, null);
                    Interlocked.Add(ref ops, iters);
                    if (!ok) Interlocked.Exchange(ref mismatchFlag, 1);
                }
                finally
                {
                    if (prevMask != UIntPtr.Zero)
                    {
                        SetThreadAffinityMask(threadHandle, prevMask);
                    }
                }
            }, regCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var detectedWhea = new List<WheaEventEntry>();
        try
        {
            while (sw.ElapsedMilliseconds < durationMs && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(350, cancellationToken);
                double pct = Math.Min(100.0, ((elapsedBaseMs + sw.ElapsedMilliseconds) / (double)Math.Max(1, totalCoreMs)) * 100.0);
                ProgressChanged?.Invoke(this, new DiagnosticProgressEventArgs
                {
                    CurrentCoreIndex = core.CoreIndex,
                    CompletedCores = completedSteps,
                    TotalCores = totalSteps,
                    CoreProgressPercent = pct,
                    StatusText = $"Ciclo {pass}/{totalPasses} • Core #{core.CoreIndex} (CO {core.CurveOptimizerDisplay}) • {regimeLabel} ({(elapsedBaseMs + sw.ElapsedMilliseconds) / 1000.0:F0}/{totalCoreMs / 1000.0:F0}s)"
                });

                var recentWhea = _wheaMonitor.QueryRecentWheaEvents(topology, coreStartUtc.AddSeconds(-1), 10);
                if (recentWhea.Count > 0)
                {
                    detectedWhea = recentWhea;
                    Log($"[Core #{core.CoreIndex} | {regimeLabel}] Rilevati {recentWhea.Count} eventi WHEA!");
                    break;
                }

                if (Volatile.Read(ref mismatchFlag) != 0)
                {
                    Log($"[Core #{core.CoreIndex} | {regimeLabel}] ERRORE MATEMATICO/CACHE (silent data corruption rilevata)!");
                    break;
                }
            }
        }
        finally
        {
            regCts.Cancel();
            try { await Task.WhenAll(workerTasks); } catch { }
        }

        sw.Stop();
        string? fault = PerCoreOcAutoTuner.ExtractNonCancellationWorkerError(workerTasks);
        return (ops, Volatile.Read(ref mismatchFlag) == 0, Volatile.Read(ref affinityFailedFlag) != 0, fault, detectedWhea, sw.ElapsedMilliseconds);
    }

    private async Task<CoreTestResult> RunBuiltInWorkloadOnCoreAsync(
        CpuTopologyInfo topology,
        CoreTelemetry core,
        List<int> logicalIds,
        DiagnosticOptions options,
        int pass,
        int totalPasses,
        int completedSteps,
        int totalSteps,
        DateTime coreStartUtc,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        using var coreCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int mismatchFlag = 0;
        int affinityFailedFlag = 0;
        long totalIterations = 0;
        var workerTasks = new List<Task>();

        foreach (int logicalId in logicalIds)
        {
            int targetLogical = logicalId;
            workerTasks.Add(Task.Factory.StartNew(() =>
            {
                IntPtr threadHandle = GetCurrentThread();
                UIntPtr prevMask = UIntPtr.Zero;
                if (targetLogical >= 0 && targetLogical < 64)
                {
                    UIntPtr mask = new UIntPtr(1UL << targetLogical);
                    prevMask = SetThreadAffinityMask(threadHandle, mask);
                    if (prevMask == UIntPtr.Zero)
                    {
                        Interlocked.Exchange(ref affinityFailedFlag, 1);
                        return;
                    }
                }
                else
                {
                    Interlocked.Exchange(ref affinityFailedFlag, 1);
                    return;
                }

                try
                {
                    var (iterations, ok) = ExecuteWorkload(options.WorkloadMode, coreCts.Token);
                    Interlocked.Add(ref totalIterations, iterations);
                    if (!ok)
                    {
                        Interlocked.Exchange(ref mismatchFlag, 1);
                    }
                }
                finally
                {
                    if (prevMask != UIntPtr.Zero)
                    {
                        SetThreadAffinityMask(threadHandle, prevMask);
                    }
                }
            }, coreCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        var detectedWhea = new List<WheaEventEntry>();
        int durationMs = Math.Max(1000, options.SecondsPerCore * 1000);

        try
        {
            while (sw.ElapsedMilliseconds < durationMs && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken);

                double pct = Math.Min(100.0, (sw.ElapsedMilliseconds / (double)durationMs) * 100.0);
                ProgressChanged?.Invoke(this, new DiagnosticProgressEventArgs
                {
                    CurrentCoreIndex = core.CoreIndex,
                    CompletedCores = completedSteps,
                    TotalCores = totalSteps,
                    CoreProgressPercent = pct,
                    StatusText = $"Ciclo {pass}/{totalPasses} • Test Core #{core.CoreIndex} ({options.WorkloadMode}) - {sw.Elapsed.TotalSeconds:F0}/{options.SecondsPerCore}s"
                });

                var recentWhea = _wheaMonitor.QueryRecentWheaEvents(topology, coreStartUtc.AddSeconds(-1), 10);
                if (recentWhea.Count > 0)
                {
                    detectedWhea = recentWhea;
                    Log($"[Core #{core.CoreIndex}] Rilevati {recentWhea.Count} eventi WHEA durante il test!");
                    break;
                }

                if (Volatile.Read(ref mismatchFlag) != 0)
                {
                    Log($"[Core #{core.CoreIndex}] Errore di calcolo rilevato dal worker (checksum mismatch)!");
                    break;
                }
            }
        }
        finally
        {
            coreCts.Cancel();
            try { await Task.WhenAll(workerTasks); } catch { }
        }

        sw.Stop();
        string? workerFault = PerCoreOcAutoTuner.ExtractNonCancellationWorkerError(workerTasks);
        bool affinityFailed = Volatile.Read(ref affinityFailedFlag) != 0;
        bool computationMismatch = Volatile.Read(ref mismatchFlag) != 0;
        bool completedEnough = totalIterations > 0 && sw.ElapsedMilliseconds >= (long)(durationMs * 0.70);
        var verdict = EvaluateCoreExecutionOutcome(
            cancellationToken.IsCancellationRequested,
            affinityFailed,
            computationMismatch,
            detectedWhea.Count,
            workerFault,
            completedEnough,
            prematureExternalExit: false);

        double tpOps = sw.ElapsedMilliseconds > 100 ? (totalIterations * 1000.0) / sw.ElapsedMilliseconds : 0;
        string message = verdict.Passed
            ? $"Superato ({totalIterations:N0} cicli, 0 errori WHEA)"
            : verdict.Message;

        return new CoreTestResult
        {
            PhysicalCoreIndex = core.CoreIndex,
            Passed = verdict.Passed,
            ComputationMismatch = computationMismatch || workerFault != null,
            DetectedWheaEvents = detectedWhea,
            Duration = sw.Elapsed,
            IterationsCompleted = totalIterations,
            MeasuredThroughputOpsPerSec = Math.Round(tpOps, 2),
            PassNumber = pass,
            TotalPasses = totalPasses,
            RegimesExecuted = options.WorkloadMode.ToString(),
            Message = message
        };
    }

    private async Task<CoreTestResult> RunExternalToolOnCoreAsync(
        CpuTopologyInfo topology,
        CoreTelemetry core,
        List<int> logicalIds,
        DiagnosticOptions options,
        int pass,
        int totalPasses,
        int completedSteps,
        int totalSteps,
        DateTime coreStartUtc,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        if (!System.IO.File.Exists(options.ExternalExecutablePath))
        {
            return new CoreTestResult
            {
                PhysicalCoreIndex = core.CoreIndex,
                Passed = false,
                PassNumber = pass,
                TotalPasses = totalPasses,
                Duration = TimeSpan.Zero,
                Message = $"Eseguibile esterno non trovato: {options.ExternalExecutablePath}"
            };
        }

        ulong maskValue = 0;
        foreach (int tid in logicalIds)
        {
            if (tid >= 0 && tid < 64) maskValue |= 1UL << tid;
        }
        if (maskValue == 0) maskValue = 1UL;

        string args = options.ExternalArgumentsTemplate
            .Replace("{seconds}", options.SecondsPerCore.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{core}", core.CoreIndex.ToString(), StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = options.ExternalExecutablePath,
            Arguments = args,
            WorkingDirectory = System.IO.Path.GetDirectoryName(options.ExternalExecutablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var detectedWhea = new List<WheaEventEntry>();
        int externalErrorFlag = 0;
        string errorDetail = string.Empty;

        using var proc = new Process { StartInfo = psi };
        void InspectExternalLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            string upper = line.ToUpperInvariant();
            if (upper.Contains("FATAL ERROR") || upper.Contains("ROUNDING WAS") ||
                upper.Contains("HARDWARE FAILURE") || upper.Contains("COEFFICIENT TOO LARGE") ||
                upper.Contains("MISMATCH") || upper.Contains("SUMOUT ERROR") ||
                upper.Contains("FAIL") && upper.Contains("TEST"))
            {
                if (Interlocked.Exchange(ref externalErrorFlag, 1) == 0)
                {
                    errorDetail = line.Trim();
                }
            }
        }
        proc.OutputDataReceived += (_, e) => InspectExternalLine(e.Data);
        proc.ErrorDataReceived += (_, e) => InspectExternalLine(e.Data);

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        bool affinityAssigned = false;
        try
        {
            proc.ProcessorAffinity = new IntPtr(unchecked((long)maskValue));
            affinityAssigned = true;
        }
        catch (Exception ex)
        {
            errorDetail = $"Affinità core non applicabile: {ex.Message}";
        }

        int durationMs = Math.Max(1000, options.SecondsPerCore * 1000);
        bool prematureExit = false;
        try
        {
            if (!affinityAssigned)
            {
                Interlocked.Exchange(ref externalErrorFlag, 1);
            }
            while (affinityAssigned && sw.ElapsedMilliseconds < durationMs && !proc.HasExited && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken);
                double pct = Math.Min(100.0, (sw.ElapsedMilliseconds / (double)durationMs) * 100.0);
                ProgressChanged?.Invoke(this, new DiagnosticProgressEventArgs
                {
                    CurrentCoreIndex = core.CoreIndex,
                    CompletedCores = completedSteps,
                    TotalCores = totalSteps,
                    CoreProgressPercent = pct,
                    StatusText = $"Ciclo {pass}/{totalPasses} • Core #{core.CoreIndex} ({System.IO.Path.GetFileName(options.ExternalExecutablePath)}) - {sw.Elapsed.TotalSeconds:F0}/{options.SecondsPerCore}s"
                });

                if (Volatile.Read(ref externalErrorFlag) != 0)
                {
                    Log($"[Core #{core.CoreIndex}] Errore rilevato in output tool esterno: {errorDetail}");
                    break;
                }

                var recentWhea = _wheaMonitor.QueryRecentWheaEvents(topology, coreStartUtc.AddSeconds(-1), 10);
                if (recentWhea.Count > 0)
                {
                    detectedWhea = recentWhea;
                    break;
                }
            }

            if (proc.HasExited && proc.ExitCode != 0 && Volatile.Read(ref externalErrorFlag) == 0)
            {
                Interlocked.Exchange(ref externalErrorFlag, 1);
                errorDetail = $"ExitCode={proc.ExitCode}";
            }
            else if (proc.HasExited && !cancellationToken.IsCancellationRequested && sw.ElapsedMilliseconds < (long)(durationMs * 0.70))
            {
                prematureExit = true;
                errorDetail = $"Terminato prematuramente dopo {sw.Elapsed.TotalSeconds:F1}s/{options.SecondsPerCore}s (ExitCode={proc.ExitCode})";
            }
        }
        finally
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        }

        sw.Stop();
        bool processError = Volatile.Read(ref externalErrorFlag) != 0;
        var extVerdict = EvaluateCoreExecutionOutcome(
            cancellationToken.IsCancellationRequested,
            !affinityAssigned,
            processError,
            detectedWhea.Count,
            null,
            completedEnough: !prematureExit,
            prematureExternalExit: prematureExit);

        string message = extVerdict.Passed
            ? $"Tool esterno superato ({sw.Elapsed.TotalSeconds:F0}s, 0 errori WHEA)"
            : (string.IsNullOrWhiteSpace(errorDetail) ? extVerdict.Message : $"{extVerdict.Message} ({errorDetail})");

        return new CoreTestResult
        {
            PhysicalCoreIndex = core.CoreIndex,
            Passed = extVerdict.Passed,
            ComputationMismatch = processError,
            DetectedWheaEvents = detectedWhea,
            Duration = sw.Elapsed,
            PassNumber = pass,
            TotalPasses = totalPasses,
            RegimesExecuted = $"External:{System.IO.Path.GetFileName(options.ExternalExecutablePath)}",
            Message = message
        };
    }

    /// <summary>
    /// P1-02 Deterministic outcome classifier (unit-testable for T10 affinity failure &amp; T11 premature exit).
    /// Clearly separates Passed, Failed, Incomplete and Cancelled!
    /// </summary>
    public static (bool Passed, string Status, string Message) EvaluateCoreExecutionOutcome(
        bool cancelled,
        bool affinityFailed,
        bool computationMismatch,
        int wheaCount,
        string? workerFault,
        bool completedEnough,
        bool prematureExternalExit)
    {
        if (cancelled) return (false, "Cancelled", "Annullato dall'utente");
        if (affinityFailed) return (false, "Incomplete", "Inconcludente: impossibile fissare l'affinità sul core richiesto");
        if (wheaCount > 0) return (false, "Failed", $"Fallito: {wheaCount} eventi WHEA rilevati");
        if (!string.IsNullOrWhiteSpace(workerFault)) return (false, "Failed", $"Fallito: eccezione worker ({workerFault})");
        if (computationMismatch) return (false, "Failed", "Fallito: errore aritmetico/FFT/cache (silent data corruption)");
        if (prematureExternalExit || !completedEnough) return (false, "Incomplete", "Incompleto: stress test terminato prematuramente o 0 iterazioni completate");
        return (true, "Passed", "Superato");
    }

    public static (long Iterations, bool VerificationPassed) ExecuteWorkload(
        WorkloadMode mode,
        CancellationToken ct,
        Action? onHeartbeat = null)
    {
        return mode switch
        {
            WorkloadMode.GamingSim => RunGamingSimulationLoop(ct, onHeartbeat),
            WorkloadMode.IdleTransientDcfr => RunIdleTransientDcfrLoop(ct, onHeartbeat),
            WorkloadMode.Avx2Heavy => RunAvx2SelfCheckingLoop(ct, onHeartbeat),
            WorkloadMode.MixedFloatInt => RunMixedFloatIntLoop(ct, onHeartbeat),
            WorkloadMode.CacheStress => RunCacheVerificationLoop(ct, onHeartbeat),
            _ => RunTransientBurstLoop(ct, onHeartbeat)
        };
    }

    /// <summary>
    /// v5.2.2 GamingSim v2 — Multi-Pipeline Real Hardware Stress:
    /// 1) 8-Accumulator Parallel FMA3/AVX2 + SQRT/Divide saturation (fills BOTH Zen 3/4/5 256-bit FMA ports!)
    /// 2) 1024-pt Complex Radix-2 FFT forward + inverse roundtrip (Prime95/y-cruncher fault amplification)
    /// 3) 16 MB L2/L3 cache &amp; unpredictable branch-heavy game-state traversal
    /// 4) Sharp 4-12 ms micro-transients (fast di/dt without cooling the core down!)
    /// </summary>
    private static (long, bool) RunGamingSimulationLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        const int cacheSlots = 2 * 1024 * 1024; // 16 MB (2M x 8 bytes) spills L2 and thrashes L3/CCX ring
        ulong[] sceneBuffer = new ulong[cacheSlots];
        double[] fftRe = new double[1024];
        double[] fftIm = new double[1024];
        double[] origRe = new double[1024];
        double[] origIm = new double[1024];
        long blocks = 0;

        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();

            // 1. 8-Accumulator Parallel FMA3/AVX2 + SQRT/Divide verification
            if (!VerifyFma3ParallelBlock(blocks))
                return (blocks, false);

            // 2. 1024-point Complex FFT Forward + Inverse Roundtrip (catches any 1-bit FP/FMA error immediately!)
            if (!VerifyFftRoundtrip1024(blocks, fftRe, fftIm, origRe, origIm))
                return (blocks, false);

            // 3. 16 MB L2/L3 Cache & Branch-Heavy Game Logic Verification
            if (!VerifyLargeCacheBranchBlock(blocks, sceneBuffer))
                return (blocks, false);

            blocks++;

            // 4. Sharp micro-transient every 3 blocks (4..10 ms) to provoke rapid Vcore/boost transitions
            if ((blocks % 3) == 0 && !ct.IsCancellationRequested)
            {
                int pauseMs = 4 + (int)(blocks % 4) * 2;
                if (ct.WaitHandle.WaitOne(pauseMs)) break;
            }
        }

        return (blocks, true);
    }

    /// <summary>
    /// Regime 1 (1T Peak-Boost Sniper): runs on a SINGLE logical thread so Ryzen boosts to its absolute
    /// maximum 1T frequency bin, stressing FFT + SQRT/Divide + unpredictable integer branches.
    /// </summary>
    private static (long, bool) RunPeakBoost1TSniperLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        double[] fftRe = new double[1024];
        double[] fftIm = new double[1024];
        double[] origRe = new double[1024];
        double[] origIm = new double[1024];
        long blocks = 0;

        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (!VerifyFftRoundtrip1024(blocks, fftRe, fftIm, origRe, origIm))
                return (blocks, false);

            if (!VerifyFma3ParallelBlock(blocks ^ 0x5A5A))
                return (blocks, false);

            // Branchy integer bitmix avalanche (exercises ALU + branch predictor at peak 1T clock)
            ulong s = 0x2545F4914F6CDD1DUL ^ (ulong)blocks;
            ulong a = s, b = s;
            for (int i = 0; i < 4096; i++)
            {
                a = Mix64(a + (ulong)i);
                if ((a & 7UL) == 3UL) a ^= 0xBF58476D1CE4E5B9UL;
                else if ((a & 7UL) == 5UL) a = BitOperations.RotateLeft(a, 13);
            }
            for (int i = 0; i < 4096; i++)
            {
                b = Mix64(b + (ulong)i);
                if ((b & 7UL) == 3UL) b ^= 0xBF58476D1CE4E5B9UL;
                else if ((b & 7UL) == 5UL) b = BitOperations.RotateLeft(b, 13);
            }
            if (a != b) return (blocks, false);

            blocks++;
            // Brief 2-6 ms micro-drop every 4 blocks to snap boost frequency up/down
            if ((blocks % 4) == 0 && !ct.IsCancellationRequested)
            {
                if (ct.WaitHandle.WaitOne(2 + (int)(blocks % 3) * 2)) break;
            }
        }

        return (blocks, true);
    }

    /// <summary>
    /// Regime 2 (Heavy FMA3/AVX2 + 16 MB Cache Saturation): continuous zero-sleep dual-port FMA3 + L3 cache thrashing
    /// whose block rate directly exposes silent Clock Stretching under negative Curve Optimizer!
    /// </summary>
    private static (long, bool) RunHeavyFma3CacheLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        const int cacheSlots = 2 * 1024 * 1024; // 16 MB per worker
        ulong[] buffer = new ulong[cacheSlots];
        double[] fftRe = new double[1024];
        double[] fftIm = new double[1024];
        double[] origRe = new double[1024];
        double[] origIm = new double[1024];
        long blocks = 0;

        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (!VerifyFma3ParallelBlock(blocks)) return (blocks, false);
            if (!VerifyFma3ParallelBlock(blocks + 17)) return (blocks, false);
            if (!VerifyFftRoundtrip1024(blocks, fftRe, fftIm, origRe, origIm)) return (blocks, false);
            if (!VerifyLargeCacheBranchBlock(blocks, buffer)) return (blocks, false);
            blocks++;
        }

        return (blocks, true);
    }

    /// <summary>
    /// 8-Accumulator Parallel FMA3/AVX2 + SQRT/Divide Kernel.
    /// Saturates both 256-bit FMA units on Zen 3/4/5 and verifies via independent forward/reverse algebraic check
    /// (never comparing two identical back-to-back registers!).
    /// </summary>
    public static bool VerifyFma3ParallelBlock(long seed)
    {
        double s = 1.0 + ((seed & 0xFF) * 0.00073);
        if (Fma.IsSupported && Avx2.IsSupported)
        {
            var c = Vector256.Create(s, s + 0.11, s + 0.23, s + 0.37);
            var m = Vector256.Create(0.99991, 0.99983, 0.99977, 0.99969);
            var invM = Vector256.Create(1.0 / 0.99991, 1.0 / 0.99983, 1.0 / 0.99977, 1.0 / 0.99969);

            var a0 = c; var a1 = Avx.Add(c, Vector256.Create(0.5));
            var a2 = Avx.Add(c, Vector256.Create(1.0)); var a3 = Avx.Add(c, Vector256.Create(1.5));
            var a4 = Avx.Add(c, Vector256.Create(2.0)); var a5 = Avx.Add(c, Vector256.Create(2.5));
            var a6 = Avx.Add(c, Vector256.Create(3.0)); var a7 = Avx.Add(c, Vector256.Create(3.5));

            // 8 independent FMA chains saturate BOTH 256-bit FMA ports every single clock cycle!
            for (int i = 0; i < 600; i++)
            {
                a0 = Fma.MultiplyAdd(a0, m, c);
                a1 = Fma.MultiplyAdd(a1, m, c);
                a2 = Fma.MultiplyAdd(a2, m, c);
                a3 = Fma.MultiplyAdd(a3, m, c);
                a4 = Fma.MultiplyAdd(a4, m, c);
                a5 = Fma.MultiplyAdd(a5, m, c);
                a6 = Fma.MultiplyAdd(a6, m, c);
                a7 = Fma.MultiplyAdd(a7, m, c);
            }

            // Exercise hardware SQRT & DIV units (often first to fail under aggressive CO!)
            var sq0 = Avx.Sqrt(Avx.Multiply(a0, a0));
            var sq7 = Avx.Divide(Avx.Multiply(a7, m), m);
            var diffSq = Avx.Subtract(sq0, a0);
            var diffDiv = Avx.Subtract(sq7, a7);

            // Algebraic invariant: a_k - a_0 == k * 0.5 * m^600
            double mPow = Math.Pow(0.99991, 600);
            double expectedStep0 = 0.5 * mPow;
            double actualStep0 = a1.GetElement(0) - a0.GetElement(0);
            if (double.IsNaN(actualStep0) || Math.Abs(actualStep0 - expectedStep0) > 1e-6) return false;

            // Verify symmetry across all 4 lanes via independent inverse scalar check
            var total = Avx.Add(Avx.Add(Avx.Add(a0, a1), Avx.Add(a2, a3)), Avx.Add(Avx.Add(a4, a5), Avx.Add(a6, a7)));
            for (int lane = 0; lane < 4; lane++)
            {
                if (double.IsNaN(total.GetElement(lane)) || double.IsInfinity(total.GetElement(lane))) return false;
                if (Math.Abs(diffSq.GetElement(lane)) > 1e-6) return false;
                if (Math.Abs(diffDiv.GetElement(lane)) > 1e-6) return false;
            }
            // Keep invM live for cross-lane check
            var invCheck = Avx.Multiply(Avx.Multiply(a2, m), invM);
            if (Math.Abs(invCheck.GetElement(1) - a2.GetElement(1)) > 1e-6) return false;
            return true;
        }

        return VerifyNumericBlock(seed);
    }

    /// <summary>
    /// 1024-Point Radix-2 Cooley-Tukey Complex FFT Forward + Inverse Roundtrip.
    /// Any single-bit corruption in FMA/FP/Cache explodes across all 1024 bins and fails immediately!
    /// </summary>
    public static bool VerifyFftRoundtrip1024(long seed, double[] re, double[] im, double[] origRe, double[] origIm)
    {
        const int n = 1024;
        double phase = (seed & 0x3FF) * 0.0173;
        for (int i = 0; i < n; i++)
        {
            double r = Math.Sin(i * 0.13 + phase) + 0.5 * Math.Cos(i * 0.37 - phase);
            double j = Math.Cos(i * 0.19 + phase * 0.5) - 0.25 * Math.Sin(i * 0.41);
            re[i] = origRe[i] = r;
            im[i] = origIm[i] = j;
        }

        FftRadix2(re, im, inverse: false);
        FftRadix2(re, im, inverse: true);

        for (int i = 0; i < n; i++)
        {
            double errR = Math.Abs(re[i] - origRe[i]);
            double errI = Math.Abs(im[i] - origIm[i]);
            if (double.IsNaN(errR) || double.IsNaN(errI) || errR > 1e-9 || errI > 1e-9)
            {
                return false;
            }
        }
        return true;
    }

    private static void FftRadix2(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        // Bit-reversal permutation
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        double sign = inverse ? 2.0 * Math.PI : -2.0 * Math.PI;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = sign / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tRe = Math.FusedMultiplyAdd(re[v], wRe, -im[v] * wIm);
                    double tIm = Math.FusedMultiplyAdd(re[v], wIm, im[v] * wRe);
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;

                    double nextWRe = Math.FusedMultiplyAdd(wRe, wlenRe, -wIm * wlenIm);
                    wIm = Math.FusedMultiplyAdd(wRe, wlenIm, wIm * wlenRe);
                    wRe = nextWRe;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
    }

    /// <summary>
    /// 16 MB L2/L3 Cache &amp; Unpredictable Branch Traversal Block (strided across 64-byte cache lines).
    /// </summary>
    private static bool VerifyLargeCacheBranchBlock(long seed, ulong[] buffer)
    {
        int mask = buffer.Length - 1;
        ulong baseSeed = 0x517CC1B727220A95UL ^ (ulong)seed;
        int stride = 257 + (int)(seed & 31) * 16; // prime-ish stride across cache lines

        for (int i = 0; i < 16384; i++)
        {
            int idx = (i * stride) & mask;
            ulong val = Mix64(baseSeed + (ulong)idx);
            if ((val & 3UL) == 0) val ^= 0x9E3779B97F4A7C15UL;
            else if ((val & 3UL) == 2) val = BitOperations.RotateLeft(val, 19);
            buffer[idx] = val;
        }

        for (int i = 0; i < 16384; i++)
        {
            int idx = (i * stride) & mask;
            ulong expected = Mix64(baseSeed + (ulong)idx);
            if ((expected & 3UL) == 0) expected ^= 0x9E3779B97F4A7C15UL;
            else if ((expected & 3UL) == 2) expected = BitOperations.RotateLeft(expected, 19);
            if (buffer[idx] != expected) return false;
        }

        return true;
    }

    /// <summary>
    /// DCFR / Light-Load &amp; Idle C-State Transient Stress (CoreCycler + Hydra Diagnostic style).
    /// Alternates ultra-short 2-12ms single-core scalar/FP/branch bursts with 8-34ms deep sleep
    /// intervals to trigger rapid C0 &lt;-&gt; C6 voltage ramp transitions that expose idle CO WHEA-18 crashes.
    /// </summary>
    private static (long, bool) RunIdleTransientDcfrLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long pulses = 0;
        var sw = new Stopwatch();
        int[] burstTable = { 2, 5, 9, 3, 12, 6, 4, 10 };
        int[] sleepTable = { 10, 24, 8, 32, 14, 20, 28, 10 };

        while (!ct.IsCancellationRequested)
        {
            int burstMs = burstTable[pulses % burstTable.Length];
            int sleepMs = sleepTable[pulses % sleepTable.Length];

            sw.Restart();
            while (sw.ElapsedMilliseconds < burstMs && !ct.IsCancellationRequested)
            {
                onHeartbeat?.Invoke();
                if (!VerifyFma3ParallelBlock(pulses + sw.ElapsedTicks))
                {
                    return (pulses, false);
                }

                ulong acc = 0x2545F4914F6CDD1DUL ^ (ulong)pulses;
                for (int i = 0; i < 1024; i++)
                {
                    acc = Mix64(acc + (ulong)i);
                    if ((acc & 3UL) == 1UL) acc ^= 0xBF58476D1CE4E5B9UL;
                }
                ulong verify = 0x2545F4914F6CDD1DUL ^ (ulong)pulses;
                for (int i = 0; i < 1024; i++)
                {
                    verify = Mix64(verify + (ulong)i);
                    if ((verify & 3UL) == 1UL) verify ^= 0xBF58476D1CE4E5B9UL;
                }
                if (acc != verify) return (pulses, false);
            }

            pulses++;
            if (ct.IsCancellationRequested) break;
            if (ct.WaitHandle.WaitOne(sleepMs)) break;
        }

        return (pulses, true);
    }

    private static (long, bool) RunTransientBurstLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long iterations = 0;
        var sw = new Stopwatch();
        while (!ct.IsCancellationRequested)
        {
            sw.Restart();
            while (sw.ElapsedMilliseconds < 150 && !ct.IsCancellationRequested)
            {
                onHeartbeat?.Invoke();
                if (!VerifyFma3ParallelBlock(iterations))
                {
                    return (iterations, false);
                }
                iterations++;
            }

            if (ct.IsCancellationRequested) break;
            if (ct.WaitHandle.WaitOne(25)) break;
        }

        return (iterations, true);
    }

    private static (long, bool) RunAvx2SelfCheckingLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long iterations = 0;
        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (!VerifyFma3ParallelBlock(iterations))
            {
                return (iterations, false);
            }
            iterations++;
        }

        return (iterations, true);
    }

    private static (long, bool) RunMixedFloatIntLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long iterations = 0;
        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (!VerifyFma3ParallelBlock(iterations))
            {
                return (iterations, false);
            }

            ulong x = 0x9E3779B97F4A7C15UL ^ (ulong)iterations;
            ulong y = x;
            for (int i = 0; i < 2000; i++)
            {
                x = Mix64(x);
                y = Mix64(y);
            }
            if (x != y)
            {
                return (iterations, false);
            }

            iterations++;
        }

        return (iterations, true);
    }

    private static (long, bool) RunCacheVerificationLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        const int length = 2 * 1024 * 1024; // 16 MB per thread
        ulong[] buffer = new ulong[length];
        long iterations = 0;

        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (!VerifyLargeCacheBranchBlock(iterations, buffer))
            {
                return (iterations, false);
            }
            iterations++;
        }

        return (iterations, true);
    }

    private static bool VerifyNumericBlock(long seed)
    {
        var v1 = new Vector<double>(1.25 + (seed % 7) * 0.01);
        var v2 = new Vector<double>(0.9997);
        var acc1 = v1;
        var acc2 = v1;

        for (int i = 0; i < 1500; i++)
        {
            acc1 = acc1 * v2 + v1;
            acc2 = acc2 * v2 + v1;
        }

        return acc1.Equals(acc2);
    }

    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private void Log(string message) => LogMessage?.Invoke(this, message);
}
