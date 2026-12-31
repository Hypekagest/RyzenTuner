using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RyzenTuner.Services;

public sealed class IpcStretchProbeResult
{
    public int CoOffset { get; init; }
    public double IpcThroughputOpsPerSec { get; init; }
    public double BaselineThroughputOpsPerSec { get; init; }
    public double StockBaselineOpsPerSec { get; init; }
    public double DeltaPercent { get; init; }
    public double DeltaVsStockPercent { get; init; }
    public double ReportedClockMHz { get; init; }
    public double EffectiveClockMHz { get; init; }
    public bool StretchingDetected { get; init; }
    public string DiagnosticMessage { get; init; } = string.Empty;
}

/// <summary>
/// Performance-First Real AVX2/FMA IPC &amp; Effective Clock Stretching Detector (v5.1.31).
/// Measures each core's TRUE Stock (CO=0) AVX2+Integer throughput baseline first, then evaluates
/// every negative CO step against BOTH that core's peak IPC and its Stock baseline.
/// Immediately stops and rolls back to the exact peak-performance CO the moment real throughput
/// drops &gt;= 1.2% below peak, drops &gt;= 1.0% below Stock CO=0, or Effective Clock trails Reported
/// Clock by &gt; 3.5% — eliminating silent Clock Stretching!
/// </summary>
public sealed class ClockStretchingIpcDetector
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    private double _stockBaselineOpsPerSec;
    private double _bestThroughputOpsPerSec;
    private int _bestCoOffset;

    public double StockBaselineOpsPerSec => _stockBaselineOpsPerSec;
    public double BestThroughputOpsPerSec => _bestThroughputOpsPerSec;
    public int BestCoOffset => _bestCoOffset;

    public void Reset()
    {
        _stockBaselineOpsPerSec = 0;
        _bestThroughputOpsPerSec = 0;
        _bestCoOffset = 0;
    }

    public void RecordStockBaseline(double stockOpsPerSec)
    {
        if (stockOpsPerSec <= 0) return;
        _stockBaselineOpsPerSec = stockOpsPerSec;
        if (_bestThroughputOpsPerSec <= 0 || stockOpsPerSec > _bestThroughputOpsPerSec)
        {
            _bestThroughputOpsPerSec = stockOpsPerSec;
            _bestCoOffset = 0;
        }
    }

    /// <summary>
    /// Runs a deterministic AVX2/FMA + Integer single-core micro-benchmark pinned to the given logical thread
    /// (median of 3 bursts to cancel OS jitter) to trigger real current draw and expose Clock Stretching.
    /// </summary>
    public double MeasureCoreIpcThroughput(int logicalThreadIndex, int durationMs = 240, CancellationToken ct = default)
    {
        int burstMs = Math.Clamp(durationMs / 3, 55, 160);
        var samples = new List<double>(3);
        for (int b = 0; b < 3; b++)
        {
            if (ct.IsCancellationRequested) return 0;
            double s = RunSingleAvx2CoreBurst(logicalThreadIndex, burstMs);
            if (s > 0) samples.Add(s);
        }
        if (samples.Count == 0) return 0;
        samples.Sort();
        return Math.Round(samples[samples.Count / 2], 0);
    }

    /// <summary>
    /// P1-06: Non-blocking async wrapper so WPF UI Dispatcher never freezes during IPC measurement.
    /// </summary>
    public Task<double> MeasureCoreIpcThroughputAsync(int logicalThreadIndex, int durationMs = 240, CancellationToken ct = default)
        => Task.Run(() => MeasureCoreIpcThroughput(logicalThreadIndex, durationMs, ct), ct);

    private static double RunSingleAvx2CoreBurst(int logicalThreadIndex, int durationMs)
    {
        double opsPerSec = 0;
        var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            try
            {
                if (logicalThreadIndex >= 0 && logicalThreadIndex < 64)
                {
                    SetThreadAffinityMask(GetCurrentThread(), new UIntPtr(1UL << logicalThreadIndex));
                }

                var sw = Stopwatch.StartNew();
                long units = 0;
                ulong hash = 0x9E3779B97F4A7C15UL ^ (ulong)(logicalThreadIndex + 1);

                while (sw.ElapsedMilliseconds < durationMs)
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
                    units++;
                }

                sw.Stop();
                if (hash == 0 && units == 0) opsPerSec = 0;
                else opsPerSec = (units * 850.0) / Math.Max(0.01, sw.Elapsed.TotalSeconds);
            }
            catch
            {
                opsPerSec = 0;
            }
            finally
            {
                done.Set();
            }
        })
        { IsBackground = true, Priority = ThreadPriority.AboveNormal };

        thread.Start();
        done.Wait(durationMs + 1500);
        return opsPerSec;
    }

    /// <summary>
    /// Runs a quick All-Core AVX2/FMA + Integer throughput check across all logical processors
    /// to detect Multi-Core Clock Stretching after per-core CO tuning.
    /// </summary>
    public static double MeasureAllCoreAvx2Throughput(int threadCount, int durationMs = 1500, CancellationToken ct = default)
    {
        int threads = Math.Clamp(threadCount, 1, 128);
        long totalUnits = 0;
        var sw = Stopwatch.StartNew();
        var workers = new Thread[threads];
        ThreadPriority prio = threads > 1 ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

        for (int w = 0; w < threads; w++)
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
                        for (int i = 0; i < 600; i++) acc = Avx.Add(Avx.Multiply(acc, b), a);
                        if (double.IsNaN(acc.GetElement(0))) break;
                    }
                    else
                    {
                        var v1 = new Vector<double>(1.00031);
                        var v2 = new Vector<double>(0.99969);
                        var acc = v1;
                        for (int i = 0; i < 600; i++) acc = acc * v2 + v1;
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
                Priority = prio
            };
        }

        for (int w = 0; w < threads; w++) workers[w].Start();
        for (int w = 0; w < threads; w++) workers[w].Join();
        if (ct.IsCancellationRequested) return 0;

        sw.Stop();
        return Math.Round((totalUnits * 850.0) / Math.Max(0.05, sw.Elapsed.TotalSeconds), 0);
    }

    /// <summary>
    /// Performance-First evaluation of a CO step's measured AVX2 IPC throughput &amp; effective clock ratio.
    /// Flags Clock Stretching and stops deeper undervolt immediately if:
    ///  1) Real throughput drops &gt;= 1.2% below this core's peak CO, OR
    ///  2) Real throughput at negative CO drops &gt;= 1.0% below Stock (CO=0) baseline, OR
    ///  3) Effective Clock trails Reported Clock by &gt; 3.5% under active load.
    /// </summary>
    public IpcStretchProbeResult EvaluateStep(
        int coOffset,
        double measuredOpsPerSec,
        double reportedClockMHz,
        double effectiveClockMHz)
    {
        if (coOffset == 0 && _stockBaselineOpsPerSec <= 0 && measuredOpsPerSec > 0)
        {
            _stockBaselineOpsPerSec = measuredOpsPerSec;
        }

        if (_bestThroughputOpsPerSec <= 0 || measuredOpsPerSec > _bestThroughputOpsPerSec)
        {
            _bestThroughputOpsPerSec = measuredOpsPerSec;
            _bestCoOffset = coOffset;
        }

        double deltaVsPeak = _bestThroughputOpsPerSec > 0
            ? ((measuredOpsPerSec - _bestThroughputOpsPerSec) / _bestThroughputOpsPerSec) * 100.0
            : 0.0;

        double deltaVsStock = _stockBaselineOpsPerSec > 0
            ? ((measuredOpsPerSec - _stockBaselineOpsPerSec) / _stockBaselineOpsPerSec) * 100.0
            : deltaVsPeak;

        bool clockRatioStretch = reportedClockMHz > 3000 && effectiveClockMHz > 1500 &&
                                 ((reportedClockMHz - effectiveClockMHz) / reportedClockMHz) > 0.035;

        bool ipcCliff = coOffset < _bestCoOffset && deltaVsPeak <= -1.2;
        bool belowStock = coOffset < 0 && _stockBaselineOpsPerSec > 0 && deltaVsStock <= -1.0;
        bool stretching = ipcCliff || belowStock || clockRatioStretch;

        int recommendedBest = belowStock && _bestCoOffset < 0 && _bestThroughputOpsPerSec < _stockBaselineOpsPerSec
            ? 0
            : _bestCoOffset;

        string msg = stretching
            ? $"⛔ Clock Stretching a CO {coOffset} (IPC {deltaVsPeak:F1}% vs picco, {deltaVsStock:+0.0;-0.0;0.0}% vs Stock) → blocco e torno al picco reale CO {recommendedBest}!"
            : $"✓ CO {coOffset}: IPC reale {measuredOpsPerSec / 1_000_000.0:F2} Mops/s ({deltaVsStock:+0.0;-0.0;0.0}% vs Stock • picco CO {_bestCoOffset}) — zero stretching.";

        return new IpcStretchProbeResult
        {
            CoOffset = coOffset,
            IpcThroughputOpsPerSec = measuredOpsPerSec,
            BaselineThroughputOpsPerSec = _bestThroughputOpsPerSec,
            StockBaselineOpsPerSec = _stockBaselineOpsPerSec,
            DeltaPercent = Math.Round(deltaVsPeak, 2),
            DeltaVsStockPercent = Math.Round(deltaVsStock, 2),
            ReportedClockMHz = reportedClockMHz,
            EffectiveClockMHz = effectiveClockMHz,
            StretchingDetected = stretching,
            DiagnosticMessage = msg
        };
    }
}
