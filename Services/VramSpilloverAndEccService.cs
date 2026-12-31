using System.Runtime.InteropServices;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Live System-Wide VRAM Spillover Monitor:
/// - Uses Windows DXGI (IDXGIFactory1 / IDXGIAdapter3) strictly for hardware adapter identity, LUID and OS VRAM Budget.
/// - Uses Windows native PDH (\GPU Adapter Memory(*)\Dedicated Usage &amp; \Shared Usage) matched by exact Adapter LUID
///   to measure true SYSTEM-WIDE VRAM &amp; PCIe Shared RAM usage across ALL running processes (same source as Task Manager,
///   avoiding the per-process limitation of IDXGIAdapter3::QueryVideoMemoryInfo::CurrentUsage!).
/// + Performance-First GDDR6/GDDR6X VRAM Auto-Tuner Analyzer with thermal/core-clock confound guard.
/// </summary>
public sealed class VramSpilloverMonitorService : IDisposable
{
    private const int DxgiMemorySegmentGroupLocal = 0;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint PdhFmtLarge = 0x00000400;
    private const uint PdhMoreData = 0x800007D2;

    private static readonly Guid IidIdxgifactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidIdxgiAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");

    private readonly object _sync = new();
    private IntPtr _factory;
    private IntPtr _adapter3;
    private IntPtr _pdhQuery;
    private IntPtr _pdhDedicatedCounter;
    private IntPtr _pdhSharedCounter;
    private string _adapterName = string.Empty;
    private string _adapterLuidFilter = string.Empty;
    private double _dedicatedVramGB;
    private bool _dxgiReady;
    private bool _pdhReady;
    private bool _disposed;

