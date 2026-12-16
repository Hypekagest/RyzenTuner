using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RyzenTuner.Services;

public sealed class IpcStretchProbeResult
{
    public int CoOffset { get; init; }
    public double IpcThroughputOpsPerSec { get; init; }
    public double BaselineThroughputOpsPerSec { get; init; }
    public double DeltaPercent { get; init; }
    public double ReportedClockMHz { get; init; }
    public double EffectiveClockMHz { get; init; }
    public bool StretchingDetected { get; init; }
    public string DiagnosticMessage { get; init; } = string.Empty;
}

/// <summary>
/// Real IPC & Effective Clock Stretching Threshold Detector (Feature #6).
/// On Ryzen CPUs, aggressive negative Curve Optimizer offsets (e.g. -28 / -30) can appear "stable"
/// with zero WHEA errors while silently inserting internal wait states (Clock Stretching),
/// reducing real gaming FPS by 3-8%. This detector measures true single-core FMA/branch IPC
/// throughput at each CO step and identifies the exact performance cliff.
/// </summary>
public sealed class ClockStretchingIpcDetector
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    private double _bestThroughputOpsPerSec;
    private int _bestCoOffset;

    public double BestThroughputOpsPerSec => _bestThroughputOpsPerSec;
    public int BestCoOffset => _bestCoOffset;

    public void Reset()
    {
        _bestThroughputOpsPerSec = 0;
        _bestCoOffset = 0;
    }

    /// <summary>
    /// Runs a deterministic ~180ms single-core micro-IPC probe pinned to the given logical thread
    /// to measure real instruction throughput without memory-bus noise.
    /// </summary>
    public double MeasureCoreIpcThroughput(int logicalThreadIndex, int durationMs = 180)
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
                long iterations = 0;
                double a = 1.0000013, b = 1.0000029, c = 0.9999987, d = 0.9999971;
                ulong x = 0x9E3779B97F4A7C15UL;

                while (sw.ElapsedMilliseconds < durationMs)
                {
                    for (int k = 0; k < 2048; k++)
                    {
                        a = a * 1.00000011 + c;
                        b = b * 0.99999989 + d;
                        c = (c + a) * 0.50000001;
                        d = (d + b) * 0.49999999;
                        x ^= x << 13;
                        x ^= x >> 7;
                        x ^= x << 17;
                    }
                    iterations += 2048;
                }

                sw.Stop();
                // Prevent dead-code elimination
                if (double.IsNaN(a + b + c + d) && x == 0) opsPerSec = 0;
                else opsPerSec = iterations / Math.Max(0.01, sw.Elapsed.TotalSeconds);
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
        return Math.Round(opsPerSec, 0);
    }

    /// <summary>
    /// Evaluates a CO step's measured IPC throughput and reported-vs-effective clock ratio.
    /// Flags clock stretching if real throughput drops > 2.2% below peak or if Effective Clock
    /// trails Reported Clock by > 5.5% under active load.
    /// </summary>
    public IpcStretchProbeResult EvaluateStep(
        int coOffset,
        double measuredOpsPerSec,
        double reportedClockMHz,
        double effectiveClockMHz)
    {
        if (_bestThroughputOpsPerSec <= 0 || measuredOpsPerSec > _bestThroughputOpsPerSec)
        {
            _bestThroughputOpsPerSec = measuredOpsPerSec;
            _bestCoOffset = coOffset;
        }

        double deltaPct = _bestThroughputOpsPerSec > 0
            ? ((measuredOpsPerSec - _bestThroughputOpsPerSec) / _bestThroughputOpsPerSec) * 100.0
            : 0.0;

        bool clockRatioStretch = reportedClockMHz > 3000 && effectiveClockMHz > 1500 &&
                                 ((reportedClockMHz - effectiveClockMHz) / reportedClockMHz) > 0.055;

        // Only flag regression if we went MORE negative than the peak CO and lost >= 2.2% real IPC
        bool ipcCliff = coOffset < _bestCoOffset && deltaPct <= -2.2;
        bool stretching = ipcCliff || clockRatioStretch;

        string msg = stretching
            ? $"Soglia Clock Stretching rilevata a CO {coOffset}: IPC {deltaPct:F1}% rispetto al picco (CO {_bestCoOffset}) — stop automatico al punto di massimo rendimento reale!"
            : $"CO {coOffset}: IPC reale {measuredOpsPerSec / 1_000_000.0:F2} Mops/s ({deltaPct:+0.0;-0.0;0.0}% vs picco CO {_bestCoOffset}) — scaling pulito.";

        return new IpcStretchProbeResult
        {
            CoOffset = coOffset,
            IpcThroughputOpsPerSec = measuredOpsPerSec,
            BaselineThroughputOpsPerSec = _bestThroughputOpsPerSec,
            DeltaPercent = Math.Round(deltaPct, 2),
            ReportedClockMHz = reportedClockMHz,
            EffectiveClockMHz = effectiveClockMHz,
            StretchingDetected = stretching,
            DiagnosticMessage = msg
        };
    }
}
