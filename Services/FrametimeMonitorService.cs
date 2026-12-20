using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RyzenTuner.Services;

public sealed class FrametimeSnapshot
{
    public bool IsLive { get; init; }
    public double AverageFps { get; init; }
    public double AverageFrametimeMs { get; init; }
    public double OnePercentLowFps { get; init; }
    public double StutterPercent { get; init; }
    public string StatusBadge { get; init; } = "Fluido";
    public string CompactDisplay => IsLive
        ? $"{AverageFps:F0} FPS ({AverageFrametimeMs:F1}ms • 1% Low {OnePercentLowFps:F0})"
        : "-";
}

/// <summary>
/// Lightweight, 100% anti-cheat safe Frametime &amp; 1% Low Stutter Monitor using Windows DWM
/// (DwmGetCompositionTimingInfo — zero DLL injection, zero DirectX/Vulkan hooks).
/// Tracks real desktop/borderless-game present pacing, missed frames, and 1% low stability!
/// </summary>
public sealed class FrametimeMonitorService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct UNSIGNED_RATIO
    {
        public uint uiNumerator;
        public uint uiDenominator;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DWM_TIMING_INFO
    {
        public uint cbSize;
        public UNSIGNED_RATIO rateRefresh;
        public ulong qpcRefreshPeriod;
        public UNSIGNED_RATIO rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO pTimingInfo);

    private readonly Queue<double> _frametimeWindowMs = new();
    private ulong _prevRefresh;
    private ulong _prevFrame;
    private ulong _prevFramesLate;
    private long _prevSampleTick;
    private bool _hasBaseline;

    public FrametimeSnapshot Sample()
    {
        try
        {
            var info = new DWM_TIMING_INFO { cbSize = (uint)Marshal.SizeOf<DWM_TIMING_INFO>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) != 0)
            {
                return new FrametimeSnapshot { IsLive = false };
            }

            long nowTick = Stopwatch.GetTimestamp();
            double refreshHz = info.rateRefresh.uiDenominator > 0
                ? (double)info.rateRefresh.uiNumerator / info.rateRefresh.uiDenominator
                : 60.0;
            if (refreshHz < 24.0 || refreshHz > 540.0) refreshHz = 60.0;

            // Windows 10/11 actively updates cRefresh, cFrame, and cFramesLate (unlike deprecated Vista cFramesDisplayed/cFramesMissed)
            ulong curFrame = info.cFrame > 0 ? info.cFrame : info.cRefresh;
            if (!_hasBaseline)
            {
                _hasBaseline = true;
                _prevRefresh = info.cRefresh;
                _prevFrame = curFrame;
                _prevFramesLate = info.cFramesLate;
                _prevSampleTick = nowTick;
                return new FrametimeSnapshot
                {
                    IsLive = true,
                    AverageFps = Math.Round(refreshHz, 1),
                    AverageFrametimeMs = Math.Round(1000.0 / refreshHz, 1),
                    OnePercentLowFps = Math.Round(refreshHz, 1),
                    StutterPercent = 0,
                    StatusBadge = "Stutter-Free"
                };
            }

            double elapsedSec = Math.Max(0.1, (nowTick - _prevSampleTick) / (double)Stopwatch.Frequency);
            ulong dRefresh = info.cRefresh >= _prevRefresh ? info.cRefresh - _prevRefresh : 0;
            ulong dFrame = curFrame >= _prevFrame ? curFrame - _prevFrame : 0;
            ulong dLate = info.cFramesLate >= _prevFramesLate ? info.cFramesLate - _prevFramesLate : 0;

            _prevRefresh = info.cRefresh;
            _prevFrame = curFrame;
            _prevFramesLate = info.cFramesLate;
            _prevSampleTick = nowTick;

            ulong activeFrames = dFrame > 0 ? dFrame : dRefresh;
            double fps = activeFrames > 0 ? Math.Clamp(activeFrames / elapsedSec, 1.0, 1000.0) : refreshHz;
            double nominalFt = 1000.0 / Math.Max(1.0, fps);

            // Detect real compositor hitching via cFramesLate or missed refreshes relative to monitor Hz
            double expectedRefreshes = refreshHz * elapsedSec;
            ulong missedRefreshes = dRefresh > 0 && dRefresh + 2 < expectedRefreshes
                ? (ulong)Math.Max(0, Math.Round(expectedRefreshes - dRefresh))
                : 0;
            ulong hiccups = dLate + missedRefreshes;
            double effectiveFt = hiccups > 0
                ? nominalFt * (1.0 + Math.Min(2.5, hiccups / Math.Max(1.0, (double)activeFrames) * 3.0))
                : nominalFt;

            RecordSample(effectiveFt);
            return ComputeStatistics(_frametimeWindowMs, hiccups, Math.Max(1UL, activeFrames));
        }
        catch
        {
            return new FrametimeSnapshot { IsLive = false };
        }
    }

    public void RecordSample(double frametimeMs)
    {
        if (double.IsNaN(frametimeMs) || double.IsInfinity(frametimeMs) || frametimeMs <= 0.1) return;
        _frametimeWindowMs.Enqueue(Math.Clamp(frametimeMs, 0.5, 500.0));
        while (_frametimeWindowMs.Count > 60) _frametimeWindowMs.Dequeue();
    }

    public static FrametimeSnapshot ComputeStatistics(IEnumerable<double> samplesMs, ulong hiccups = 0, ulong totalFrames = 60)
    {
        var sorted = samplesMs.Where(x => x > 0.1).OrderBy(x => x).ToList();
        if (sorted.Count == 0) return new FrametimeSnapshot { IsLive = false };

        double avgFt = sorted.Average();
        double avgFps = 1000.0 / Math.Max(0.5, avgFt);

        // 1% Low FPS corresponds to the 99th percentile (worst 1%) frametime
        int p99Idx = Math.Clamp((int)Math.Ceiling(sorted.Count * 0.99) - 1, 0, sorted.Count - 1);
        double p99Ft = sorted[p99Idx];
        double onePctLowFps = 1000.0 / Math.Max(0.5, p99Ft);

        // Stutter %: share of samples exceeding 1.5x median frametime or missed frames
        double medianFt = sorted[sorted.Count / 2];
        int spikes = sorted.Count(ft => ft > medianFt * 1.45);
        double spikePct = (spikes * 100.0) / sorted.Count;
        double dropPct = (hiccups * 100.0) / Math.Max(1.0, totalFrames);
        double stutterPct = Math.Round(Math.Clamp(Math.Max(spikePct, dropPct), 0.0, 100.0), 1);

        string badge = stutterPct >= 8.0 ? "Stutter!" : (stutterPct >= 2.5 ? "Leggero Hitch" : "Stutter-Free");

        return new FrametimeSnapshot
        {
            IsLive = true,
            AverageFps = Math.Round(avgFps, 1),
            AverageFrametimeMs = Math.Round(avgFt, 1),
            OnePercentLowFps = Math.Round(onePctLowFps, 1),
            StutterPercent = stutterPct,
            StatusBadge = badge
        };
    }
}
