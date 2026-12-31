using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Native zero-dependency NVIDIA GPU Telemetry &amp; Safe Tuning Bridge using official
/// NVIDIA NVML (nvml.dll) + optional NVAPI Tachometer (nvapi64.dll) loaded strictly
/// from trusted system paths (System32 / Program Files\NVIDIA Corporation\NVSMI).
/// Supports GTX 1000 (Pascal) through RTX 2000/3000/4000 and RTX 5000 (Blackwell).
/// </summary>
public sealed class NvidiaGpuBridge : IDisposable
{
    private const int NvmlSuccess = 0;
    private const int NvmlErrorNotSupported = 3;
    private const uint NvmlTempGpu = 0;
    private const uint NvmlClockGraphics = 0;
    private const uint NvmlClockMem = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    // NVML delegates
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlInitV2Delegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlShutdownDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlSystemGetDriverVersionDelegate(byte[] version, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetCountV2Delegate(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetHandleByIndexV2Delegate(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetNameDelegate(IntPtr device, byte[] name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetMemoryInfoDelegate(IntPtr device, out NvmlMemory memory);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetClockInfoDelegate(IntPtr device, uint clockType, out uint clockMHz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetMaxClockInfoDelegate(IntPtr device, uint clockType, out uint clockMHz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint tempC);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetPowerLimitDelegate(IntPtr device, out uint limitMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetPowerConstraintsDelegate(IntPtr device, out uint minMw, out uint maxMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetPowerLimitDelegate(IntPtr device, uint limitMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetFanSpeedDelegate(IntPtr device, out uint speedPct);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetFanSpeedV2Delegate(IntPtr device, uint fanIdx, out uint speedPct);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetFanSpeedV2Delegate(IntPtr device, uint fanIdx, uint speedPct);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetDefaultFanSpeedV2Delegate(IntPtr device, uint fanIdx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization util);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetPerformanceStateDelegate(IntPtr device, out uint pState);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetCurrentClocksThrottleReasonsDelegate(IntPtr device, out ulong reasons);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetGpcClkVfOffsetDelegate(IntPtr device, int offsetMHz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetMemClkVfOffsetDelegate(IntPtr device, int offsetMHz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceSetGpuLockedClocksDelegate(IntPtr device, uint minClkMHz, uint maxClkMHz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceResetGpuLockedClocksDelegate(IntPtr device);

    // NVAPI delegates (for accurate Fan RPM tachometer on GTX 1000 through RTX 5000)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NvApiQueryInterfaceDelegate(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvApiInitializeDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvApiUnloadDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvApiEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvApiGpuGetTachReadingDelegate(IntPtr gpuHandle, out uint rpm);

    private IntPtr _nvmlLib = IntPtr.Zero;
    private IntPtr _nvmlDevice = IntPtr.Zero;
    private bool _nvmlInitialized;

    private NvmlShutdownDelegate? _nvmlShutdown;
    private NvmlDeviceGetMemoryInfoDelegate? _nvmlGetMem;
    private NvmlDeviceGetClockInfoDelegate? _nvmlGetClock;
    private NvmlDeviceGetTemperatureDelegate? _nvmlGetTemp;
    private NvmlDeviceGetPowerUsageDelegate? _nvmlGetPower;
    private NvmlDeviceGetPowerLimitDelegate? _nvmlGetPowerLimit;
    private NvmlDeviceSetPowerLimitDelegate? _nvmlSetPowerLimit;
    private NvmlDeviceGetFanSpeedDelegate? _nvmlGetFan;
    private NvmlDeviceGetFanSpeedV2Delegate? _nvmlGetFanV2;
    private NvmlDeviceSetFanSpeedV2Delegate? _nvmlSetFanV2;
    private NvmlDeviceSetDefaultFanSpeedV2Delegate? _nvmlResetFanV2;
    private NvmlDeviceGetUtilizationRatesDelegate? _nvmlGetUtil;
    private NvmlDeviceGetPerformanceStateDelegate? _nvmlGetPState;
    private NvmlDeviceGetCurrentClocksThrottleReasonsDelegate? _nvmlGetThrottle;
    private NvmlDeviceSetGpcClkVfOffsetDelegate? _nvmlSetGpcVfOffset;
    private NvmlDeviceSetMemClkVfOffsetDelegate? _nvmlSetMemVfOffset;
    private NvmlDeviceSetGpuLockedClocksDelegate? _nvmlSetLockedClocks;
    private NvmlDeviceResetGpuLockedClocksDelegate? _nvmlResetLockedClocks;

    private IntPtr _nvapiLib = IntPtr.Zero;
    private IntPtr _nvapiGpuHandle = IntPtr.Zero;
    private bool _nvapiInitialized;
    private NvApiUnloadDelegate? _nvapiUnload;
    private NvApiGpuGetTachReadingDelegate? _nvapiGetTach;

    public NvidiaGpuInfo DetectedGpu { get; private set; } = new();

    public NvidiaGpuBridge()
    {
        TryInitializeNvml();
    }

    private void TryInitializeNvml()
    {
        try
        {
            // Strict trusted-path loading ONLY (zero DLL search hijacking)
            if (!NativeLibrary.TryLoad("nvml.dll", typeof(NvidiaGpuBridge).Assembly, DllImportSearchPath.System32, out _nvmlLib))
            {
                string nvsmiPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "NVIDIA Corporation", "NVSMI", "nvml.dll");
                if (!File.Exists(nvsmiPath) || !NativeLibrary.TryLoad(nvsmiPath, out _nvmlLib))
                {
                    DetectedGpu = new NvidiaGpuInfo
                    {
                        CompatibilityNotice = "Nessuna GPU NVIDIA con driver NVML rilevata su questo PC."
                    };
                    return;
                }
            }

            if (!TryGetExport(_nvmlLib, "nvmlInit_v2", out NvmlInitV2Delegate? init) ||
                !TryGetExport(_nvmlLib, "nvmlShutdown", out _nvmlShutdown) ||
                !TryGetExport(_nvmlLib, "nvmlDeviceGetCount_v2", out NvmlDeviceGetCountV2Delegate? getCount) ||
                !TryGetExport(_nvmlLib, "nvmlDeviceGetHandleByIndex_v2", out NvmlDeviceGetHandleByIndexV2Delegate? getHandle) ||
                !TryGetExport(_nvmlLib, "nvmlDeviceGetName", out NvmlDeviceGetNameDelegate? getName))
            {
                return;
            }

            if (init!() != NvmlSuccess) return;
            _nvmlInitialized = true;

            if (getCount!(out uint devCount) != NvmlSuccess || devCount == 0)
            {
                return;
            }

            // Pick the primary discrete GeForce/RTX/GTX GPU (prefer highest VRAM if multiple)
            IntPtr bestHandle = IntPtr.Zero;
            string bestName = string.Empty;
            double bestVramGb = -1;

            TryGetExport(_nvmlLib, "nvmlDeviceGetMemoryInfo", out _nvmlGetMem);

            for (uint i = 0; i < devCount; i++)
            {
                if (getHandle!(i, out IntPtr h) != NvmlSuccess || h == IntPtr.Zero) continue;
                byte[] nameBuf = new byte[128];
                string devName = getName!(h, nameBuf, (uint)nameBuf.Length) == NvmlSuccess
                    ? DecodeCString(nameBuf)
                    : $"NVIDIA GPU #{i}";

                double vramGb = 0;
                if (_nvmlGetMem != null && _nvmlGetMem(h, out var mem) == NvmlSuccess)
                {
                    vramGb = Math.Round(mem.Total / (1024.0 * 1024.0 * 1024.0), 1);
                }

                if (bestHandle == IntPtr.Zero || vramGb > bestVramGb)
                {
                    bestHandle = h;
                    bestName = devName;
                    bestVramGb = vramGb;
                }
            }

            if (bestHandle == IntPtr.Zero) return;
            _nvmlDevice = bestHandle;

            // Bind optional telemetry & tuning exports gracefully (older drivers may omit newer functions)
            TryGetExport(_nvmlLib, "nvmlSystemGetDriverVersion", out NvmlSystemGetDriverVersionDelegate? getDrv);
            TryGetExport(_nvmlLib, "nvmlDeviceGetClockInfo", out _nvmlGetClock);
            TryGetExport(_nvmlLib, "nvmlDeviceGetMaxClockInfo", out NvmlDeviceGetMaxClockInfoDelegate? getMaxClock);
            TryGetExport(_nvmlLib, "nvmlDeviceGetTemperature", out _nvmlGetTemp);
            TryGetExport(_nvmlLib, "nvmlDeviceGetPowerUsage", out _nvmlGetPower);
            TryGetExport(_nvmlLib, "nvmlDeviceGetPowerManagementDefaultLimit", out NvmlDeviceGetPowerLimitDelegate? getDefPl);
            TryGetExport(_nvmlLib, "nvmlDeviceGetPowerManagementLimit", out _nvmlGetPowerLimit);
            TryGetExport(_nvmlLib, "nvmlDeviceGetPowerManagementLimitConstraints", out NvmlDeviceGetPowerConstraintsDelegate? getPlBounds);
            TryGetExport(_nvmlLib, "nvmlDeviceSetPowerManagementLimit", out _nvmlSetPowerLimit);
            TryGetExport(_nvmlLib, "nvmlDeviceGetFanSpeed", out _nvmlGetFan);
            TryGetExport(_nvmlLib, "nvmlDeviceGetFanSpeed_v2", out _nvmlGetFanV2);
            TryGetExport(_nvmlLib, "nvmlDeviceSetFanSpeed_v2", out _nvmlSetFanV2);
            TryGetExport(_nvmlLib, "nvmlDeviceSetDefaultFanSpeed_v2", out _nvmlResetFanV2);
            TryGetExport(_nvmlLib, "nvmlDeviceGetUtilizationRates", out _nvmlGetUtil);
            TryGetExport(_nvmlLib, "nvmlDeviceGetPerformanceState", out _nvmlGetPState);
            TryGetExport(_nvmlLib, "nvmlDeviceGetCurrentClocksThrottleReasons", out _nvmlGetThrottle);
            TryGetExport(_nvmlLib, "nvmlDeviceSetGpcClkVfOffset", out _nvmlSetGpcVfOffset);
            TryGetExport(_nvmlLib, "nvmlDeviceSetMemClkVfOffset", out _nvmlSetMemVfOffset);
            TryGetExport(_nvmlLib, "nvmlDeviceSetGpuLockedClocks", out _nvmlSetLockedClocks);
            TryGetExport(_nvmlLib, "nvmlDeviceResetGpuLockedClocks", out _nvmlResetLockedClocks);

            string driverVer = "-";
            if (getDrv != null)
            {
                byte[] drvBuf = new byte[80];
                if (getDrv(drvBuf, (uint)drvBuf.Length) == NvmlSuccess)
                {
                    driverVer = DecodeCString(drvBuf);
                }
            }

            int defPlW = 0, minPlW = 0, maxPlW = 0;
            if (getDefPl != null && getDefPl(_nvmlDevice, out uint defMw) == NvmlSuccess) defPlW = (int)Math.Round(defMw / 1000.0);
            if (getPlBounds != null && getPlBounds(_nvmlDevice, out uint minMw, out uint maxMw) == NvmlSuccess)
            {
                minPlW = (int)Math.Round(minMw / 1000.0);
                maxPlW = (int)Math.Round(maxMw / 1000.0);
            }

            int maxBoostMHz = 0, maxMemMHz = 0;
            if (getMaxClock != null)
            {
                if (getMaxClock(_nvmlDevice, NvmlClockGraphics, out uint gc) == NvmlSuccess) maxBoostMHz = (int)gc;
                if (getMaxClock(_nvmlDevice, NvmlClockMem, out uint mc) == NvmlSuccess) maxMemMHz = (int)mc;
            }

            TryInitializeNvapiTach();

            var safety = NvidiaGpuSafetyEnvelope.ForModel(bestName);
            // Adjust safety Power Limit % ceiling strictly to the card's actual VBIOS hardware constraints!
            if (defPlW > 30 && maxPlW >= defPlW && minPlW > 0)
            {
                int hwMinPct = Math.Clamp((int)Math.Ceiling(minPlW * 100.0 / defPlW), 50, 100);
                int hwMaxPct = Math.Clamp((int)Math.Floor(maxPlW * 100.0 / defPlW), 100, 125);
                safety = new NvidiaGpuSafetyEnvelope
                {
                    Architecture = safety.Architecture,
                    ArchitectureLabel = safety.ArchitectureLabel,
                    IsSupported = safety.IsSupported,
                    MinCoreOffsetMHz = safety.MinCoreOffsetMHz,
                    MaxCoreOffsetMHz = safety.MaxCoreOffsetMHz,
                    DefaultCoreOffsetMHz = safety.DefaultCoreOffsetMHz,
                    MinVramOffsetMHz = safety.MinVramOffsetMHz,
                    MaxVramOffsetMHz = safety.MaxVramOffsetMHz,
                    DefaultVramOffsetMHz = safety.DefaultVramOffsetMHz,
                    MinPowerLimitPct = Math.Max(safety.MinPowerLimitPct, hwMinPct),
                    MaxPowerLimitPct = Math.Min(safety.MaxPowerLimitPct, hwMaxPct),
                    DefaultPowerLimitPct = 100,
                    MaxSafeTempC = safety.MaxSafeTempC,
                    HardAbortTempC = safety.HardAbortTempC,
                    SupportsLockedClocks = safety.SupportsLockedClocks && _nvmlSetLockedClocks != null,
                    SupportsVfOffsets = safety.SupportsVfOffsets && _nvmlSetGpcVfOffset != null
                };
            }

            DetectedGpu = new NvidiaGpuInfo
            {
                AdapterName = bestName,
                DriverVersion = driverVer,
                VramTotalGB = Math.Max(0, bestVramGb),
                DefaultPowerLimitW = defPlW,
                MinPowerLimitW = minPlW,
                MaxPowerLimitW = maxPlW,
                MaxStockBoostClockMHz = maxBoostMHz,
                MaxStockMemClockMHz = maxMemMHz,
                IsNvmlAvailable = true,
                IsNvapiTachAvailable = _nvapiGetTach != null && _nvapiGpuHandle != IntPtr.Zero,
                Safety = safety,
                CompatibilityNotice = safety.IsSupported
                    ? $"✓ {bestName} ({safety.ArchitectureLabel}) • Driver {driverVer} • NVML Live attivo ({defPlW}W TDP, range {minPlW}–{maxPlW}W)."
                    : $"GPU rilevata: {bestName} ({safety.ArchitectureLabel}) — telemetria NVML attiva, tuning disabilitato per sicurezza."
            };
        }
        catch
        {
            DetectedGpu = new NvidiaGpuInfo
            {
                CompatibilityNotice = "NVML non disponibile su questo sistema."
            };
        }
    }

    private void TryInitializeNvapiTach()
    {
        try
        {
            if (!NativeLibrary.TryLoad("nvapi64.dll", typeof(NvidiaGpuBridge).Assembly, DllImportSearchPath.System32, out _nvapiLib))
                return;
            if (!TryGetExport(_nvapiLib, "nvapi_QueryInterface", out NvApiQueryInterfaceDelegate? qi))
                return;

            IntPtr pInit = qi!(0x0150E828);
            IntPtr pUnload = qi(0xD22BDD7E);
            IntPtr pEnum = qi(0xE5AC921F);
            IntPtr pTach = qi(0x5F608315);
            if (pInit == IntPtr.Zero || pEnum == IntPtr.Zero || pTach == IntPtr.Zero) return;

            var init = Marshal.GetDelegateForFunctionPointer<NvApiInitializeDelegate>(pInit);
            if (init() != 0) return;
            _nvapiInitialized = true;
            if (pUnload != IntPtr.Zero) _nvapiUnload = Marshal.GetDelegateForFunctionPointer<NvApiUnloadDelegate>(pUnload);

            var enumGpus = Marshal.GetDelegateForFunctionPointer<NvApiEnumPhysicalGpusDelegate>(pEnum);
            var handles = new IntPtr[64];
            if (enumGpus(handles, out uint count) == 0 && count > 0 && handles[0] != IntPtr.Zero)
            {
                _nvapiGpuHandle = handles[0];
                _nvapiGetTach = Marshal.GetDelegateForFunctionPointer<NvApiGpuGetTachReadingDelegate>(pTach);
            }
        }
        catch
        {
            // NVAPI tachometer is optional; NVML fan % still works
        }
    }

    public NvidiaGpuLiveTelemetry ReadLiveTelemetry()
    {
        if (!_nvmlInitialized || _nvmlDevice == IntPtr.Zero)
        {
            return new NvidiaGpuLiveTelemetry { IsLiveData = false, SourceLabel = "NVML Non Attivo" };
        }

        int coreClk = 0, memClk = 0, fanPct = 0, fanRpm = 0, gpuLoad = 0, memLoad = 0, vramUsedMb = 0, vramTotalMb = 0;
        double tempC = 0, powerW = 0, plW = DetectedGpu.DefaultPowerLimitW;
        string pState = "P0";
        string throttle = "OK";
        int liveReads = 0;

        try
        {
            if (_nvmlGetClock != null)
            {
                if (_nvmlGetClock(_nvmlDevice, NvmlClockGraphics, out uint gc) == NvmlSuccess) { coreClk = (int)gc; liveReads++; }
                if (_nvmlGetClock(_nvmlDevice, NvmlClockMem, out uint mc) == NvmlSuccess) { memClk = (int)mc; liveReads++; }
            }
            if (_nvmlGetTemp != null && _nvmlGetTemp(_nvmlDevice, NvmlTempGpu, out uint t) == NvmlSuccess)
            { tempC = t; liveReads++; }
            if (_nvmlGetPower != null && _nvmlGetPower(_nvmlDevice, out uint pw) == NvmlSuccess)
            { powerW = Math.Round(pw / 1000.0, 1); liveReads++; }
            if (_nvmlGetPowerLimit != null && _nvmlGetPowerLimit(_nvmlDevice, out uint plMw) == NvmlSuccess)
                plW = Math.Round(plMw / 1000.0, 0);

            if (_nvmlGetFanV2 != null && _nvmlGetFanV2(_nvmlDevice, 0, out uint f2) == NvmlSuccess)
                fanPct = (int)f2;
            else if (_nvmlGetFan != null && _nvmlGetFan(_nvmlDevice, out uint f1) == NvmlSuccess)
                fanPct = (int)f1;

            if (_nvapiGetTach != null && _nvapiGpuHandle != IntPtr.Zero && _nvapiGetTach(_nvapiGpuHandle, out uint rpm) == 0)
                fanRpm = (int)rpm;

            if (_nvmlGetUtil != null && _nvmlGetUtil(_nvmlDevice, out var u) == NvmlSuccess)
            {
                gpuLoad = (int)Math.Clamp(u.Gpu, 0, 100);
                memLoad = (int)Math.Clamp(u.Memory, 0, 100);
                liveReads++;
            }
            if (_nvmlGetMem != null && _nvmlGetMem(_nvmlDevice, out var mem) == NvmlSuccess)
            {
                vramUsedMb = (int)(mem.Used / (1024 * 1024));
                vramTotalMb = (int)(mem.Total / (1024 * 1024));
                liveReads++;
            }
            if (_nvmlGetPState != null && _nvmlGetPState(_nvmlDevice, out uint ps) == NvmlSuccess && ps <= 15)
                pState = $"P{ps}";

            if (_nvmlGetThrottle != null && _nvmlGetThrottle(_nvmlDevice, out ulong reasons) == NvmlSuccess)
            {
                if ((reasons & 0x0000000000000040UL) != 0 || (reasons & 0x0000000000000020UL) != 0)
                    throttle = "Termico";
                else if ((reasons & 0x0000000000000004UL) != 0)
                    throttle = "Power Limit";
                else if ((reasons & 0x0000000000000001UL) != 0)
                    throttle = "Idle";
            }
        }
        catch { }

        // P1-14 (T23): NEVER report IsLiveData = true if ALL NVML sensor queries failed!
        if (liveReads == 0)
        {
            return new NvidiaGpuLiveTelemetry { IsLiveData = false, SourceLabel = "NVML Sensori Non Disponibili" };
        }

        return new NvidiaGpuLiveTelemetry
        {
            IsLiveData = true,
            CoreClockMHz = coreClk,
            MemoryClockMHz = memClk,
            TemperatureC = tempC,
            BoardPowerWatts = powerW,
            PowerLimitWatts = plW,
            FanPercent = fanPct,
            FanRpm = fanRpm,
            GpuLoadPercent = gpuLoad,
            MemoryLoadPercent = memLoad,
            VramUsedMB = vramUsedMb,
            VramTotalMB = vramTotalMb,
            PStateLabel = pState,
            ThrottleStatus = throttle,
            SourceLabel = _nvapiGetTach != null ? "NVIDIA NVML + NVAPI Live" : "NVIDIA NVML Live"
        };
    }

    public static NvidiaTuningProfile ClampProfile(NvidiaTuningProfile profile, NvidiaGpuSafetyEnvelope env, int maxStockBoostMHz = 2400)
    {
        int coreOff = Math.Clamp(profile.CoreClockOffsetMHz, env.MinCoreOffsetMHz, env.MaxCoreOffsetMHz);
        int vramOff = Math.Clamp(profile.VramClockOffsetMHz, env.MinVramOffsetMHz, env.MaxVramOffsetMHz);
        int plPct = Math.Clamp(profile.PowerLimitPercent, env.MinPowerLimitPct, env.MaxPowerLimitPct);

        int maxLockCap = maxStockBoostMHz > 1000 ? maxStockBoostMHz : 2500;
        int minLock = (!env.SupportsLockedClocks || profile.MinClockLockMHz <= 0)
            ? 0
            : Math.Clamp(profile.MinClockLockMHz, 600, Math.Max(600, maxLockCap - 100));

        // Thermal-safe fan floor: >= 40% whenever fixed fan is active (never allows 0% fan stall!)
        int fixedFan = Math.Clamp(profile.FixedFanPercent, 40, 100);

        return new NvidiaTuningProfile
        {
            Name = profile.Name,
            CoreClockOffsetMHz = coreOff,
            VramClockOffsetMHz = vramOff,
            PowerLimitPercent = plPct,
            MinClockLockMHz = minLock,
            FixedFanEnabled = profile.FixedFanEnabled,
            FixedFanPercent = fixedFan,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    public NvidiaTuningProfile GetRecommendedGamingSafeProfile()
    {
        var env = DetectedGpu.Safety;
        return ClampProfile(new NvidiaTuningProfile
        {
            Name = $"Gaming-Safe ({env.Architecture})",
            CoreClockOffsetMHz = env.DefaultCoreOffsetMHz,
            VramClockOffsetMHz = env.DefaultVramOffsetMHz,
            PowerLimitPercent = Math.Min(env.MaxPowerLimitPct, 105),
            MinClockLockMHz = 0,
            FixedFanEnabled = false,
            FixedFanPercent = 60
        }, env, DetectedGpu.MaxStockBoostClockMHz);
    }

    public SmuApplyResult ApplyProfileLive(NvidiaTuningProfile profile)
    {
        if (!DetectedGpu.Safety.IsSupported || !_nvmlInitialized || _nvmlDevice == IntPtr.Zero)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = true,
                Message = DetectedGpu.CompatibilityNotice
            };
        }

        var safe = ClampProfile(profile, DetectedGpu.Safety, DetectedGpu.MaxStockBoostClockMHz);
        var appliedParts = new List<string>();
        var failedParts = new List<string>();
        var unsupportedParts = new List<string>();

        // 1. Power Limit (works on GTX 1000 Pascal through RTX 5000 Blackwell when running as Admin!)
        if (_nvmlSetPowerLimit != null && DetectedGpu.DefaultPowerLimitW > 20)
        {
            int targetW = (int)Math.Round(DetectedGpu.DefaultPowerLimitW * (safe.PowerLimitPercent / 100.0));
            if (DetectedGpu.MinPowerLimitW > 0 && DetectedGpu.MaxPowerLimitW >= DetectedGpu.MinPowerLimitW)
                targetW = Math.Clamp(targetW, DetectedGpu.MinPowerLimitW, DetectedGpu.MaxPowerLimitW);

            int st = _nvmlSetPowerLimit(_nvmlDevice, (uint)(targetW * 1000));
            if (st == NvmlSuccess) appliedParts.Add($"PL {safe.PowerLimitPercent}% ({targetW}W)");
            else failedParts.Add($"PL (NVML {st})");
        }

        // 2. Core Clock VF Offset (+MHz)
        if (_nvmlSetGpcVfOffset != null)
        {
            int st = _nvmlSetGpcVfOffset(_nvmlDevice, safe.CoreClockOffsetMHz);
            if (st == NvmlSuccess) appliedParts.Add($"Core {safe.CoreClockOffsetMHz:+#;-#;0} MHz");
            else if (st == NvmlErrorNotSupported) unsupportedParts.Add("Core Offset (non supportato)");
            else failedParts.Add($"Core Offset (NVML {st})");
        }
        else if (safe.CoreClockOffsetMHz != 0)
        {
            unsupportedParts.Add("Core Offset (funzione NVML assente)");
        }

        // 3. VRAM Clock VF Offset (+MHz)
        if (_nvmlSetMemVfOffset != null)
        {
            int st = _nvmlSetMemVfOffset(_nvmlDevice, safe.VramClockOffsetMHz);
            if (st == NvmlSuccess) appliedParts.Add($"VRAM {safe.VramClockOffsetMHz:+#;-#;0} MHz");
            else if (st == NvmlErrorNotSupported) unsupportedParts.Add("VRAM Offset (non supportato)");
            else failedParts.Add($"VRAM Offset (NVML {st})");
        }
        else if (safe.VramClockOffsetMHz != 0)
        {
            unsupportedParts.Add("VRAM Offset (funzione NVML assente)");
        }

        // 4. Min Clock Lock (Anti-Downclock for RTX 2000–5000)
        if (DetectedGpu.Safety.SupportsLockedClocks && _nvmlSetLockedClocks != null && _nvmlResetLockedClocks != null)
        {
            if (safe.MinClockLockMHz > 0)
            {
                uint maxClk = (uint)Math.Max(safe.MinClockLockMHz + 100, DetectedGpu.MaxStockBoostClockMHz > 1000 ? DetectedGpu.MaxStockBoostClockMHz + Math.Max(0, safe.CoreClockOffsetMHz) : 3000);
                int st = _nvmlSetLockedClocks(_nvmlDevice, (uint)safe.MinClockLockMHz, maxClk);
                if (st == NvmlSuccess) appliedParts.Add($"MinLock {safe.MinClockLockMHz} MHz");
                else failedParts.Add($"MinLock (NVML {st})");
            }
            else
            {
                int st = _nvmlResetLockedClocks(_nvmlDevice);
                if (st != NvmlSuccess && st != NvmlErrorNotSupported) failedParts.Add($"ResetMinLock (NVML {st})");
            }
        }

        // 5. Fan Speed Control (Fixed safe >= 40% OR Auto)
        if (safe.FixedFanEnabled && _nvmlSetFanV2 != null)
        {
            int st = _nvmlSetFanV2(_nvmlDevice, 0, (uint)safe.FixedFanPercent);
            if (st == NvmlSuccess) appliedParts.Add($"Ventola Fissa {safe.FixedFanPercent}%");
            else if (st == NvmlErrorNotSupported) unsupportedParts.Add("Ventola manuale (VBIOS)");
            else failedParts.Add($"Ventola (NVML {st})");
        }
        else if (!safe.FixedFanEnabled && _nvmlResetFanV2 != null)
        {
            int st = _nvmlResetFanV2(_nvmlDevice, 0);
            if (st != NvmlSuccess && st != NvmlErrorNotSupported) failedParts.Add($"FanAuto (NVML {st})");
        }

        return EvaluateNvidiaApplyOutcome(DetectedGpu.AdapterName, appliedParts, failedParts, unsupportedParts);
    }

    /// <summary>
    /// P1-14 (T13): Granular NVIDIA apply evaluator — NEVER classifies as Verified when ANY requested parameter
    /// failed OR was unsupported/missing (e.g. VRAM unsupported while Core/PL succeeded -> Partial, Success=false!).
    /// </summary>
    public static SmuApplyResult EvaluateNvidiaApplyOutcome(
        string adapterName,
        IReadOnlyList<string> appliedParts,
        IReadOnlyList<string> failedParts,
        IReadOnlyList<string> unsupportedParts)
    {
        if (appliedParts.Count > 0 && failedParts.Count == 0 && unsupportedParts.Count == 0)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Status = HardwareApplyStatus.Verified,
                Message = $"✓ NVIDIA LIVE ({adapterName}): {string.Join(" • ", appliedParts)}"
            };
        }

        if (appliedParts.Count > 0 && (failedParts.Count > 0 || unsupportedParts.Count > 0))
        {
            var missing = failedParts.Concat(unsupportedParts).ToList();
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = false,
                Status = HardwareApplyStatus.Partial,
                Message = $"⚠ NVIDIA apply PARZIALE ({adapterName}): applicati [{string.Join(", ", appliedParts)}] ma non applicati/non supportati [{string.Join(", ", missing)}]."
            };
        }

        var reasons = failedParts.Concat(unsupportedParts).ToList();
        return new SmuApplyResult
        {
            Success = false,
            SimulatedOnly = false,
            Status = unsupportedParts.Count > 0 && failedParts.Count == 0 ? HardwareApplyStatus.Unsupported : HardwareApplyStatus.Failed,
            Message = $"Driver NVIDIA non ha accettato il tuning live ({string.Join(", ", reasons)}). Verifica privilegi Amministratore e driver aggiornati."
        };
    }

    public static SmuApplyResult EvaluateNvidiaResetOutcome(string adapterName, int succeededOps, IReadOnlyList<string> failures)
    {
        if (failures.Count == 0 && succeededOps > 0)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Status = HardwareApplyStatus.Verified,
                Message = $"✓ GPU NVIDIA ({adapterName}) ripristinata ai valori Stock di fabbrica ({succeededOps} controlli confermati)."
            };
        }
        if (succeededOps == 0 && failures.Count == 0)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = false,
                Status = HardwareApplyStatus.Unsupported,
                Message = $"⚠ Nessun comando di reset NVML disponibile/supportato su {adapterName} (stato non verificabile)."
            };
        }
        return new SmuApplyResult
        {
            Success = false,
            SimulatedOnly = false,
            Status = succeededOps > 0 ? HardwareApplyStatus.Partial : HardwareApplyStatus.Failed,
            Message = $"⚠ Reset Stock NVIDIA parziale su {adapterName}: confermati {succeededOps}, errori su {string.Join(", ", failures)}."
        };
    }

    public SmuApplyResult ResetToStockLive()
    {
        if (!_nvmlInitialized || _nvmlDevice == IntPtr.Zero)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Status = HardwareApplyStatus.Simulated, Message = "NVML non attivo." };
        }

        try
        {
            var failures = new List<string>();
            int succeededOps = 0;
            if (_nvmlSetPowerLimit != null && DetectedGpu.DefaultPowerLimitW > 20)
            {
                int st = _nvmlSetPowerLimit(_nvmlDevice, (uint)(DetectedGpu.DefaultPowerLimitW * 1000));
                if (st == NvmlSuccess) succeededOps++;
                else if (st != NvmlErrorNotSupported) failures.Add($"PL({st})");
            }
            if (_nvmlSetGpcVfOffset != null)
            {
                int st = _nvmlSetGpcVfOffset(_nvmlDevice, 0);
                if (st == NvmlSuccess) succeededOps++;
                else if (st != NvmlErrorNotSupported) failures.Add($"Core({st})");
            }
            if (_nvmlSetMemVfOffset != null)
            {
                int st = _nvmlSetMemVfOffset(_nvmlDevice, 0);
                if (st == NvmlSuccess) succeededOps++;
                else if (st != NvmlErrorNotSupported) failures.Add($"VRAM({st})");
            }
            if (_nvmlResetLockedClocks != null)
            {
                int st = _nvmlResetLockedClocks(_nvmlDevice);
                if (st == NvmlSuccess) succeededOps++;
                else if (st != NvmlErrorNotSupported) failures.Add($"Locks({st})");
            }
            if (_nvmlResetFanV2 != null)
            {
                int st = _nvmlResetFanV2(_nvmlDevice, 0);
                if (st == NvmlSuccess) succeededOps++;
                else if (st != NvmlErrorNotSupported) failures.Add($"Fan({st})");
            }

            return EvaluateNvidiaResetOutcome(DetectedGpu.AdapterName, succeededOps, failures);
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Failed, Message = $"Errore reset NVML: {ex.Message}" };
        }
    }

    private static bool TryGetExport<T>(IntPtr lib, string name, out T? del) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(lib, name, out IntPtr ptr))
        {
            del = Marshal.GetDelegateForFunctionPointer<T>(ptr);
            return true;
        }
        del = null;
        return false;
    }

    private static string DecodeCString(byte[] buf)
    {
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return Encoding.UTF8.GetString(buf, 0, len).Trim();
    }

    public void Dispose()
    {
        if (_nvapiInitialized)
        {
            try { _nvapiUnload?.Invoke(); } catch { }
            _nvapiInitialized = false;
        }
        if (_nvapiLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_nvapiLib);
            _nvapiLib = IntPtr.Zero;
        }
        if (_nvmlInitialized)
        {
            try { _nvmlShutdown?.Invoke(); } catch { }
            _nvmlInitialized = false;
        }
        if (_nvmlLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_nvmlLib);
            _nvmlLib = IntPtr.Zero;
        }
    }
}
