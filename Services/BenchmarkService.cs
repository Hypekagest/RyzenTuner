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

        // Phase 1: Single-Core
        progress?.Report(("Benchmark Single-Core (AVX2 + Int)...", 10));
        long singleOps = await Task.Run(() => RunTimedWork(1, phaseMs, ct), ct);
        ct.ThrowIfCancellationRequested();

        // Phase 2: Multi-Core
        int threads = Math.Max(1, Environment.ProcessorCount);
        progress?.Report(($"Benchmark Multi-Core ({threads} thread)...", 55));
        long multiOps = await Task.Run(() => RunTimedWork(threads, phaseMs, ct), ct);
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

    private static long RunTimedWork(int threadCount, int durationMs, CancellationToken ct)
    {
        long totalUnits = 0;
        var sw = Stopwatch.StartNew();

        Parallel.For(0, threadCount, new ParallelOptions { MaxDegreeOfParallelism = threadCount, CancellationToken = ct }, workerIdx =>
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
        });

        return totalUnits;
    }
}
