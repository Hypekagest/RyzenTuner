using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RyzenTuner.Services;

public sealed class DramMicroBenchResult
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public double LatencyNs { get; init; }
    public double ReadBandwidthGBs { get; init; }
    public double WriteBandwidthGBs { get; init; }
    public double CopyBandwidthGBs { get; init; }
    public int WorkingSetMB { get; init; }
    public int ThreadCount { get; init; }
    public double ElapsedSeconds { get; init; }

    public string CompactSummary =>
        $"Latenza: {LatencyNs:F1} ns  •  Read: {ReadBandwidthGBs:F1} GB/s  •  Write: {WriteBandwidthGBs:F1} GB/s  •  Copy: {CopyBandwidthGBs:F1} GB/s";
}

/// <summary>
/// Pure native C# DRAM Latency (ns) &amp; Bandwidth (GB/s) Micro-Benchmark for DRAM OC Lab.
/// Uses a Sattolo random single-cycle pointer-chase over a buffer exceeding L3 cache size
/// (defeating hardware stride prefetchers) plus multi-threaded SIMD Vector&lt;ulong&gt; Read/Write/Copy sweeps.
/// Zero external binaries required!
/// </summary>
public sealed class DramMicroBenchmarkService
{
    public async Task<DramMicroBenchResult> RunAsync(
        int l3CacheMB,
        IProgress<(string Phase, double Percent)>? progress,
        CancellationToken ct,
        int? overrideWorkingSetMB = null,
        int? overrideChaseSteps = null)
    {
        return await Task.Run(() => RunCore(l3CacheMB, progress, ct, overrideWorkingSetMB, overrideChaseSteps), ct);
    }