    public bool IsSystemWidePdhActive => _pdhReady;

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_LARGE
    {
        public IntPtr SzName;
        public uint CStatus;
        public uint Padding;
        public long LargeValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnQueryInterface(IntPtr pThis, ref Guid riid, out IntPtr ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint FnRelease(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnEnumAdapters1(IntPtr pThis, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetDesc1(IntPtr pThis, out DXGI_ADAPTER_DESC1 pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnQueryVideoMemoryInfo(IntPtr pThis, uint nodeIndex, int memorySegmentGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO pVideoMemoryInfo);

    private static T V<T>(IntPtr pObj, int slot) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(pObj);
        IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    private static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { V<FnRelease>(ptr, 2)(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }

    public VramSpilloverMonitorService(string? preferredAdapterName = null)
    {
        TryInitDxgi(preferredAdapterName);
        TryInitSystemWidePdh();
    }

    public static string FormatDxgiLuidToken(long adapterLuid)
    {
        uint low = unchecked((uint)(adapterLuid & 0xFFFFFFFFL));
        uint high = unchecked((uint)((adapterLuid >> 32) & 0xFFFFFFFFL));
        return $"luid_0x{high:X8}_0x{low:X8}";
    }

    private void TryInitSystemWidePdh()
    {
        lock (_sync)
        {
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhQuery) != 0 || _pdhQuery == IntPtr.Zero)
                    return;

                uint r1 = PdhAddEnglishCounterW(_pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _pdhDedicatedCounter);
                uint r2 = PdhAddEnglishCounterW(_pdhQuery, @"\GPU Adapter Memory(*)\Shared Usage", IntPtr.Zero, out _pdhSharedCounter);
                if (r1 == 0 && r2 == 0)
                {
                    PdhCollectQueryData(_pdhQuery);
                    _pdhReady = true;
                }
                else
                {
                    PdhCloseQuery(_pdhQuery);
                    _pdhQuery = IntPtr.Zero;
                    _pdhDedicatedCounter = IntPtr.Zero;
                    _pdhSharedCounter = IntPtr.Zero;
                }
            }
            catch
            {
                _pdhReady = false;
            }
        }
    }

    private long ReadPdhCounterBytesForTargetLuid(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return -1;
        uint bufSize = 0;
        uint itemCount = 0;
        uint st = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref bufSize, ref itemCount, IntPtr.Zero);
        if (st != PdhMoreData || bufSize == 0 || itemCount == 0) return -1;

        IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            st = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref bufSize, ref itemCount, buf);
            if (st != 0) return -1;

            int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_LARGE>();
            long matchedBytes = -1;
            long maxBytes = -1;
            for (uint i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_LARGE>(IntPtr.Add(buf, (int)(i * stride)));
                if (item.CStatus != 0 || item.LargeValue < 0) continue;
                string instName = item.SzName != IntPtr.Zero ? (Marshal.PtrToStringUni(item.SzName) ?? string.Empty) : string.Empty;
                if (item.LargeValue > maxBytes) maxBytes = item.LargeValue;

                if (!string.IsNullOrEmpty(_adapterLuidFilter) &&
                    instName.Contains(_adapterLuidFilter, StringComparison.OrdinalIgnoreCase))
                {
                    matchedBytes = matchedBytes < 0 ? item.LargeValue : Math.Max(matchedBytes, item.LargeValue);
                }
            }
            return matchedBytes >= 0 ? matchedBytes : maxBytes;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void TryInitDxgi(string? preferredAdapterName)
    {
        lock (_sync)
        {
            try
            {
                Guid iidFac = IidIdxgifactory1;
                if (CreateDXGIFactory1(ref iidFac, out _factory) != 0 || _factory == IntPtr.Zero)
                    return;

                IntPtr bestAdapter = IntPtr.Zero;
                ulong bestDedicated = 0;
                string bestName = string.Empty;
                long bestLuid = 0;

                // IDXGIFactory1Vtbl[12] = EnumAdapters1
                var enumAdapters1 = V<FnEnumAdapters1>(_factory, 12);
                for (uint i = 0; i < 8; i++)
                {
                    int hr = enumAdapters1(_factory, i, out IntPtr pAdp);
                    if (hr == DxgiErrorNotFound || hr != 0 || pAdp == IntPtr.Zero) break;

                    try
                    {
                        // IDXGIAdapter1Vtbl[10] = GetDesc1
                        if (V<FnGetDesc1>(pAdp, 10)(pAdp, out var desc) == 0)
                        {
                            // Skip Microsoft Basic Render Driver (DXGI_ADAPTER_FLAG_SOFTWARE = 2)
                            if ((desc.Flags & 2u) != 0) { SafeRelease(ref pAdp); continue; }

                            ulong ded = desc.DedicatedVideoMemory.ToUInt64();
                            string name = (desc.Description ?? string.Empty).Trim();
                            bool isPreferred = !string.IsNullOrWhiteSpace(preferredAdapterName) &&
                                               name.Contains(preferredAdapterName, StringComparison.OrdinalIgnoreCase);

                            if (isPreferred || (bestAdapter == IntPtr.Zero) || ded > bestDedicated)
                            {
                                SafeRelease(ref bestAdapter);
                                bestAdapter = pAdp;
                                pAdp = IntPtr.Zero;
                                bestDedicated = ded;
                                bestName = name;
                                bestLuid = desc.AdapterLuid;
                                if (isPreferred) break;
                            }
                        }
                    }
                    finally
                    {
                        SafeRelease(ref pAdp);
                    }
                }

                if (bestAdapter != IntPtr.Zero)
                {
                    Guid iid3 = IidIdxgiAdapter3;
                    if (V<FnQueryInterface>(bestAdapter, 0)(bestAdapter, ref iid3, out _adapter3) == 0 && _adapter3 != IntPtr.Zero)
                    {
                        _adapterName = bestName;
                        _adapterLuidFilter = bestLuid != 0 ? FormatDxgiLuidToken(bestLuid) : string.Empty;
                        _dedicatedVramGB = Math.Round(bestDedicated / (1024.0 * 1024.0 * 1024.0), 1);
                        _dxgiReady = true;
                    }
                    SafeRelease(ref bestAdapter);
                }
            }
            catch
            {
                _dxgiReady = false;
            }
        }
    }

    public VramSpilloverSnapshot Sample(int fallbackLocalUsedMB, double fallbackTotalVramGB, double liveStutterPct)
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                long localBudgetMB = 0;
                if (_dxgiReady && _adapter3 != IntPtr.Zero)
                {
                    try
                    {
                        // DXGI QueryVideoMemoryInfo::Budget is adapter-level OS budget; NEVER use its per-process CurrentUsage as system VRAM!
                        var queryMem = V<FnQueryVideoMemoryInfo>(_adapter3, 14);
                        if (queryMem(_adapter3, 0, DxgiMemorySegmentGroupLocal, out var localInfo) == 0 && localInfo.Budget > 0)
                        {
                            localBudgetMB = (long)(localInfo.Budget / (1024UL * 1024UL));
                        }
                    }
                    catch { }
                }

                long sysDedicatedMB = -1;
                long sysSharedMB = -1;
                if (_pdhReady && _pdhQuery != IntPtr.Zero)
                {
                    try
                    {
                        if (PdhCollectQueryData(_pdhQuery) == 0)
                        {
                            long dedBytes = ReadPdhCounterBytesForTargetLuid(_pdhDedicatedCounter);
                            long shrBytes = ReadPdhCounterBytesForTargetLuid(_pdhSharedCounter);
                            if (dedBytes >= 0) sysDedicatedMB = dedBytes / (1024L * 1024L);
                            if (shrBytes >= 0) sysSharedMB = shrBytes / (1024L * 1024L);
                        }
                    }
                    catch { }
                }

                if (localBudgetMB > 0 || sysDedicatedMB >= 0)
                {
                    long localUsedMB = Math.Max(sysDedicatedMB >= 0 ? sysDedicatedMB : 0, Math.Max(0, fallbackLocalUsedMB));
                    long nonLocalMB = sysSharedMB >= 0 ? sysSharedMB : 0;
                    double totalGb = _dedicatedVramGB > 0 ? _dedicatedVramGB : fallbackTotalVramGB;
                    if (localBudgetMB <= 0) localBudgetMB = (long)Math.Round(Math.Max(1.0, totalGb) * 1024.0 * 0.92);
                    return EvaluateSpillover(
                        string.IsNullOrWhiteSpace(_adapterName) ? "GPU" : _adapterName,
                        localUsedMB,
                        localBudgetMB,
                        nonLocalMB,
                        totalGb,
                        liveStutterPct);
                }
            }
        }

