using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class BenchmarkResult
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string ProfileName { get; init; } = string.Empty;
    public int SingleCoreScore { get; init; }
    public int MultiCoreScore { get; init; }
    public double MpRatio => SingleCoreScore > 0 ? (double)MultiCoreScore / SingleCoreScore : 0;
    public double DurationSeconds { get; init; }
    public bool IsBaseline { get; set; }

    public string SingleCoreDeltaText { get; set; } = "-";
    public string MultiCoreDeltaText { get; set; } = "-";
}

/// <summary>
/// Repeatable Single-Core and Multi-Core CPU Benchmark (AVX2/FMA + Integer Mix)
/// to measure real performance gains from PBO2 / Curve Optimizer tuning.
/// </summary>
public sealed class BenchmarkService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _historyPath;

    public BenchmarkService(string? customHistoryPath = null, string? profilesDirectory = null)
    {
        string baseDir = !string.IsNullOrWhiteSpace(profilesDirectory)
            ? profilesDirectory
            : Path.Combine(AppContext.BaseDirectory, "Profiles");
        try
        {
            Directory.CreateDirectory(baseDir);
            _historyPath = customHistoryPath ?? Path.Combine(baseDir, "_benchmark_history.json");
        }
        catch
        {
            _historyPath = customHistoryPath ?? Path.Combine(Path.GetTempPath(), "RyzenTuner_bench_history.json");
        }
    }

    public List<BenchmarkResult> LoadHistory()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                var list = JsonSerializer.Deserialize<List<BenchmarkResult>>(File.ReadAllText(_historyPath), JsonOptions);
                if (list != null)
                {
                    RecalculateDeltas(list);
                    return list;
                }
            }
        }
        catch
        {
            // Ignore malformed history
        }

        return new List<BenchmarkResult>();
    }

    public void SaveHistory(List<BenchmarkResult> history)
    {
        try
        {
            RecalculateDeltas(history);
            File.WriteAllText(_historyPath, JsonSerializer.Serialize(history, JsonOptions));
        }
        catch
        {
            // Ignore write errors
        }
    }

    public async Task<BenchmarkResult> RunBenchmarkAsync(
        string profileName,
        int durationSecondsPerPhase,
        IProgress<(string Phase, double Percent)>? progress,
        CancellationToken ct)
    {
        int phaseMs = Math.Clamp(durationSecondsPerPhase, 2, 30) * 1000;
        var totalSw = Stopwatch.StartNew();

        // Phase 1: Single-Core (dedicated OS thread — never starves .NET ThreadPool / UI telemetry!)
        progress?.Report(("Benchmark Single-Core (AVX2 + Int)...", 10));
        long singleOps = await RunTimedWorkAsync(1, phaseMs, progress, "Benchmark Single-Core (AVX2 + Int)...", 10, 50, ct);
        ct.ThrowIfCancellationRequested();

        // Phase 2: Multi-Core (dedicated OS threads at BelowNormal so live 1Hz telemetry & UI NEVER freeze!)
        int threads = Math.Max(1, Environment.ProcessorCount);
        progress?.Report(($"Benchmark Multi-Core ({threads} thread)...", 55));
        long multiOps = await RunTimedWorkAsync(threads, phaseMs, progress, $"Benchmark Multi-Core ({threads} thread)...", 55, 95, ct);
        ct.ThrowIfCancellationRequested();

        totalSw.Stop();
        progress?.Report(("Benchmark completato!", 100));

        // Normalize to intuitive point scale (~1500-2500 SC, ~10000-35000 MC on modern Ryzen)
        double secondsPerPhase = phaseMs / 1000.0;
        int scScore = (int)Math.Round((singleOps / secondsPerPhase) / 12.0);
        int mcScore = (int)Math.Round((multiOps / secondsPerPhase) / 12.0);

        return new BenchmarkResult
        {
            Timestamp = DateTime.Now,
            ProfileName = profileName,
            SingleCoreScore = Math.Max(1, scScore),
            MultiCoreScore = Math.Max(1, mcScore),
            DurationSeconds = totalSw.Elapsed.TotalSeconds
        };
    }

    public static void RecalculateDeltas(List<BenchmarkResult> history)
    {
        var baseline = history.FirstOrDefault(h => h.IsBaseline) ?? history.LastOrDefault();
        if (baseline == null) return;

        foreach (var item in history)
        {
            if (item == baseline)
            {
                item.SingleCoreDeltaText = "Baseline";
                item.MultiCoreDeltaText = "Baseline";
            }
            else
            {
                double scPct = ((item.SingleCoreScore - baseline.SingleCoreScore) / (double)Math.Max(1, baseline.SingleCoreScore)) * 100.0;
                double mcPct = ((item.MultiCoreScore - baseline.MultiCoreScore) / (double)Math.Max(1, baseline.MultiCoreScore)) * 100.0;
                item.SingleCoreDeltaText = $"{scPct:+0.0;-0.0;0.0}%";
                item.MultiCoreDeltaText = $"{mcPct:+0.0;-0.0;0.0}%";
            }
        }
    }

    /// <summary>
    /// Runs CPU-bound AVX2+Integer benchmark workers on dedicated OS threads (NEVER .NET ThreadPool / Parallel.For!)
    /// with BelowNormal priority during multi-core runs so SampleTelemetryAsync, SMU pipe, and WPF UI stay 100% live!
    /// </summary>
    private static Task<long> RunTimedWorkAsync(
        int threadCount,
        int durationMs,
        IProgress<(string Phase, double Percent)>? progress,
        string phaseLabel,
        double startPct,
        double endPct,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Thread(() =>
        {
            try
            {
                long result = RunTimedWorkOnDedicatedThreads(threadCount, durationMs, progress, phaseLabel, startPct, endPct, ct);
                if (ct.IsCancellationRequested) tcs.TrySetCanceled(ct);
                else tcs.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = $"RyzenTuner-BenchCoord-{threadCount}T",
            Priority = ThreadPriority.Normal
        };
        coordinator.Start();
        return tcs.Task;
    }

    private static long RunTimedWorkOnDedicatedThreads(
        int threadCount,
        int durationMs,
        IProgress<(string Phase, double Percent)>? progress,
        string phaseLabel,
        double startPct,
        double endPct,
        CancellationToken ct)
    {
        long totalUnits = 0;
        var sw = Stopwatch.StartNew();
        var workers = new Thread[threadCount];
        // BelowNormal on all-core runs still saturates 99.5%+ CPU when idle while letting Windows preempt cleanly
        // for RyzenTuner's 1Hz UI/SMU/PDH telemetry thread (eliminating frozen stats during benchmark!).
        ThreadPriority workerPrio = threadCount > 1 ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

        for (int w = 0; w < threadCount; w++)
        {
            int workerIdx = w;
            workers[w] = new Thread(() =>
            {
                long localUnits = 0;
                ulong hash = 0x9E3779B97F4A7C15UL ^ (ulong)(workerIdx + 1);

                while (sw.ElapsedMilliseconds < durationMs && !ct.IsCancellationRequested)
                {
                    if (Avx2.IsSupported)
                    {
                        var a = Vector256.Create(1.00021, 1.00037, 1.00053, 1.00071);
                        var b = Vector256.Create(0.99979, 0.99963, 0.99947, 0.99929);
                        var acc = a;
                        for (int i = 0; i < 600; i++)
                        {
                            acc = Avx.Add(Avx.Multiply(acc, b), a);
                        }
                        if (double.IsNaN(acc.GetElement(0))) break;
                    }
                    else
                    {
                        var v1 = new Vector<double>(1.00031);
                        var v2 = new Vector<double>(0.99969);
                        var acc = v1;
                        for (int i = 0; i < 600; i++)
                        {
                            acc = acc * v2 + v1;
                        }
                        if (double.IsNaN(acc[0])) break;
                    }

                    for (int j = 0; j < 250; j++)
                    {
                        hash = (hash ^ (hash >> 30)) * 0xBF58476D1CE4E5B9UL;
                        hash = (hash ^ (hash >> 27)) * 0x94D049BB133111EBUL;
                        hash ^= hash >> 31;
                    }

                    localUnits++;
                }

                Interlocked.Add(ref totalUnits, localUnits);
            })
            {
                IsBackground = true,
                Name = $"RyzenTuner-BenchWorker-{workerIdx}",
                Priority = workerPrio
            };
        }

        for (int w = 0; w < threadCount; w++) workers[w].Start();
        while (sw.ElapsedMilliseconds < durationMs && !ct.IsCancellationRequested)
        {
            double frac = Math.Clamp(sw.ElapsedMilliseconds / (double)Math.Max(1, durationMs), 0.0, 1.0);
            progress?.Report((phaseLabel, startPct + (endPct - startPct) * frac));
            Thread.Sleep(250);
        }
        for (int w = 0; w < threadCount; w++) workers[w].Join();
        return totalUnits;
    }
}