    private static DramMicroBenchResult RunCore(
        int l3CacheMB,
        IProgress<(string Phase, double Percent)>? progress,
        CancellationToken ct,
        int? overrideWorkingSetMB,
        int? overrideChaseSteps)
    {
        var totalSw = Stopwatch.StartNew();

        // Size buffer at least 2x L3 cache (min 64 MB, max 256 MB so even 128 MB L3 Dual-CCD X3D bypasses L3 completely!)
        int latencyBufferMB = overrideWorkingSetMB.HasValue
            ? Math.Clamp(overrideWorkingSetMB.Value, 8, 256)
            : Math.Clamp(Math.Max(64, l3CacheMB * 2), 64, 256);

        progress?.Report(($"Allocazione buffer DRAM {latencyBufferMB} MB (anti-prefetcher Sattolo)...", 8));
        ct.ThrowIfCancellationRequested();

        double latencyNs = MeasureRandomPointerChaseLatencyNs(latencyBufferMB, overrideChaseSteps ?? 4_000_000, progress, ct);

        int threads = Math.Clamp(Environment.ProcessorCount, 1, 32);
        // 64 MB per sweep (or smaller in unit tests) for fast sustained memory controller saturation
        int bwBufferMB = overrideWorkingSetMB.HasValue
            ? Math.Clamp(overrideWorkingSetMB.Value, 8, 128)
            : 128;

        progress?.Report(($"Misura banda DRAM Read ({threads} thread SIMD)...", 52));
        ct.ThrowIfCancellationRequested();
        var (readGBs, writeGBs, copyGBs) = MeasureBandwidthGBs(bwBufferMB, threads, progress, ct);

        totalSw.Stop();
        progress?.Report(("Micro-Benchmark DRAM completato!", 100));

        return new DramMicroBenchResult
        {
            TimestampUtc = DateTime.UtcNow,
            LatencyNs = Math.Round(latencyNs, 2),
            ReadBandwidthGBs = Math.Round(readGBs, 2),
            WriteBandwidthGBs = Math.Round(writeGBs, 2),
            CopyBandwidthGBs = Math.Round(copyGBs, 2),
            WorkingSetMB = latencyBufferMB,
            ThreadCount = threads,
            ElapsedSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 2)
        };
    }

    /// <summary>
    /// Builds a single-cycle Sattolo permutation on 64-byte cache-line strides (16 ints = 64 bytes)
    /// so every single hop misses L1/L2/L3 and defeats hardware stride prefetchers.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static double MeasureRandomPointerChaseLatencyNs(
        int bufferMB,
        int chaseSteps,
        IProgress<(string Phase, double Percent)>? progress,
        CancellationToken ct)
    {
        const int intsPerCacheLine = 16; // 64 bytes
        long totalBytes = (long)bufferMB * 1024L * 1024L;
        int lineCount = (int)(totalBytes / 64L);
        int[] arena = new int[lineCount * intsPerCacheLine];

        // Build random permutation of cache-line indices using deterministic seed (reproducible runs)
        int[] perm = new int[lineCount];
        for (int i = 0; i < lineCount; i++) perm[i] = i;

        var rng = new Random(0x52595A4E); // 'RYZN' deterministic seed
        for (int i = lineCount - 1; i > 0; i--)
        {
            int j = rng.Next(i); // Sattolo: j in [0, i-1] guarantees a single cycle visiting all lines
            (perm[i], perm[j]) = (perm[j], perm[i]);
        }

        // Store next element index directly inside slot [line * 16]
        for (int i = 0; i < lineCount; i++)
        {
            arena[perm[i] * intsPerCacheLine] = perm[(i + 1) % lineCount] * intsPerCacheLine;
        }
        perm = Array.Empty<int>(); // release permutation array immediately

        ct.ThrowIfCancellationRequested();
        progress?.Report(("Misura latenza DRAM random pointer-chase (ns)...", 28));

        // Warm up TLB & pages briefly
        int idx = 0;
        int warmup = Math.Min(64_000, chaseSteps / 4);
        for (int i = 0; i < warmup; i++)
        {
            idx = arena[idx];
        }

        // Take 3 passes and pick the median to reject OS scheduler jitter
        double[] samplesNs = new double[3];
        int stepsPerPass = Math.Max(200_000, chaseSteps / 3);
        // Unroll 8x to minimize loop branch overhead while keeping strict data dependency chain
        int unrolledIters = stepsPerPass / 8;
        int actualHops = unrolledIters * 8;

        for (int pass = 0; pass < 3; pass++)
        {
            ct.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            for (int k = 0; k < unrolledIters; k++)
            {
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
                idx = arena[idx];
            }
            long t1 = Stopwatch.GetTimestamp();
            double elapsedNs = (t1 - t0) * 1_000_000_000.0 / Stopwatch.Frequency;
            samplesNs[pass] = elapsedNs / actualHops;
            progress?.Report(($"Latenza pass {pass + 1}/3: {samplesNs[pass]:F1} ns", 32 + pass * 6));
        }

        // Keep idx observable so JIT cannot eliminate the chain
        GC.KeepAlive(idx);
        Array.Sort(samplesNs);
        return samplesNs[1]; // median
    }

    private static (double ReadGBs, double WriteGBs, double CopyGBs) MeasureBandwidthGBs(
        int bufferMB,
        int threads,
        IProgress<(string Phase, double Percent)>? progress,
        CancellationToken ct)
    {
        int totalUlongs = (int)((long)bufferMB * 1024L * 1024L / sizeof(ulong));
        int vecSize = Vector<ulong>.Count;
        // Align chunk size to Vector<ulong>.Count * 4
        int align = vecSize * 4;
        int chunkUlongs = (totalUlongs / threads / align) * align;
        if (chunkUlongs < align) chunkUlongs = align;
        int alignedTotal = chunkUlongs * threads;

        ulong[] src = new ulong[alignedTotal];
        ulong[] dst = new ulong[alignedTotal];

        // Touch pages in parallel so OS page faults are outside timing windows
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
        {
            int start = t * chunkUlongs;
            int end = start + chunkUlongs;
            for (int i = start; i < end; i += 512)
            {
                src[i] = (ulong)i ^ 0xA5A55A5AA5A55A5AUL;
                dst[i] = 0;
            }
        });

        long totalBytes = (long)alignedTotal * sizeof(ulong);
        const int passes = 3;

        // 1. WRITE Bandwidth
        double bestWrite = 0;
        var fillVec = new Vector<ulong>(0x55AA33CC55AA33CCUL);
        for (int p = 0; p < passes; p++)
        {
            ct.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
            {
                int start = t * chunkUlongs;
                int end = start + chunkUlongs;
                for (int i = start; i < end; i += vecSize)
                {
                    fillVec.CopyTo(dst, i);
                }
            });
            long t1 = Stopwatch.GetTimestamp();
            double sec = (t1 - t0) / (double)Stopwatch.Frequency;
            double gbs = (totalBytes / 1_000_000_000.0) / Math.Max(sec, 1e-6);
            if (gbs > bestWrite) bestWrite = gbs;
        }
        progress?.Report(($"Banda Write: {bestWrite:F1} GB/s • Misura Read...", 68));

        // 2. READ Bandwidth
        double bestRead = 0;
        ulong sink = 0;
        for (int p = 0; p < passes; p++)
        {
            ct.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
            {
                int start = t * chunkUlongs;
                int end = start + chunkUlongs;
                var acc = Vector<ulong>.Zero;
                for (int i = start; i < end; i += vecSize)
                {
                    acc ^= new Vector<ulong>(dst, i);
                }
                ulong local = 0;
                for (int k = 0; k < vecSize; k++) local ^= acc[k];
                Interlocked.Add(ref sink, local);
            });
            long t1 = Stopwatch.GetTimestamp();
            double sec = (t1 - t0) / (double)Stopwatch.Frequency;
            double gbs = (totalBytes / 1_000_000_000.0) / Math.Max(sec, 1e-6);
            if (gbs > bestRead) bestRead = gbs;
        }
        GC.KeepAlive(sink);
        progress?.Report(($"Banda Read: {bestRead:F1} GB/s • Misura Copy...", 84));

        // 3. COPY Bandwidth (counts read + write bytes = 2 * totalBytes, standard STREAM Triad/Copy convention)
        double bestCopy = 0;
        for (int p = 0; p < passes; p++)
        {
            ct.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
            {
                int start = t * chunkUlongs;
                Buffer.BlockCopy(dst, start * sizeof(ulong), src, start * sizeof(ulong), chunkUlongs * sizeof(ulong));
            });
            long t1 = Stopwatch.GetTimestamp();
            double sec = (t1 - t0) / (double)Stopwatch.Frequency;
            double gbs = (totalBytes * 2.0 / 1_000_000_000.0) / Math.Max(sec, 1e-6);
            if (gbs > bestCopy) bestCopy = gbs;
        }

        return (bestRead, bestWrite, bestCopy);
    }

    public static string FormatDeltaSummary(DramMicroBenchResult? baseline, DramMicroBenchResult current)
    {
        if (baseline == null) return current.CompactSummary;
        double dLat = current.LatencyNs - baseline.LatencyNs;
        double dRead = current.ReadBandwidthGBs - baseline.ReadBandwidthGBs;
        string latSign = dLat <= 0
            ? $"{dLat.ToString("F1", CultureInfo.InvariantCulture)} ns ✓"
            : $"+{dLat.ToString("F1", CultureInfo.InvariantCulture)} ns";
        string readSign = dRead >= 0
            ? $"+{dRead.ToString("F1", CultureInfo.InvariantCulture)} GB/s ✓"
            : $"{dRead.ToString("F1", CultureInfo.InvariantCulture)} GB/s";
        return $"Δ vs Baseline: Latenza {latSign}  •  Read {readSign}";
    }
}