        // Pure fallback using GPU telemetry (ADLX/NVML)
        long budgetFallback = (long)Math.Round(Math.Max(1.0, fallbackTotalVramGB) * 1024.0 * 0.92);
        return EvaluateSpillover("GPU", Math.Max(0, fallbackLocalUsedMB), budgetFallback, 0, fallbackTotalVramGB, liveStutterPct);
    }

    /// <summary>
    /// Deterministic VRAM spillover classifier (100% unit-testable).
    /// Flags PCIe system-RAM spillover when local VRAM exceeds safe budget or shared non-local usage spikes.
    /// </summary>
    public static VramSpilloverSnapshot EvaluateSpillover(
        string adapterName,
        long localUsedMB,
        long localBudgetMB,
        long nonLocalSpilloverMB,
        double totalVramGB,
        double liveStutterPct,
        bool hasMeasuredUsage = true)
    {
        long safeBudget = localBudgetMB > 256 ? localBudgetMB : (long)Math.Round(Math.Max(1.0, totalVramGB) * 1024.0);
        if (!hasMeasuredUsage)
        {
            return new VramSpilloverSnapshot
            {
                IsLive = false,
                AdapterName = adapterName,
                LocalVramUsedMB = 0,
                LocalVramBudgetMB = safeBudget,
                NonLocalSpilloverMB = 0,
                LocalUsagePercent = 0,
                Severity = VramSpilloverSeverity.Ok,
                StatusBadge = "VRAM N/D",
                StatusDetail = $"Budget noto ({safeBudget} MB), ma utilizzo VRAM reale non misurato.",
                AdviceText = "Attendi telemetria VRAM live (PDH/NVML/ADLX)."
            };
        }
        double pct = safeBudget > 0 ? Math.Clamp((localUsedMB * 100.0) / safeBudget, 0.0, 100.0) : 0.0;

        VramSpilloverSeverity sev;
        string badge;
        string detail;
        string advice;

        if (pct >= 95.0 || nonLocalSpilloverMB >= 1536 || (pct >= 88.0 && nonLocalSpilloverMB >= 768 && liveStutterPct >= 3.0))
        {
            sev = VramSpilloverSeverity.Critical;
            badge = "⚠ VRAM SPILLOVER";
            detail = $"VRAM satura ({localUsedMB}/{safeBudget} MB • {pct:F0}%) con {nonLocalSpilloverMB} MB di swap su RAM di sistema via PCIe!";
            advice = "Riduci Texture Quality di 1 livello o abbassa VideoMemoryScale (0.75–0.80) e chiudi schede browser con accelerazione GPU.";
        }
        else if (pct >= 85.0 || nonLocalSpilloverMB >= 512)
        {
            sev = VramSpilloverSeverity.Warning;
            badge = "VRAM ALTA";
            detail = $"VRAM vicino al limite ({localUsedMB}/{safeBudget} MB • {pct:F0}% • PCIe Shared {nonLocalSpilloverMB} MB).";
            advice = "Margine VRAM ridotto: monitora eventuali micro-stutter in scene pesanti o abbassa Texture/Shadow cache.";
        }
        else
        {
            sev = VramSpilloverSeverity.Ok;
            badge = "VRAM OK";
            detail = $"VRAM sana ({localUsedMB}/{safeBudget} MB • {pct:F0}%) — nessuno spillover PCIe rilevato.";
            advice = "Tutto nella memoria dedicata ad alta banda della GPU.";
        }

        return new VramSpilloverSnapshot
        {
            IsLive = safeBudget > 0,
            AdapterName = adapterName,
            LocalVramUsedMB = localUsedMB,
            LocalVramBudgetMB = safeBudget,
            NonLocalSpilloverMB = nonLocalSpilloverMB,
            LocalUsagePercent = Math.Round(pct, 1),
            Severity = sev,
            StatusBadge = badge,
            StatusDetail = detail,
            AdviceText = advice
        };
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhDedicatedCounter = IntPtr.Zero;
                _pdhSharedCounter = IntPtr.Zero;
            }
            _pdhReady = false;
            SafeRelease(ref _adapter3);
            SafeRelease(ref _factory);
            _dxgiReady = false;
            _disposed = true;
        }
    }
}

