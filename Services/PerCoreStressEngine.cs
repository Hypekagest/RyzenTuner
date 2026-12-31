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
    public int CoStepAggressiveOnPass { get; set; } = 2;
    public int MinCoLimit { get; set; } = -30;
    public int MaxCoLimit { get; set; } = 10;

    // Multi-pass, CoreCycler 24/7 mode & External Stress Runner (e.g., y-cruncher / Prime95)
    public int Passes { get; set; } = 1;
    public bool CoreCycler247Mode { get; set; } = false;
    public bool AutoApplyCoBetweenPasses { get; set; } = false;
    public bool UseExternalStressTool { get; set; } = false;
    public string ExternalExecutablePath { get; set; } = string.Empty;
    public string ExternalArgumentsTemplate { get; set; } = "skip-warnings stress BBP VT3 -TL:{seconds}";
}

public sealed class CoreTestResult
{
    public int PhysicalCoreIndex { get; init; }
    public bool Passed { get; init; }
    public bool ComputationMismatch { get; init; }
    public List<WheaEventEntry> DetectedWheaEvents { get; init; } = new();
    public TimeSpan Duration { get; init; }
    public long IterationsCompleted { get; init; }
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
/// Per-core stability testing engine with strict thread-to-core affinity pinning,
/// self-verifying arithmetic/cache workloads, and live WHEA event correlation.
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
        Func<CoreTestResult, Task>? onCoreCompletedAsync = null)
    {
        var allResults = new List<CoreTestResult>();
        int totalPasses = Math.Clamp(options.Passes, 1, 24);
        int totalSteps = targetCores.Count * totalPasses;
        int completedSteps = 0;

        string modeLabel = options.UseExternalStressTool
            ? $"Tool Esterno ({System.IO.Path.GetFileName(options.ExternalExecutablePath)})"
            : (options.CoreCycler247Mode ? $"CoreCycler 24/7 ({options.WorkloadMode} ↔ DCFR Idle)" : options.WorkloadMode.ToString());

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

            foreach (var core in targetCores)
            {
                cancellationToken.ThrowIfCancellationRequested();

                DateTime coreStartUtc = DateTime.UtcNow;
                var sw = Stopwatch.StartNew();

                var logicalIds = passOptions.UseBothSmtThreads
                    ? core.LogicalIndices
                    : core.LogicalIndices.Take(1).ToList();

                if (logicalIds.Count == 0)
                {
                    logicalIds.Add(core.CoreIndex);
                }

                Log($"[Ciclo {pass} | Core #{core.CoreIndex}] Avvio test sui thread logici [{string.Join(", ", logicalIds)}]...");

                CoreTestResult result = passOptions.UseExternalStressTool && !string.IsNullOrWhiteSpace(passOptions.ExternalExecutablePath)
                    ? await RunExternalToolOnCoreAsync(topology, core, logicalIds, passOptions, pass, totalPasses, completedSteps, totalSteps, coreStartUtc, sw, cancellationToken)
                    : await RunBuiltInWorkloadOnCoreAsync(topology, core, logicalIds, passOptions, pass, totalPasses, completedSteps, totalSteps, coreStartUtc, sw, cancellationToken);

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
        }

        Log($"Diagnostica completata: {allResults.Count(r => r.Passed)}/{allResults.Count} esecuzioni stabili.");
        return allResults;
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
        // Drain stdout & stderr asynchronously so >4KB output from y-cruncher / Prime95 NEVER deadlocks the pipe,
        // and detect live computation errors (CoreCycler-style)!
        void InspectExternalLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            string upper = line.ToUpperInvariant();
            if (upper.Contains("FATAL ERROR") || upper.Contains("ROUNDING WAS") ||
                upper.Contains("HARDWARE FAILURE") || upper.Contains("COEFFICIENT TOO LARGE") ||
                upper.Contains("MISMATCH") || upper.Contains("SUMOUT ERROR"))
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
                // P1-02 (T11): Process exiting early with code 0 is INCOMPLETE, never Passed!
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
        if (computationMismatch) return (false, "Failed", "Fallito: errore aritmetico/cache (checksum mismatch)");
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
    /// Simulates modern gaming CPU workloads on Ryzen:
    /// 1) 3D vector/physics SIMD math with self-verification
    /// 2) Branch-heavy integer game-logic state updates
    /// 3) Strided L2/L3 cache traversal (exposes Ryzen cache/CCD instability)
    /// 4) Variable frame-pacing micro-pauses (16-33 ms) to force boost/Vcore transitions.
    /// </summary>
    private static (long, bool) RunGamingSimulationLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        const int cacheSlots = 256 * 1024; // 2 MB per thread (hits L2 + L3)
        ulong[] sceneBuffer = new ulong[cacheSlots];
        long frames = 0;
        var sw = new Stopwatch();

        while (!ct.IsCancellationRequested)
        {
            sw.Restart();
            // Variable active frame burst (90..180 ms) to mimic dynamic game scenes
            int burstMs = 90 + (int)(frames % 4) * 30;

            while (sw.ElapsedMilliseconds < burstMs && !ct.IsCancellationRequested)
            {
                onHeartbeat?.Invoke();
                // 1. SIMD transform/physics block
                if (!VerifyNumericBlock(frames))
                {
                    return (frames, false);
                }

                // 2. Branchy integer game-logic + L2/L3 cache scatter/verify
                ulong seed = 0x517CC1B727220A95UL ^ (ulong)frames;
                int stride = 17 + (int)(frames % 13) * 4;
                for (int i = 0; i < 4096; i++)
                {
                    int idx = (i * stride) & (cacheSlots - 1);
                    ulong val = Mix64(seed + (ulong)idx);
                    if ((val & 1UL) == 0) val ^= 0x9E3779B97F4A7C15UL;
                    sceneBuffer[idx] = val;
                }

                for (int i = 0; i < 4096; i++)
                {
                    int idx = (i * stride) & (cacheSlots - 1);
                    ulong expected = Mix64(seed + (ulong)idx);
                    if ((expected & 1UL) == 0) expected ^= 0x9E3779B97F4A7C15UL;
                    if (sceneBuffer[idx] != expected)
                    {
                        return (frames, false);
                    }
                }

                frames++;
            }

            if (ct.IsCancellationRequested) break;
            // Frame-pacing / GPU-wait micro-idle (16..32 ms) to trigger Ryzen P-state / Vcore boost step
            Thread.Sleep((frames % 2 == 0) ? 16 : 32);
        }

        return (frames, true);
    }

    /// <summary>
    /// DCFR / Light-Load &amp; Idle C-State Transient Stress (CoreCycler + Hydra Diagnostic style).
    /// Alternates ultra-short 2-14ms single-core scalar/FP/branch bursts with 8-38ms deep sleep
    /// intervals to trigger rapid C0 &lt;-&gt; C6 voltage ramp transitions that expose idle CO WHEA-18 crashes.
    /// </summary>
    private static (long, bool) RunIdleTransientDcfrLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long pulses = 0;
        var sw = new Stopwatch();
        int[] burstTable = { 2, 5, 9, 3, 14, 6, 4, 11 };
        int[] sleepTable = { 12, 28, 8, 38, 15, 22, 35, 10 };

        while (!ct.IsCancellationRequested)
        {
            int burstMs = burstTable[pulses % burstTable.Length];
            int sleepMs = sleepTable[pulses % sleepTable.Length];

            sw.Restart();
            while (sw.ElapsedMilliseconds < burstMs && !ct.IsCancellationRequested)
            {
                onHeartbeat?.Invoke();
                if (!VerifyNumericBlock(pulses + sw.ElapsedTicks))
                {
                    return (pulses, false);
                }

                // Rapid unpredictable branch + bitmix burst (mimics OS wake-up / browser / shader spike)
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
            Thread.Sleep(sleepMs);
        }

        return (pulses, true);
    }

    /// <summary>
    /// Rapidly alternates short boost bursts and brief idle pauses to stress Ryzen V/F transitions,
    /// where overly negative Curve Optimizer offsets typically crash or emit WHEA-18/19.
    /// </summary>
    private static (long, bool) RunTransientBurstLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long iterations = 0;
        var sw = new Stopwatch();
        while (!ct.IsCancellationRequested)
        {
            sw.Restart();
            // 180 ms heavy burst with mathematical verification
            while (sw.ElapsedMilliseconds < 180 && !ct.IsCancellationRequested)
            {
                onHeartbeat?.Invoke();
                if (!VerifyNumericBlock(iterations))
                {
                    return (iterations, false);
                }
                iterations++;
            }

            if (ct.IsCancellationRequested) break;
            // 35 ms idle drop to force boost/voltage step transition
            Thread.Sleep(35);
        }

        return (iterations, true);
    }

    private static (long, bool) RunAvx2SelfCheckingLoop(CancellationToken ct, Action? onHeartbeat = null)
    {
        long iterations = 0;
        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            if (Avx2.IsSupported)
            {
                var a = Vector256.Create(1.000123, 2.000456, 3.000789, 4.000321);
                var b = Vector256.Create(0.999877, 0.999544, 0.999211, 0.999679);
                var acc = a;

                for (int i = 0; i < 4000; i++)
                {
                    acc = Avx.Add(Avx.Multiply(acc, b), a);
                }

                // Deterministic repeat check on identical pipeline
                var accCheck = a;
                for (int i = 0; i < 4000; i++)
                {
                    accCheck = Avx.Add(Avx.Multiply(accCheck, b), a);
                }

                for (int lane = 0; lane < 4; lane++)
                {
                    double diff = Math.Abs(acc.GetElement(lane) - accCheck.GetElement(lane));
                    if (double.IsNaN(diff) || diff > 1e-12)
                    {
                        return (iterations, false);
                    }
                }
            }
            else
            {
                if (!VerifyNumericBlock(iterations))
                {
                    return (iterations, false);
                }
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
            if (!VerifyNumericBlock(iterations))
            {
                return (iterations, false);
            }

            // Integer avalanche verification (splitmix64-style deterministic roundtrip)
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
        // 4 MB buffer per thread exercises L1/L2/L3 cache hierarchy
        const int length = 512 * 1024;
        ulong[] buffer = new ulong[length];
        long iterations = 0;

        while (!ct.IsCancellationRequested)
        {
            onHeartbeat?.Invoke();
            ulong seed = 0xA5A55A5AF0F00F0FUL ^ (ulong)iterations;
            for (int i = 0; i < length; i += 8)
            {
                ulong v = Mix64(seed + (ulong)i);
                buffer[i] = v;
            }

            // Strided read-back verification across cache lines
            for (int i = 0; i < length; i += 8)
            {
                ulong expected = Mix64(seed + (ulong)i);
                if (buffer[i] != expected)
                {
                    return (iterations, false);
                }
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
