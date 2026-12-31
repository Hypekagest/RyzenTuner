using System.Runtime.InteropServices;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Official AMD ADLX (amdadlx64.dll) C-VTable COM Controller for Radeon RX 6000 / 7000 / 9000 (RDNA 2/3/4).
/// Verified live on AMD Radeon RX 6900 XT (RDNA 2):
/// - Acquires/sets/releases each manual tuning interface sequentially (GFX -> VRAM -> Power -> Fan)
///   so ADLX commits every parameter without overwriting internal snapshots.
/// - Immediately performs a fresh driver readback after every Apply or Reset so the UI always displays
///   the REAL active AMD Adrenalin driver targets (never fake success messages!).
/// </summary>
public sealed class AdlxGpuController : IDisposable
{
    private IntPtr _dll = IntPtr.Zero;
    private IntPtr _system = IntPtr.Zero;
    private IntPtr _gpu = IntPtr.Zero;
    private IntPtr _tuningSvc = IntPtr.Zero;
    private IntPtr _perfSvc = IntPtr.Zero;
    private FnTerminate? _terminate;
    private readonly object _sync = new();

    public bool IsAvailable => _system != IntPtr.Zero && _gpu != IntPtr.Zero && _tuningSvc != IntPtr.Zero;
    public string AdlxGpuName { get; private set; } = string.Empty;
    public int AdlxPciDeviceId { get; private set; }
    public string AdlxPnpString { get; private set; } = string.Empty;

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlxIntRange
    {
        public int MinValue;
        public int MaxValue;
        public int Step;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnQueryFullVersion(out ulong fullVersion);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnInitialize(ulong fullVersion, out IntPtr ppSystem);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnTerminate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnRelease(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnQueryInterface(IntPtr pThis, [MarshalAs(UnmanagedType.LPWStr)] string iid, out IntPtr ppOut);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetOutPtr(IntPtr pThis, out IntPtr ppOut);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint FnGetUInt(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnAt(IntPtr pThis, uint idx, out IntPtr ppItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGpuOp(IntPtr pThis, IntPtr pGpu);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGpuGetOutPtr(IntPtr pThis, IntPtr pGpu, out IntPtr ppOut);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGpuGetBool(IntPtr pThis, IntPtr pGpu, out byte val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetRange(IntPtr pThis, out AdlxIntRange range);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGet2Ranges(IntPtr pThis, out AdlxIntRange r1, out AdlxIntRange r2);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetInt(IntPtr pThis, out int val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetDouble(IntPtr pThis, out double val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetInt(IntPtr pThis, int val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetBool(IntPtr pThis, out byte val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetBool(IntPtr pThis, byte val);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetPtr(IntPtr pThis, IntPtr pArg);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnIsValidStates(IntPtr pThis, IntPtr pList, out int errIdx);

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
            try { V<FnRelease>(ptr, 1)(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }

    public AdlxGpuController(string? preferredAdapterName = null, int preferredPciDeviceId = 0)
    {
        TryInitialize(preferredAdapterName, preferredPciDeviceId);
    }

    private void TryInitialize(string? preferredAdapterName, int preferredPciDeviceId)
    {
        lock (_sync)
        {
            try
            {
                if (!NativeLibrary.TryLoad("amdadlx64.dll", typeof(AdlxGpuController).Assembly, DllImportSearchPath.System32, out _dll)) return;
                if (!NativeLibrary.TryGetExport(_dll, "ADLXQueryFullVersion", out IntPtr pQVer)) return;
                if (!NativeLibrary.TryGetExport(_dll, "ADLXInitialize", out IntPtr pInit)) return;
                if (!NativeLibrary.TryGetExport(_dll, "ADLXTerminate", out IntPtr pTerm)) return;

                var qVer = Marshal.GetDelegateForFunctionPointer<FnQueryFullVersion>(pQVer);
                var init = Marshal.GetDelegateForFunctionPointer<FnInitialize>(pInit);
                _terminate = Marshal.GetDelegateForFunctionPointer<FnTerminate>(pTerm);

                if (qVer(out ulong ver) != 0) return;
                int initRes = init(ver, out _system);
                if ((initRes != 0 && initRes != 2) || _system == IntPtr.Zero)
                {
                    _system = IntPtr.Zero;
                    return;
                }

                // IADLXSystemVtbl[1] = GetGPUs, [8] = GetGPUTuningServices
                if (V<FnGetOutPtr>(_system, 1)(_system, out IntPtr pGpuList) != 0 || pGpuList == IntPtr.Zero)
                {
                    CleanupLocked();
                    return;
                }

                try
                {
                    uint count = V<FnGetUInt>(pGpuList, 3)(pGpuList);
                    IntPtr firstSupported = IntPtr.Zero;
                    string firstName = string.Empty;
                    int firstDevId = 0;
                    string firstPnp = string.Empty;
                    IntPtr nameMatched = IntPtr.Zero;
                    string nameMatchedLabel = string.Empty;
                    int nameMatchedDevId = 0;
                    string nameMatchedPnp = string.Empty;
                    int supportedCount = 0;

                    for (uint i = 0; i < count; i++)
                    {
                        if (V<FnAt>(pGpuList, 11)(pGpuList, i, out IntPtr pCand) != 0 || pCand == IntPtr.Zero) continue;
                        string name = string.Empty;
                        string pnp = string.Empty;
                        if (V<FnGetOutPtr>(pCand, 7)(pCand, out IntPtr pName) == 0 && pName != IntPtr.Zero)
                            name = Marshal.PtrToStringAnsi(pName) ?? string.Empty;
                        if (V<FnGetOutPtr>(pCand, 9)(pCand, out IntPtr pPnp) == 0 && pPnp != IntPtr.Zero)
                            pnp = Marshal.PtrToStringAnsi(pPnp) ?? string.Empty;

                        int candDevId = ParseDevId(pnp);
                        var gen = RadeonGpuBridge.DetectRdnaGeneration(name, candDevId);
                        if (gen != RadeonRdnaGeneration.Unsupported)
                        {
                            supportedCount++;
                            // Priority 1: Exact PCI DeviceID match (prevents cross-GPU writes on multi-GPU systems!)
                            if (preferredPciDeviceId > 0 && candDevId == preferredPciDeviceId)
                            {
                                SafeRelease(ref firstSupported);
                                SafeRelease(ref nameMatched);
                                _gpu = pCand;
                                AdlxGpuName = name;
                                AdlxPciDeviceId = candDevId;
                                AdlxPnpString = pnp;
                                break;
                            }

                            // Priority 2: Exact/contains adapter name match
                            if (nameMatched == IntPtr.Zero &&
                                !string.IsNullOrWhiteSpace(preferredAdapterName) &&
                                name.Contains(preferredAdapterName, StringComparison.OrdinalIgnoreCase))
                            {
                                nameMatched = pCand;
                                nameMatchedLabel = name;
                                nameMatchedDevId = candDevId;
                                nameMatchedPnp = pnp;
                                continue;
                            }

                            if (firstSupported == IntPtr.Zero)
                            {
                                firstSupported = pCand;
                                firstName = name;
                                firstDevId = candDevId;
                                firstPnp = pnp;
                            }
                            else
                            {
                                SafeRelease(ref pCand);
                            }
                        }
                        else
                        {
                            SafeRelease(ref pCand);
                        }
                    }

                    if (_gpu == IntPtr.Zero && nameMatched != IntPtr.Zero)
                    {
                        SafeRelease(ref firstSupported);
                        _gpu = nameMatched;
                        AdlxGpuName = nameMatchedLabel;
                        AdlxPciDeviceId = nameMatchedDevId;
                        AdlxPnpString = nameMatchedPnp;
                    }
                    else if (_gpu == IntPtr.Zero && firstSupported != IntPtr.Zero && supportedCount == 1)
                    {
                        // Single supported discrete Radeon GPU on system -> unambiguous match
                        _gpu = firstSupported;
                        AdlxGpuName = firstName;
                        AdlxPciDeviceId = firstDevId;
                        AdlxPnpString = firstPnp;
                    }
                    else
                    {
                        // Multi-GPU ambiguity with neither PCI DevID nor adapter name matching -> fail closed!
                        SafeRelease(ref firstSupported);
                        SafeRelease(ref nameMatched);
                    }
                }
                finally
                {
                    SafeRelease(ref pGpuList);
                }

                if (_gpu == IntPtr.Zero)
                {
                    CleanupLocked();
                    return;
                }

                if (V<FnGetOutPtr>(_system, 8)(_system, out _tuningSvc) != 0 || _tuningSvc == IntPtr.Zero)
                {
                    CleanupLocked();
                    return;
                }

                // IADLXSystemVtbl[9] = GetPerformanceMonitoringServices (for real live TBP/Power, Voltage, Fan RPM, Clocks, Temps!)
                V<FnGetOutPtr>(_system, 9)(_system, out _perfSvc);
            }
            catch
            {
                CleanupLocked();
            }
        }
    }

    private static int ParseDevId(string pnp)
    {
        var m = System.Text.RegularExpressions.Regex.Match(pnp ?? string.Empty, @"DEV_([0-9A-Fa-f]{4})");
        return m.Success && int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int id) ? id : 0;
    }

    /// <summary>
    /// Reads the REAL active tuning targets and VBIOS hardware ranges directly from AMD Adrenalin via ADLX.
    /// </summary>
    public RadeonDriverReadback ReadDriverState()
    {
        lock (_sync)
        {
            if (!IsAvailable)
            {
                return new RadeonDriverReadback { IsAvailable = false, Summary = "ADLX non disponibile (solo modalità XML)." };
            }

            // Start from explicit unknown/zero values + per-block validity flags so failed driver queries
            // are NEVER presented as real live hardware data!
            int minClk = 0, maxClk = 0, volt = 0, vramClk = 0, vramTiming = 0, pl = 0;
            int minClkLo = 500, minClkHi = 3000, maxClkLo = 500, maxClkHi = 3000;
            int voltLo = 825, voltHi = 1200, vramLo = 1500, vramHi = 2750, plLo = -10, plHi = 15;
            int fanSpdLo = 20, fanSpdHi = 100, fanTmpLo = 25, fanTmpHi = 100;
            bool zeroRpm = false, zeroRpmSup = false, isAtFactory = true, hasFanCurve = false;
            bool gotGfx = false, gotVram = false, gotPower = false, gotFan = false;
            var fanPoints = new List<RadeonFanCurvePoint>();

            try
            {
                if (V<FnGpuGetBool>(_tuningSvc, 4)(_tuningSvc, _gpu, out byte fac) == 0)
                    isAtFactory = fac != 0;

                // 1. GFX
                IntPtr pRaw = IntPtr.Zero, pIfc = IntPtr.Zero;
                if (V<FnGpuGetOutPtr>(_tuningSvc, 14)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualGraphicsTuning2", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            if (V<FnGetRange>(pIfc, 3)(pIfc, out var rMin) == 0) { minClkLo = rMin.MinValue; minClkHi = rMin.MaxValue; }
                            int rGetMin = V<FnGetInt>(pIfc, 4)(pIfc, out minClk);
                            if (V<FnGetRange>(pIfc, 6)(pIfc, out var rMax) == 0) { maxClkLo = rMax.MinValue; maxClkHi = rMax.MaxValue; }
                            int rGetMax = V<FnGetInt>(pIfc, 7)(pIfc, out maxClk);
                            if (V<FnGetRange>(pIfc, 9)(pIfc, out var rVlt) == 0) { voltLo = rVlt.MinValue; voltHi = rVlt.MaxValue; }
                            int rGetVolt = V<FnGetInt>(pIfc, 10)(pIfc, out volt);
                            gotGfx = rGetMax == 0 && rGetVolt == 0 && (rGetMin == 0 || maxClkLo < 0 || maxClkHi <= 1200);
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 2. VRAM
                if (V<FnGpuGetOutPtr>(_tuningSvc, 15)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualVRAMTuning2", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            if (V<FnGetRange>(pIfc, 7)(pIfc, out var rVr) == 0) { vramLo = rVr.MinValue; vramHi = rVr.MaxValue; }
                            int rGetVram = V<FnGetInt>(pIfc, 8)(pIfc, out vramClk);
                            V<FnGetInt>(pIfc, 5)(pIfc, out vramTiming);
                            gotVram = rGetVram == 0;
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 3. POWER
                if (V<FnGpuGetOutPtr>(_tuningSvc, 17)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualPowerTuning", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            if (V<FnGetRange>(pIfc, 3)(pIfc, out var rPl) == 0) { plLo = rPl.MinValue; plHi = rPl.MaxValue; }
                            gotPower = V<FnGetInt>(pIfc, 4)(pIfc, out pl) == 0;
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 4. FAN
                if (V<FnGpuGetOutPtr>(_tuningSvc, 16)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualFanTuning", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            if (V<FnGet2Ranges>(pIfc, 3)(pIfc, out var rSpd, out var rTmp) == 0)
                            {
                                fanSpdLo = rSpd.MinValue; fanSpdHi = rSpd.MaxValue;
                                fanTmpLo = rTmp.MinValue; fanTmpHi = rTmp.MaxValue;
                                gotFan = true;
                            }
                            if (V<FnGetBool>(pIfc, 8)(pIfc, out byte zSup) == 0) zeroRpmSup = zSup != 0;
                            if (zeroRpmSup && V<FnGetBool>(pIfc, 9)(pIfc, out byte zCur) == 0)
                            {
                                zeroRpm = zCur != 0;
                                gotFan = true;
                            }

                            if (V<FnGetOutPtr>(pIfc, 4)(pIfc, out IntPtr pStates) == 0 && pStates != IntPtr.Zero)
                            {
                                try
                                {
                                    uint n = V<FnGetUInt>(pStates, 3)(pStates);
                                    for (uint i = 0; i < n && i < 5; i++)
                                    {
                                        if (V<FnAt>(pStates, 11)(pStates, i, out IntPtr pSt) == 0 && pSt != IntPtr.Zero)
                                        {
                                            try
                                            {
                                                V<FnGetInt>(pSt, 5)(pSt, out int t);
                                                V<FnGetInt>(pSt, 3)(pSt, out int s);
                                                fanPoints.Add(new RadeonFanCurvePoint { TempC = t, FanPercent = s });
                                            }
                                            finally { SafeRelease(ref pSt); }
                                        }
                                    }
                                    hasFanCurve = fanPoints.Count >= 5;
                                    if (hasFanCurve) gotFan = true;
                                }
                                finally { SafeRelease(ref pStates); }
                            }
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }
            }
            catch { }

            bool anyValid = gotGfx || gotVram || gotPower || gotFan;
            if (!anyValid)
            {
                return new RadeonDriverReadback
                {
                    IsAvailable = false,
                    PciDeviceId = AdlxPciDeviceId,
                    GpuUniqueId = AdlxPnpString,
                    Summary = "Lettura ADLX fallita su tutti i sottosistemi (GFX/VRAM/Power/Fan non disponibili)."
                };
            }

            string fanText = fanPoints.Count >= 5
                ? $"Fan 5pt: {fanPoints[0].TempC}°C/{fanPoints[0].FanPercent}% → {fanPoints[4].TempC}°C/{fanPoints[4].FanPercent}%"
                : (gotFan ? "Fan Stock" : "Fan N/D");

            bool isCoreOffset = gotGfx && (maxClkLo < 0 || maxClkHi <= 1200);
            string coreSummary = !gotGfx
                ? "Core N/D"
                : (isCoreOffset
                    ? $"Core Offset {maxClk:+#;-#;0} MHz @ {volt:+#;-#;0} mV"
                    : $"Core {minClk}–{maxClk} MHz @ {volt} mV");
            string vramSummary = gotVram
                ? $"VRAM Target {vramClk} MHz (Fast Timing {(vramTiming > 0 ? "ON" : "Default")})"
                : "VRAM N/D";
            string plSummary = gotPower ? $"PL {pl:+#;-#;0}%" : "PL N/D";

            return new RadeonDriverReadback
            {
                IsAvailable = true,
                HasGfxReadback = gotGfx,
                HasVramReadback = gotVram,
                HasPowerReadback = gotPower,
                HasFanReadback = gotFan,
                PciDeviceId = AdlxPciDeviceId,
                GpuUniqueId = AdlxPnpString,
                IsAtFactory = isAtFactory,
                MinCoreClockMHz = minClk,
                MaxCoreClockMHz = maxClk,
                CoreVoltageMv = volt,
                VramClockMHz = vramClk,
                VramFastTiming = vramTiming == 1 || vramTiming == 2,
                PowerLimitPercent = pl,
                ZeroRpmSupported = zeroRpmSup,
                ZeroRpmEnabled = zeroRpm,
                HasFanCurve = hasFanCurve,
                FanCurvePoints = fanPoints,
                HwMinCoreLo = minClkLo,
                HwMinCoreHi = minClkHi,
                HwMaxCoreLo = maxClkLo,
                HwMaxCoreHi = maxClkHi,
                HwVoltageLo = voltLo,
                HwVoltageHi = voltHi,
                HwVramLo = vramLo,
                HwVramHi = vramHi,
                HwPowerLimitLo = plLo,
                HwPowerLimitHi = plHi,
                HwFanSpeedLo = fanSpdLo,
                HwFanSpeedHi = fanSpdHi,
                HwFanTempLo = fanTmpLo,
                HwFanTempHi = fanTmpHi,
                Summary = $"Driver ADLX Attivo ({(isAtFactory ? "STOCK" : "CUSTOM LIVE")}): {coreSummary} • {vramSummary} • {plSummary} • Zero-RPM {(zeroRpm ? "ON" : "OFF")} • {fanText}"
            };
        }
    }

    /// <summary>
    /// Applies ALL GPU settings LIVE via ADLX sequentially (GFX -> VRAM -> Power -> Fan),
    /// then reads back the real active driver state to verify persistence!
    /// </summary>
    public (SmuApplyResult Result, RadeonDriverReadback Readback) ApplyProfileLive(RadeonTuningProfile profile, RadeonGpuSafetyEnvelope env)
    {
        lock (_sync)
        {
            if (!IsAvailable)
            {
                return (new SmuApplyResult { Success = false, SimulatedOnly = true, Message = "AMD ADLX non disponibile." }, new RadeonDriverReadback());
            }

            var rbBefore = ReadDriverState();
            var safe = RadeonGpuBridge.ClampProfile(profile, env, rbBefore);

            var applied = new List<string>();
            var failed = new List<string>();
            int? expMax = null, expMin = null, expVolt = null, expVram = null, expPl = null;
            bool? expFastTiming = null, expZeroRpm = null;

            try
            {
                // 1. GFX (Min / Max Clock + Voltage) — acquire -> set -> release
                IntPtr pRaw = IntPtr.Zero, pIfc = IntPtr.Zero;
                if (V<FnGpuGetOutPtr>(_tuningSvc, 14)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualGraphicsTuning2", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            // Strict intersection between Safety Envelope and live ADLX hardware ranges:
                            // if the intersection is empty (e.g. inverted or mismatched offset vs absolute ranges), reject explicitly!
                            int envCoreLo = rbBefore.UsesCoreClockOffsetMHz ? -300 : env.MinCoreClockMHz;
                            int envCoreHi = rbBefore.UsesCoreClockOffsetMHz ? 300 : env.HardMaxCoreClockMHz;
                            if (!rbBefore.HasGfxReadback ||
                                !RadeonGpuBridge.TryIntersectRange(envCoreLo, envCoreHi, rbBefore.HwMaxCoreLo, rbBefore.HwMaxCoreHi, out int maxLo, out int maxHi))
                            {
                                failed.Add("CoreRangeEmptyIntersection");
                            }
                            else
                            {
                                int targetMax = Math.Clamp(safe.MaxCoreClockMHz, maxLo, maxHi);
                                int targetMin = rbBefore.UsesCoreClockOffsetMHz
                                    ? (RadeonGpuBridge.TryIntersectRange(-300, 300, rbBefore.HwMinCoreLo, rbBefore.HwMinCoreHi, out int minLoOff, out int minHiOff)
                                        ? Math.Clamp(safe.MinCoreClockMHz, minLoOff, minHiOff)
                                        : 0)
                                    : (RadeonGpuBridge.TryIntersectRange(500, Math.Max(500, targetMax - 100), rbBefore.HwMinCoreLo, rbBefore.HwMinCoreHi, out int minLoAbs, out int minHiAbs)
                                        ? Math.Clamp(safe.MinCoreClockMHz, minLoAbs, minHiAbs)
                                        : rbBefore.HwMinCoreLo);

                                bool canApplyVoltage = RadeonGpuBridge.TryIntersectRange(env.MinSafeVoltageMv, env.MaxSafeVoltageMv, rbBefore.HwVoltageLo, rbBefore.HwVoltageHi, out int vLo, out int vHi);
                                if (env.UsesVoltageOffsetMv != rbBefore.UsesVoltageOffsetMvFromHw)
                                {
                                    canApplyVoltage = false;
                                }
                                int targetVolt = canApplyVoltage ? Math.Clamp(safe.CoreVoltageOrOffsetMv, vLo, vHi) : 0;

                                if (rbBefore.UsesCoreClockOffsetMHz)
                                {
                                    expMax = targetMax;
                                    if (V<FnSetInt>(pIfc, 8)(pIfc, targetMax) == 0) applied.Add($"CoreOffset {targetMax:+#;-#;0}MHz"); else failed.Add("CoreOffset");
                                }
                                else if (targetMax >= rbBefore.MinCoreClockMHz)
                                {
                                    expMax = targetMax;
                                    expMin = targetMin;
                                    if (V<FnSetInt>(pIfc, 8)(pIfc, targetMax) == 0) applied.Add($"Max {targetMax}MHz"); else failed.Add("CoreMax");
                                    if (V<FnSetInt>(pIfc, 5)(pIfc, targetMin) == 0) applied.Add($"Min {targetMin}MHz"); else failed.Add("CoreMin");
                                }
                                else
                                {
                                    expMin = targetMin;
                                    expMax = targetMax;
                                    if (V<FnSetInt>(pIfc, 5)(pIfc, targetMin) == 0) applied.Add($"Min {targetMin}MHz"); else failed.Add("CoreMin");
                                    if (V<FnSetInt>(pIfc, 8)(pIfc, targetMax) == 0) applied.Add($"Max {targetMax}MHz"); else failed.Add("CoreMax");
                                }

                                if (canApplyVoltage)
                                {
                                    expVolt = targetVolt;
                                    if (V<FnSetInt>(pIfc, 11)(pIfc, targetVolt) == 0) applied.Add($"Volt {targetVolt}mV"); else failed.Add("Voltage");
                                }
                                else
                                {
                                    // P1-13: Never silently omit requested voltage when driver range/type is incompatible!
                                    failed.Add("Voltage(incompatibile/non esposto)");
                                }
                            }
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 2. VRAM (Max Clock + Fast Timing) — acquire -> set -> release
                if (V<FnGpuGetOutPtr>(_tuningSvc, 15)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualVRAMTuning2", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            // P1-13: Verify valid driver VRAM range BEFORE clamping/writing!
                            if (!rbBefore.HasVramReadback || rbBefore.HwVramHi <= rbBefore.HwVramLo)
                            {
                                failed.Add("VRAM(range driver assente)");
                            }
                            else
                            {
                                int targetVram = RadeonGpuBridge.SafeClamp(safe.VramClockMHz, rbBefore.HwVramLo, rbBefore.HwVramHi);
                                expVram = targetVram;
                                if (V<FnSetInt>(pIfc, 9)(pIfc, targetVram) == 0) applied.Add($"VRAM {targetVram}MHz"); else failed.Add("VRAM");
                            }

                            if (V<FnGetBool>(pIfc, 3)(pIfc, out byte supTim) == 0 && supTim != 0)
                            {
                                int timMode = safe.VramFastTiming ? 1 : 0; // 1 = MEMORYTIMING_FAST_TIMING, 0 = DEFAULT
                                expFastTiming = safe.VramFastTiming;
                                if (V<FnSetInt>(pIfc, 6)(pIfc, timMode) == 0) applied.Add(safe.VramFastTiming ? "FastTiming ON" : "Timing Default");
                                else failed.Add("FastTiming");
                            }
                            else if (safe.VramFastTiming)
                            {
                                // P1-13: Requested FastTiming ON when not exposed by driver MUST be flagged!
                                failed.Add("FastTiming(non esposto)");
                            }
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 3. POWER LIMIT — acquire -> set -> release
                if (V<FnGpuGetOutPtr>(_tuningSvc, 17)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualPowerTuning", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            int targetPl = RadeonGpuBridge.SafeClamp(safe.PowerLimitPercent, rbBefore.HwPowerLimitLo, rbBefore.HwPowerLimitHi);
                            expPl = targetPl;
                            if (V<FnSetInt>(pIfc, 5)(pIfc, targetPl) == 0) applied.Add($"PL {targetPl:+#;-#;0}%"); else failed.Add("PowerLimit");
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }

                // 4. FAN (Zero-RPM + Fixed Speed OR Custom 5-Point Curve) — acquire -> set -> release
                if (V<FnGpuGetOutPtr>(_tuningSvc, 16)(_tuningSvc, _gpu, out pRaw) == 0 && pRaw != IntPtr.Zero)
                {
                    try
                    {
                        if (V<FnQueryInterface>(pRaw, 2)(pRaw, "IADLXManualFanTuning", out pIfc) == 0 && pIfc != IntPtr.Zero)
                        {
                            bool desiredZeroRpm = !safe.FixedFanSpeedEnabled && safe.ZeroRpmEnabled;
                            if (rbBefore.ZeroRpmSupported)
                            {
                                expZeroRpm = desiredZeroRpm;
                                if (V<FnSetBool>(pIfc, 10)(pIfc, (byte)(desiredZeroRpm ? 1 : 0)) == 0)
                                    applied.Add($"ZeroRPM {(desiredZeroRpm ? "ON" : "OFF")}");
                                else
                                    failed.Add("ZeroRPM");
                            }

                            if (safe.FixedFanSpeedEnabled || (safe.CustomFanCurveEnabled && safe.FanTempsC.Length >= 5 && safe.FanSpeedsPct.Length >= 5))
                            {
                                if (V<FnGetOutPtr>(pIfc, 4)(pIfc, out IntPtr pStates) == 0 && pStates != IntPtr.Zero)
                                {
                                    try
                                    {
                                        uint n = V<FnGetUInt>(pStates, 3)(pStates);
                                        int fanSpdLo = Math.Min(rbBefore.HwFanSpeedLo, rbBefore.HwFanSpeedHi);
                                        int fanSpdHi = Math.Max(rbBefore.HwFanSpeedLo, rbBefore.HwFanSpeedHi);
                                        int fanTempLo = Math.Min(rbBefore.HwFanTempLo, rbBefore.HwFanTempHi);
                                        int fanTempHi = Math.Max(rbBefore.HwFanTempLo, rbBefore.HwFanTempHi);
                                        int fixedSpd = RadeonGpuBridge.SafeClamp(safe.FixedFanSpeedPercent, fanSpdLo, fanSpdHi);
                                        int[] flatTemps = { 30, 45, 60, 75, 90 };
                                        int prevT = fanTempLo;
                                        int prevS = fanSpdLo;

                                        for (uint i = 0; i < n && i < 5; i++)
                                        {
                                            int rawT = safe.FixedFanSpeedEnabled ? flatTemps[i] : safe.FanTempsC[i];
                                            int rawS = safe.FixedFanSpeedEnabled ? fixedSpd : safe.FanSpeedsPct[i];
                                            int minT = prevT + (i == 0 ? 0 : 1);
                                            int maxT = Math.Max(minT, fanTempHi - (int)(4 - i));
                                            int t = RadeonGpuBridge.SafeClamp(rawT, minT, maxT);
                                            int s = RadeonGpuBridge.SafeClamp(rawS, prevS, Math.Max(prevS, fanSpdHi));
                                            prevT = t;
                                            prevS = s;

                                            if (V<FnAt>(pStates, 11)(pStates, i, out IntPtr pSt) == 0 && pSt != IntPtr.Zero)
                                            {
                                                try
                                                {
                                                    V<FnSetInt>(pSt, 6)(pSt, t);
                                                    V<FnSetInt>(pSt, 4)(pSt, s);
                                                }
                                                finally { SafeRelease(ref pSt); }
                                            }
                                        }

                                        if (V<FnIsValidStates>(pIfc, 6)(pIfc, pStates, out int errIdx) == 0 &&
                                            V<FnSetPtr>(pIfc, 7)(pIfc, pStates) == 0)
                                        {
                                            applied.Add(safe.FixedFanSpeedEnabled ? $"Ventola Fissa {fixedSpd}%" : "Curva Ventole 5pt");
                                        }
                                        else
                                        {
                                            failed.Add($"FanCurve(idx={errIdx})");
                                        }
                                    }
                                    finally { SafeRelease(ref pStates); }
                                }
                            }
                        }
                    }
                    finally { SafeRelease(ref pIfc); SafeRelease(ref pRaw); }
                }
            }
            catch (Exception ex)
            {
                var rbErr = ReadDriverState();
                return (new SmuApplyResult { Success = false, Message = $"Errore ADLX: {ex.Message}" }, rbErr);
            }

            // Fresh readback directly from AMD Adrenalin driver + strict parameter-by-parameter verification!
            var rbAfter = ReadDriverState();
            var mismatches = VerifyReadbackMatchesTargets(
                rbAfter,
                rbBefore.UsesCoreClockOffsetMHz,
                expMax,
                expMin,
                expVolt,
                expVram,
                expFastTiming,
                expPl,
                expZeroRpm);

            bool verified = applied.Count > 0 && failed.Count == 0 && mismatches.Count == 0;
            string noteIdle = rbAfter.VramClockMHz > 2000
                ? " (Nota: in idle il sensore VRAM può scendere per risparmio energetico, ma sale al target sotto carico 3D!)"
                : string.Empty;

            string msg;
            if (verified)
            {
                string coreDisp = rbAfter.UsesCoreClockOffsetMHz
                    ? $"Core Offset {rbAfter.MaxCoreClockMHz:+#;-#;0} MHz @ {rbAfter.CoreVoltageMv:+#;-#;0} mV"
                    : $"Core {rbAfter.MinCoreClockMHz}–{rbAfter.MaxCoreClockMHz} MHz @ {rbAfter.CoreVoltageMv} mV";
                msg = $"✓ ADLX LIVE VERIFICATO ({AdlxGpuName}): {coreDisp} • VRAM Target {rbAfter.VramClockMHz} MHz (Fast Timing {(rbAfter.VramFastTiming ? "ON" : "Default")}) • PL {rbAfter.PowerLimitPercent:+#;-#;0}% • Zero-RPM {(rbAfter.ZeroRpmEnabled ? "ON" : "OFF")}.{noteIdle}";
            }
            else
            {
                var reasons = new List<string>();
                if (failed.Count > 0) reasons.Add($"rifiutati: {string.Join(", ", failed)}");
                if (mismatches.Count > 0) reasons.Add($"mismatch readback: {string.Join(", ", mismatches)}");
                if (reasons.Count == 0) reasons.Add("nessun parametro applicato");
                msg = $"⚠ ADLX apply parziale/non verificato su {AdlxGpuName} ({string.Join(" | ", reasons)}).";
            }

            return (new SmuApplyResult { Success = verified, SimulatedOnly = false, Message = msg }, rbAfter);
        }
    }

    /// <summary>
    /// Compares every requested GPU tuning parameter against the fresh ADLX driver readback.
    /// Returns an empty list ONLY when all attempted parameters match the live driver state within step tolerance.
    /// </summary>
    public static List<string> VerifyReadbackMatchesTargets(
        RadeonDriverReadback readback,
        bool coreOffsetMode,
        int? expectedMaxCoreMHz,
        int? expectedMinCoreMHz,
        int? expectedVoltageMv,
        int? expectedVramMHz,
        bool? expectedFastTiming,
        int? expectedPowerLimitPct,
        bool? expectedZeroRpm)
    {
        var mismatches = new List<string>();
        if (!readback.IsAvailable)
        {
            mismatches.Add("Readback ADLX non disponibile");
            return mismatches;
        }

        const int clockTolMHz = 10;
        const int voltTolMv = 10;

        if ((expectedMaxCoreMHz.HasValue || expectedMinCoreMHz.HasValue || expectedVoltageMv.HasValue) && !readback.HasGfxReadback)
        {
            mismatches.Add("Readback GFX non valido/assente");
        }
        else
        {
            if (expectedMaxCoreMHz.HasValue && Math.Abs(readback.MaxCoreClockMHz - expectedMaxCoreMHz.Value) > clockTolMHz)
                mismatches.Add($"{(coreOffsetMode ? "CoreOffset" : "CoreMax")} atteso={expectedMaxCoreMHz.Value} letto={readback.MaxCoreClockMHz}");

            if (!coreOffsetMode && expectedMinCoreMHz.HasValue && Math.Abs(readback.MinCoreClockMHz - expectedMinCoreMHz.Value) > clockTolMHz)
                mismatches.Add($"CoreMin atteso={expectedMinCoreMHz.Value} letto={readback.MinCoreClockMHz}");

            if (expectedVoltageMv.HasValue && Math.Abs(readback.CoreVoltageMv - expectedVoltageMv.Value) > voltTolMv)
                mismatches.Add($"Volt atteso={expectedVoltageMv.Value} letto={readback.CoreVoltageMv}");
        }

        if ((expectedVramMHz.HasValue || expectedFastTiming.HasValue) && !readback.HasVramReadback)
        {
            mismatches.Add("Readback VRAM non valido/assente");
        }
        else
        {
            if (expectedVramMHz.HasValue && Math.Abs(readback.VramClockMHz - expectedVramMHz.Value) > clockTolMHz)
                mismatches.Add($"VRAM atteso={expectedVramMHz.Value} letto={readback.VramClockMHz}");

            if (expectedFastTiming.HasValue && readback.VramFastTiming != expectedFastTiming.Value)
                mismatches.Add($"FastTiming atteso={expectedFastTiming.Value} letto={readback.VramFastTiming}");
        }

        if (expectedPowerLimitPct.HasValue)
        {
            if (!readback.HasPowerReadback)
                mismatches.Add("Readback PowerLimit non valido/assente");
            else if (readback.PowerLimitPercent != expectedPowerLimitPct.Value)
                mismatches.Add($"PL atteso={expectedPowerLimitPct.Value}% letto={readback.PowerLimitPercent}%");
        }

        if (expectedZeroRpm.HasValue && readback.ZeroRpmSupported)
        {
            if (!readback.HasFanReadback)
                mismatches.Add("Readback Fan/ZeroRPM non valido/assente");
            else if (readback.ZeroRpmEnabled != expectedZeroRpm.Value)
                mismatches.Add($"ZeroRPM atteso={expectedZeroRpm.Value} letto={readback.ZeroRpmEnabled}");
        }

        return mismatches;
    }

    public (SmuApplyResult Result, RadeonDriverReadback Readback) ResetToFactoryLive()
    {
        lock (_sync)
        {
            if (!IsAvailable)
            {
                return (new SmuApplyResult { Success = false, SimulatedOnly = true, Message = "ADLX non disponibile." }, new RadeonDriverReadback());
            }

            try
            {
                int res = V<FnGpuOp>(_tuningSvc, 5)(_tuningSvc, _gpu);
                var rb = ReadDriverState();
                return (new SmuApplyResult
                {
                    Success = res == 0,
                    SimulatedOnly = false,
                    Message = res == 0
                        ? $"✓ GPU {AdlxGpuName} ripristinata LIVE a Stock (ADLX Factory Reset): Core {rb.MinCoreClockMHz}–{rb.MaxCoreClockMHz} MHz @ {rb.CoreVoltageMv} mV • VRAM {rb.VramClockMHz} MHz • PL {rb.PowerLimitPercent:+#;-#;0}%."
                        : $"ADLX ResetToFactory ha restituito codice {res}."
                }, rb);
            }
            catch (Exception ex)
            {
                return (new SmuApplyResult { Success = false, Message = $"Errore ADLX Reset: {ex.Message}" }, ReadDriverState());
            }
        }
    }

    /// <summary>
    /// Reads real-time live GPU sensors directly from AMD ADLX IADLXPerformanceMonitoringServices::GetCurrentGPUMetrics.
    /// Verified live on RX 6900 XT (fixes 0W TBP, 0 mV voltage, and fan RPM on modern Adrenalin drivers!).
    /// </summary>
    public RadeonGpuLiveTelemetry? ReadLiveGpuMetrics(bool zeroRpmEnabled = false)
    {
        lock (_sync)
        {
            if (_perfSvc == IntPtr.Zero || _gpu == IntPtr.Zero) return null;

            IntPtr pMet = IntPtr.Zero;
            try
            {
                // IADLXPerformanceMonitoringServicesVtbl[18] = GetCurrentGPUMetrics
                if (V<FnGpuGetOutPtr>(_perfSvc, 18)(_perfSvc, _gpu, out pMet) != 0 || pMet == IntPtr.Zero)
                    return null;

                int rUsage = V<FnGetDouble>(pMet, 4)(pMet, out double usage);
                int rClk = V<FnGetInt>(pMet, 5)(pMet, out int gfxClk);
                int rVram = V<FnGetInt>(pMet, 6)(pMet, out int vramClk);
                int rEdge = V<FnGetDouble>(pMet, 7)(pMet, out double edge);
                int rHot = V<FnGetDouble>(pMet, 8)(pMet, out double hot);
                int rPwr = V<FnGetDouble>(pMet, 9)(pMet, out double gpuPwr);
                int rTbp = V<FnGetDouble>(pMet, 10)(pMet, out double tbp);
                int rFan = V<FnGetInt>(pMet, 11)(pMet, out int fanRpm);
                int rVramUsed = V<FnGetInt>(pMet, 12)(pMet, out int vramUsedMb);
                int rVolt = V<FnGetInt>(pMet, 13)(pMet, out int voltMv);

                double powerW = (rTbp == 0 && tbp > 0.1) ? tbp : (rPwr == 0 && gpuPwr >= 0 ? gpuPwr : 0);
                double edgeC = (rEdge == 0 && edge > 10) ? edge : 0;
                // NEVER substitute Edge temperature when Hotspot sensor is unavailable (would fabricate ΔT = 0°C!)
                double hotC = (rHot == 0 && hot > 10) ? hot : 0;
                double delta = (hotC > 10 && edgeC > 10) ? Math.Max(0, hotC - edgeC) : 0;
                var (pasteText, pasteHex) = RadeonGpuBridge.EvaluateThermalPasteHealth(delta, hotC);

                return new RadeonGpuLiveTelemetry
                {
                    IsLiveData = true,
                    CoreClockMHz = rClk == 0 ? Math.Max(0, gfxClk) : 0,
                    MemoryClockMHz = rVram == 0 ? Math.Max(0, vramClk) : 0,
                    CoreVoltageMv = rVolt == 0 ? Math.Max(0, voltMv) : 0,
                    EdgeTempC = edgeC,
                    HotspotTempC = hotC,
                    BoardPowerWatts = Math.Round(powerW, 1),
                    FanRpm = rFan == 0 ? Math.Max(0, fanRpm) : 0,
                    FanPercent = 0,
                    VramUsedMB = rVramUsed == 0 ? Math.Max(0, vramUsedMb) : 0,
                    GpuLoadPercent = rUsage == 0 ? Math.Clamp((int)Math.Round(usage), 0, 100) : 0,
                    CurrentFps = 0,
                    ThermalPasteHealth = pasteText,
                    ThermalPasteColorHex = pasteHex,
                    SourceLabel = (rFan == 0 && fanRpm == 0 && zeroRpmEnabled) ? "AMD ADLX Live (Zero-RPM)" : "AMD ADLX Live"
                };
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeRelease(ref pMet);
            }
        }
    }

    private void CleanupLocked()
    {
        SafeRelease(ref _perfSvc);
        SafeRelease(ref _tuningSvc);
        SafeRelease(ref _gpu);
        _system = IntPtr.Zero;
        if (_terminate != null)
        {
            try { _terminate(); } catch { }
            _terminate = null;
        }
        // NOTE: Intentionally do NOT call NativeLibrary.Free(_dll) on amdadlx64.dll!
        // AMD ADLX spawns internal C++ runtime threads/callbacks; unloading the DLL during
        // process teardown can trigger ucrtbase.dll 0xc0000409 (__fastfail). Letting Windows
        // release the loaded module cleanly at process exit prevents native shutdown crashes.
        _dll = IntPtr.Zero;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            CleanupLocked();
        }
    }
}