/// <summary>
/// Performance-First VRAM Auto-Tuner Evaluator.
/// Measures real 3D FPS alongside GPU Hotspot temperature and Core Clock at every VRAM step so
/// thermal throttling or GPU Core downclock is distinguished from real memory throughput regressions
/// (such as GDDR6/GDDR6X silent error-correction retries). Halts cleanly before degrading real FPS.
/// </summary>
public sealed class VramAntiEccAnalyzer
{
    public double BaselineFps { get; private set; }
    public int BaselineCoreClockMHz { get; private set; }
    public double BestFps { get; private set; }
    public int BestVramMHz { get; private set; }
    public bool BestFastTiming { get; private set; }
    public int ConsecutiveNoGainSteps { get; private set; }
    private readonly int _backoffStepMHz;

    public VramAntiEccAnalyzer(int startingStockVramMHz, bool startingFastTiming, int backoffStepMHz = 25)
    {
        BestVramMHz = startingStockVramMHz;
        BestFastTiming = startingFastTiming;
        _backoffStepMHz = Math.Clamp(backoffStepMHz, 10, 150);
    }

    public void RecordBaseline(int stockVramMHz, bool stockFastTiming, double stockFps, int baselineCoreClockMHz = 0)
    {
        BaselineFps = Math.Max(1.0, stockFps);
        BaselineCoreClockMHz = Math.Max(0, baselineCoreClockMHz);
        BestFps = BaselineFps;
        BestVramMHz = stockVramMHz;
        BestFastTiming = stockFastTiming;
        ConsecutiveNoGainSteps = 0;
    }

    public VramAntiEccStepResult EvaluateStep(
        int testedVramMHz,
        bool testedFastTiming,
        double measuredFps,
        double stutterPct,
        int vramFloorMHz,
        int measuredCoreClockMHz = 0,
        double measuredHotspotTempC = 0,
        bool requireLiveSensors = false)
    {
        if (BaselineFps <= 0)
        {
            RecordBaseline(testedVramMHz, testedFastTiming, measuredFps, measuredCoreClockMHz);
            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = 0,
                DeltaFromPeakPct = 0,
                ShouldStop = false,
                RecommendedSafeVramMHz = testedVramMHz,
                RecommendedFastTiming = testedFastTiming,
                VerdictMessage = $"Baseline VRAM registrata: {testedVramMHz} MHz ({(testedFastTiming ? "Fast Timing" : "Default")}) = {measuredFps:F1} FPS."
            };
        }

        double deltaBasePct = ((measuredFps - BaselineFps) / BaselineFps) * 100.0;
        double deltaPeakPct = ((measuredFps - BestFps) / Math.Max(1.0, BestFps)) * 100.0;

        // P1-16: Reject missing Core Clock or Hotspot telemetry when live sensors are required!
        if (requireLiveSensors && (measuredCoreClockMHz < 500 || measuredHotspotTempC <= 10.0))
        {
            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
                DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
                EccRegressionDetected = false,
                ShouldStop = true,
                RecommendedSafeVramMHz = BestVramMHz,
                RecommendedFastTiming = BestFastTiming,
                VerdictMessage = $"⚠ Test VRAM interrotto a {testedVramMHz} MHz: sensori GPU obbligatori assenti (Core={measuredCoreClockMHz} MHz, Hotspot={measuredHotspotTempC:F0}°C). Mantengo {BestVramMHz} MHz."
            };
        }

        // 0. Guard against false-positive attribution using softcoded AutoTunerPolicy thresholds!
        var policy = ConfigCatalogService.Hardware.AutoTunerPolicy;
        bool thermalOrClockConfound = measuredHotspotTempC >= policy.VramThermalThrottleHotspotC ||
            (BaselineCoreClockMHz >= 500 && measuredCoreClockMHz >= 500 && (BaselineCoreClockMHz - measuredCoreClockMHz) >= policy.VramCoreClockDropConfoundMHz);
        if (thermalOrClockConfound)
        {
            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
                DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
                EccRegressionDetected = false,
                ShouldStop = true,
                RecommendedSafeVramMHz = BestVramMHz,
                RecommendedFastTiming = BestFastTiming,
                VerdictMessage = $"🌡 Test VRAM fermato a {testedVramMHz} MHz per variazione termica/Core Clock (Hotspot {measuredHotspotTempC:F0}°C, Core {measuredCoreClockMHz} vs base {BaselineCoreClockMHz} MHz — non attribuibile a errori VRAM). Mantengo {BestVramMHz} MHz."
            };
        }

        // 1. Real FPS drop >= 1.0% vs peak OR stutter >= 4.5% (with stable GPU Core Clock & safe temp): halt & back off!
        if (deltaPeakPct <= -1.0 || stutterPct >= 4.5)
        {
            int safeClock = Math.Max(vramFloorMHz, BestVramMHz - _backoffStepMHz);
            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
                DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
                EccRegressionDetected = true,
                ShouldStop = true,
                RecommendedSafeVramMHz = safeClock,
                RecommendedFastTiming = BestFastTiming,
                VerdictMessage = $"🛡 Calo FPS reale a {testedVramMHz} MHz ({deltaPeakPct:F1}% vs picco, stutter {stutterPct:F1}%, possibile correzione errori/instabilità VRAM) → rollback conservativo a {safeClock} MHz ({(BestFastTiming ? "Fast Timing" : "Default")})."
            };
        }

        // 2. Genuine improvement (>= +0.20% above previous best)
        if (deltaPeakPct >= 0.20)
        {
            BestFps = measuredFps;
            BestVramMHz = testedVramMHz;
            BestFastTiming = testedFastTiming;
            ConsecutiveNoGainSteps = 0;

            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
                DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
                ShouldStop = false,
                RecommendedSafeVramMHz = BestVramMHz,
                RecommendedFastTiming = BestFastTiming,
                VerdictMessage = $"✓ Guadagno FPS reale a {testedVramMHz} MHz: {measuredFps:F1} FPS ({deltaBasePct:+0.0;-0.0;0.0}% vs Stock)."
            };
        }

        // 3. Flat / plateau (no gain across 2 consecutive steps)
        ConsecutiveNoGainSteps++;
        if (ConsecutiveNoGainSteps >= 2)
        {
            return new VramAntiEccStepResult
            {
                TestedVramMHz = testedVramMHz,
                TestedFastTiming = testedFastTiming,
                MeasuredFps = Math.Round(measuredFps, 1),
                MeasuredStutterPct = Math.Round(stutterPct, 1),
                DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
                DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
                PlateauReached = true,
                ShouldStop = true,
                RecommendedSafeVramMHz = BestVramMHz,
                RecommendedFastTiming = BestFastTiming,
                VerdictMessage = $"🏆 Plateau FPS VRAM raggiunto a {testedVramMHz} MHz (2 step senza guadagno) → fermo al picco reale {BestVramMHz} MHz ({BestFps:F1} FPS)."
            };
        }

        return new VramAntiEccStepResult
        {
            TestedVramMHz = testedVramMHz,
            TestedFastTiming = testedFastTiming,
            MeasuredFps = Math.Round(measuredFps, 1),
            MeasuredStutterPct = Math.Round(stutterPct, 1),
            DeltaFromBaselinePct = Math.Round(deltaBasePct, 2),
            DeltaFromPeakPct = Math.Round(deltaPeakPct, 2),
            ShouldStop = false,
            RecommendedSafeVramMHz = BestVramMHz,
            RecommendedFastTiming = BestFastTiming,
            VerdictMessage = $"≈ Step neutro a {testedVramMHz} MHz ({measuredFps:F1} FPS, delta {deltaPeakPct:+0.0;-0.0;0.0}%) — verifica prossimo step."
        };
    }
}
