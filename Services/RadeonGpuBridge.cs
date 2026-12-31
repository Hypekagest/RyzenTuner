using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Safe Zero-WinRing0 AMD Radeon GPU Bridge supporting EXCLUSIVELY:
/// - AMD Radeon RX 6000 Series (RDNA 2 — Navi 21/22/23/24)
/// - AMD Radeon RX 7000 Series (RDNA 3 — Navi 31/32/33)
/// - AMD Radeon RX 9000 Series (RDNA 4 — Navi 44/48: RX 9060 / 9070 / 9070 XT)
/// NVIDIA, Intel, and older AMD (Polaris/Vega/RDNA 1) are intentionally excluded.
/// Uses official AMD ADL (atiadlxx.dll) Overdrive8 PMLog for live telemetry and
/// exports native AMD Adrenalin Edition (.xml) profiles.
/// </summary>
public sealed class RadeonGpuBridge : IDisposable
{
    private IntPtr _adlLib = IntPtr.Zero;
    private IntPtr _adlContext = IntPtr.Zero;
    private int _primaryAdapterIndex = -1;
    private int _adapterCount;
    private AdlxGpuController? _adlx;

    public RadeonDriverReadback LastDriverReadback { get; private set; } = new();
    public bool IsAdlxAvailable => _adlx?.IsAvailable == true;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlCreateDelegate(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlDestroyDelegate(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterNumberOfAdaptersGetDelegate(IntPtr context, out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterAdapterInfoGetDelegate(IntPtr context, IntPtr infoBuf, int inputSize);

    // Official AMD ADL SDK AdapterInfo struct (648 bytes on Windows)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AdlAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Udid;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string PnpString;
        public int OsDisplayIndex;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2NewQueryPMLogDataGetDelegate(IntPtr context, int adapterIndex, ref AdlPmLogDataOutput output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8InitSettingGetDelegate(IntPtr context, int adapterIndex, IntPtr output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8SettingSetDelegate(IntPtr context, int adapterIndex, IntPtr input, IntPtr output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8SettingResetDelegate(IntPtr context, int adapterIndex);

    private readonly AdlMainMallocCallback _mallocDelegate;
    private Adl2MainControlDestroyDelegate? _adlDestroy;
    private Adl2NewQueryPMLogDataGetDelegate? _adlQueryPmLog;
    private Adl2Overdrive8InitSettingGetDelegate? _adlOd8InitGet;
    private Adl2Overdrive8SettingSetDelegate? _adlOd8Set;
    private Adl2Overdrive8SettingResetDelegate? _adlOd8Reset;

    // RDNA 2 / 3 / 4 Overdrive8 uses 48 slots in raw C memory:
    // ADLOD8InitSetting: offset 0 = count, offset 4 = capabilities, offset 8 + k*16 = {featureId, min, max, def}
    // ADLOD8SetSetting:  offset 0 = count, offset 4 + k*12 = {value, requested, reset}
    // ADLOD8CurrentSetting: offset 0 = count, offset 4 + k*4 = value
    private const int Od8MaxFeatures = 48;
    private const int Od8GfxClkFmax = 0;
    private const int Od8GfxClkFmin = 1;
    private const int Od8GfxClkVoltageLegacy = 7;
    private const int Od8UclkFmax = 8;
    private const int Od8PowerPercentage = 9;
    private const int Od8FanZeroRpm = 15;
    private const int Od8MemoryTimingLevel = 36;
    private const int Od8GfxClkVoltageRdna = 37;

    private struct Od8LimitEntry
    {
        public int FeatureId;
        public int Min;
        public int Max;
        public int Default;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlSingleSensorData
    {
        public int Supported;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlPmLogDataOutput
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public AdlSingleSensorData[] Sensors;
    }

    // Official AMD ADL SDK (adl_defines.h) Overdrive8 PMLog Sensor IDs
    private const int SensorGfxClk = 1;           // ADL_PMLOG_CLK_GFXCLK
    private const int SensorMemClk = 2;           // ADL_PMLOG_CLK_MEMCLK
    private const int SensorTempEdge = 8;         // ADL_PMLOG_TEMPERATURE_EDGE
    private const int SensorFanRpm = 14;          // ADL_PMLOG_FAN_RPM
    private const int SensorFanPct = 15;          // ADL_PMLOG_FAN_PERCENTAGE
    private const int SensorGfxActivity = 19;     // ADL_PMLOG_INFO_ACTIVITY_GFX
    private const int SensorGfxVoltage = 25;      // ADL_PMLOG_GFX_VOLTAGE
    private const int SensorTempHotspot = 27;     // ADL_PMLOG_TEMPERATURE_HOTSPOT
    private const int SensorAsicPower = 28;       // ADL_PMLOG_ASIC_POWER
    private const int SensorBoardPower = 32;      // ADL_PMLOG_BOARD_POWER (RDNA 2/3/4 TBP)

    private readonly object _adlLock = new();
    private volatile bool _disposed;

    public RadeonGpuInfo DetectedGpu { get; private set; }

    public RadeonGpuBridge()
    {
        _mallocDelegate = size => Marshal.AllocHGlobal(size);
        DetectedGpu = DetectSupportedRadeonGpu();
        if (DetectedGpu.Safety.IsSupported)
        {
            TryInitializeAdl();
            _adlx = new AdlxGpuController(DetectedGpu.AdapterName, DetectedGpu.PciDeviceId);
            if (_adlx.IsAvailable)
            {
                LastDriverReadback = _adlx.ReadDriverState();
                DetectedGpu = new RadeonGpuInfo
                {
                    AdapterName = DetectedGpu.AdapterName,
                    PnpDeviceId = DetectedGpu.PnpDeviceId,
                    VendorName = DetectedGpu.VendorName,
                    PciDeviceId = DetectedGpu.PciDeviceId,
                    VramTotalGB = DetectedGpu.VramTotalGB,
                    DriverVersion = DetectedGpu.DriverVersion,
                    IsAdlAvailable = DetectedGpu.IsAdlAvailable || true,
                    IsResizableBarLikely = DetectedGpu.IsResizableBarLikely,
                    Generation = DetectedGpu.Generation,
                    Safety = DetectedGpu.Safety,
                    CompatibilityNotice = DetectedGpu.CompatibilityNotice + " • AMD ADLX Live Tuning pronto!"
                };
            }
        }
    }

    public RadeonDriverReadback ReadDriverReadback()
    {
        if (_adlx != null && _adlx.IsAvailable)
        {
            LastDriverReadback = _adlx.ReadDriverState();
            return LastDriverReadback;
        }
        return LastDriverReadback;
    }

    public static RadeonGpuInfo ClassifyGpu(string adapterName, string pnpDeviceId, double vramGB = 0, string driverVersion = "-")
    {
        string name = adapterName ?? string.Empty;
        string pnp = pnpDeviceId ?? string.Empty;

        bool isAmdVendor = pnp.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ||
                           name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                           name.Contains("AMD", StringComparison.OrdinalIgnoreCase);

        bool isNvidia = pnp.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("GTX", StringComparison.OrdinalIgnoreCase);

        bool isIntel = pnp.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("Intel", StringComparison.OrdinalIgnoreCase);

        int pciDevId = ParsePciDeviceId(pnp);
        string vendor = isAmdVendor ? "AMD" : (isNvidia ? "NVIDIA" : (isIntel ? "Intel" : "Unknown"));

        if (!isAmdVendor || isNvidia || isIntel)
        {
            return new RadeonGpuInfo
            {
                AdapterName = string.IsNullOrWhiteSpace(name) ? "Nessuna GPU AMD RX 6000–9000 rilevata" : name,
                PnpDeviceId = pnp,
                VendorName = vendor,
                PciDeviceId = pciDevId,
                VramTotalGB = vramGB,
                DriverVersion = driverVersion,
                Generation = RadeonRdnaGeneration.Unsupported,
                Safety = new RadeonGpuSafetyEnvelope { Generation = RadeonRdnaGeneration.Unsupported, IsSupported = false, ArchitectureLabel = "Non supportata (Solo AMD RX 6000–9000)" },
                CompatibilityNotice = $"GPU rilevata: {name} ({vendor}). Il modulo Radeon GPU Lab supporta attualmente SOLO schede AMD Radeon RX 6000 (RDNA 2), RX 7000 (RDNA 3) e RX 9000 (RDNA 4). Nessuna scheda NVIDIA o precedente viene toccata."
            };
        }

        // Strict RX 6000 / 7000 / 9000 detection (explicitly excluding RX 5000 / Vega / Polaris / integrated)
        RadeonRdnaGeneration gen = DetectRdnaGeneration(name, pciDevId);
        if (gen == RadeonRdnaGeneration.Unsupported)
        {
            return new RadeonGpuInfo
            {
                AdapterName = name,
                PnpDeviceId = pnp,
                VendorName = "AMD",
                PciDeviceId = pciDevId,
                VramTotalGB = vramGB,
                DriverVersion = driverVersion,
                Generation = RadeonRdnaGeneration.Unsupported,
                Safety = new RadeonGpuSafetyEnvelope { Generation = RadeonRdnaGeneration.Unsupported, IsSupported = false, ArchitectureLabel = "AMD precedente / non RDNA 2-4" },
                CompatibilityNotice = $"Scheda AMD '{name}' esclusa: per sicurezza il modulo supporta esclusivamente serie RX 6000 (RDNA 2), RX 7000 (RDNA 3) e RX 9000 (RDNA 4)."
            };
        }

        var envelope = BuildSafetyEnvelope(gen, name);
        return new RadeonGpuInfo
        {
            AdapterName = name,
            PnpDeviceId = pnp,
            VendorName = "AMD",
            PciDeviceId = pciDevId,
            VramTotalGB = vramGB,
            DriverVersion = driverVersion,
            Generation = gen,
            IsResizableBarLikely = vramGB >= 8.0,
            Safety = envelope,
            CompatibilityNotice = $"GPU AMD supportata: {name} ({envelope.ArchitectureLabel}) — Limiti sicuri attivi (Max Clock {envelope.HardMaxCoreClockMHz} MHz, Hotspot max {envelope.MaxSafeHotspotC}°C)."
        };
    }

    public static RadeonRdnaGeneration DetectRdnaGeneration(string name, int pciDeviceId)
    {
        if (Regex.IsMatch(name, @"RX\s*90[0-9]{2}", RegexOptions.IgnoreCase) || (pciDeviceId >= 0x7550 && pciDeviceId <= 0x759F))
            return RadeonRdnaGeneration.Rdna4Rx9000;

        if (Regex.IsMatch(name, @"RX\s*7[6-9][0-9]{2}", RegexOptions.IgnoreCase) || (pciDeviceId >= 0x7448 && pciDeviceId <= 0x748F))
            return RadeonRdnaGeneration.Rdna3Rx7000;

        if (Regex.IsMatch(name, @"RX\s*6[4-9][0-9]{2}", RegexOptions.IgnoreCase) || (pciDeviceId >= 0x73A0 && pciDeviceId <= 0x743F))
            return RadeonRdnaGeneration.Rdna2Rx6000;

        return RadeonRdnaGeneration.Unsupported;
    }

    public static RadeonGpuSafetyEnvelope BuildSafetyEnvelope(RadeonRdnaGeneration gen, string name)
    {
        if (gen == RadeonRdnaGeneration.Unsupported)
        {
            return new RadeonGpuSafetyEnvelope { Generation = RadeonRdnaGeneration.Unsupported, IsSupported = false };
        }

        // Load softcoded Radeon safety envelope from Config\hardware_catalog.json (already clamped against compile-time ceilings)
        ConfigCatalogService.Hardware.RadeonEnvelopes.TryGetValue(gen.ToString(), out var cfg);

        return gen switch
        {
            RadeonRdnaGeneration.Rdna4Rx9000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = cfg?.ArchitectureLabel is { Length: > 0 } l4 ? l4 : "RDNA 4 • AMD Radeon RX 9000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = cfg?.UsesVoltageOffsetMv ?? true,
                MinCoreClockMHz = 1600,
                DefaultMaxCoreClockMHz = name.Contains("9070 XT", StringComparison.OrdinalIgnoreCase) ? 2970 : 2750,
                HardMaxCoreClockMHz = 3450,
                DefaultVoltageMv = cfg?.DefaultVoltageMv ?? -15,
                MinSafeVoltageMv = cfg?.MinSafeVoltageMv ?? -120,
                MaxSafeVoltageMv = cfg?.MaxSafeVoltageMv ?? 0,
                DefaultVramClockMHz = cfg?.DefaultVramClockMHz ?? 2560,
                HardMaxVramClockMHz = cfg?.HardMaxVramClockMHz ?? 2850,
                MinPowerLimitPct = cfg?.MinPowerLimitPct ?? -30,
                MaxPowerLimitPct = cfg?.MaxPowerLimitPct ?? 10,
                MaxSafeHotspotC = cfg?.MaxSafeHotspotC ?? 100
            },
            RadeonRdnaGeneration.Rdna3Rx7000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = cfg?.ArchitectureLabel is { Length: > 0 } l3 ? l3 : "RDNA 3 • AMD Radeon RX 7000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = cfg?.UsesVoltageOffsetMv ?? false,
                MinCoreClockMHz = cfg?.MinCoreClockMHz ?? 1400,
                DefaultMaxCoreClockMHz = name.Contains("7900", StringComparison.OrdinalIgnoreCase) ? 2650 : 2520,
                HardMaxCoreClockMHz = cfg?.HardMaxCoreClockMHz ?? 3200,
                DefaultVoltageMv = cfg?.DefaultVoltageMv ?? 1145,
                MinSafeVoltageMv = cfg?.MinSafeVoltageMv ?? 950,
                MaxSafeVoltageMv = cfg?.MaxSafeVoltageMv ?? 1175,
                DefaultVramClockMHz = cfg?.DefaultVramClockMHz ?? 2500,
                HardMaxVramClockMHz = cfg?.HardMaxVramClockMHz ?? 2750,
                MinPowerLimitPct = cfg?.MinPowerLimitPct ?? -10,
                MaxPowerLimitPct = cfg?.MaxPowerLimitPct ?? 15,
                MaxSafeHotspotC = cfg?.MaxSafeHotspotC ?? 105
            },
            RadeonRdnaGeneration.Rdna2Rx6000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = cfg?.ArchitectureLabel is { Length: > 0 } l2 ? l2 : "RDNA 2 • AMD Radeon RX 6000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = cfg?.UsesVoltageOffsetMv ?? false,
                MinCoreClockMHz = cfg?.MinCoreClockMHz ?? 1400,
                DefaultMaxCoreClockMHz = name.Contains("69", StringComparison.OrdinalIgnoreCase) || name.Contains("68", StringComparison.OrdinalIgnoreCase) ? 2480 : 2550,
                HardMaxCoreClockMHz = cfg?.HardMaxCoreClockMHz ?? 2900,
                DefaultVoltageMv = cfg?.DefaultVoltageMv ?? 1155,
                MinSafeVoltageMv = cfg?.MinSafeVoltageMv ?? 950,
                MaxSafeVoltageMv = cfg?.MaxSafeVoltageMv ?? 1200,
                DefaultVramClockMHz = cfg?.DefaultVramClockMHz ?? 2040,
                HardMaxVramClockMHz = cfg?.HardMaxVramClockMHz ?? 2312,
                MinPowerLimitPct = cfg?.MinPowerLimitPct ?? -10,
                MaxPowerLimitPct = cfg?.MaxPowerLimitPct ?? 15,
                MaxSafeHotspotC = cfg?.MaxSafeHotspotC ?? 105
            },
            _ => new RadeonGpuSafetyEnvelope { Generation = RadeonRdnaGeneration.Unsupported, IsSupported = false }
        };
    }

    public RadeonGpuInfo DetectSupportedRadeonGpu()
    {
        var allGpus = new List<RadeonGpuInfo>();
        try
        {
            // Read Windows Display Adapter Class registry (64-bit accurate VRAM, zero WMI overhead/4GB cap!)
            using var displayClass = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (displayClass != null)
            {
                foreach (string subName in displayClass.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                    try
                    {
                        using var sub = displayClass.OpenSubKey(subName);
                        if (sub == null) continue;

                        string name = sub.GetValue("DriverDesc")?.ToString() ?? string.Empty;
                        string pnp = sub.GetValue("MatchingDeviceId")?.ToString() ?? string.Empty;
                        string drv = sub.GetValue("DriverVersion")?.ToString() ?? "-";
                        double vramGb = 0;

                        object? qwMem = sub.GetValue("HardwareInformation.qwMemorySize");
                        if (qwMem is long lVal && lVal > 0)
                        {
                            vramGb = Math.Round(lVal / (1024.0 * 1024.0 * 1024.0), 1);
                        }
                        else if (qwMem is byte[] bVal && bVal.Length >= 8)
                        {
                            ulong uVal = BitConverter.ToUInt64(bVal, 0);
                            if (uVal > 0) vramGb = Math.Round(uVal / (1024.0 * 1024.0 * 1024.0), 1);
                        }

                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            allGpus.Add(ClassifyGpu(name, pnp, vramGb, drv));
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // Prefer a supported RX 6000/7000/9000 GPU if present
        var supported = allGpus.FirstOrDefault(g => g.Safety.IsSupported);
        if (supported != null) return supported;

        return allGpus.FirstOrDefault() ?? ClassifyGpu("Nessuna GPU rilevata", string.Empty);
    }

    public RadeonGpuLiveTelemetry ReadLiveTelemetry()
    {
        if (_disposed || !DetectedGpu.Safety.IsSupported)
        {
            return new RadeonGpuLiveTelemetry
            {
                IsLiveData = false,
                ThermalPasteHealth = "GPU non RX 6000–9000",
                ThermalPasteColorHex = "#98A2B3",
                SourceLabel = "Esclusa (Solo RX 6000–9000)"
            };
        }

        lock (_adlLock)
        {
            if (_disposed) return new RadeonGpuLiveTelemetry { IsLiveData = false, SourceLabel = "Closed" };
            return ReadLiveTelemetryLocked();
        }
    }

    private RadeonGpuLiveTelemetry ReadLiveTelemetryLocked()
    {
        // PRIMARY TELEMETRY ENGINE (v5.1.5): AMD ADLX GetCurrentGPUMetrics (reads real TBP/GPUPower W, Voltage mV, Fan RPM, VRAM MHz & MB!)
        var adlxTel = _adlx?.ReadLiveGpuMetrics(LastDriverReadback.ZeroRpmEnabled);
        if (adlxTel != null && adlxTel.IsLiveData)
        {
            int mergedFanPct = adlxTel.FanPercent;
            if (mergedFanPct <= 0 && _adlContext != IntPtr.Zero && _adlQueryPmLog != null && _primaryAdapterIndex >= 0)
            {
                try
                {
                    var pm = new AdlPmLogDataOutput
                    {
                        Size = Marshal.SizeOf<AdlPmLogDataOutput>(),
                        Sensors = new AdlSingleSensorData[256]
                    };
                    if (_adlQueryPmLog(_adlContext, _primaryAdapterIndex, ref pm) == 0 &&
                        pm.Sensors != null && pm.Sensors[SensorFanPct].Supported != 0)
                    {
                        mergedFanPct = Math.Clamp(pm.Sensors[SensorFanPct].Value, 0, 100);
                    }
                }
                catch { }
            }

            if (mergedFanPct != adlxTel.FanPercent)
            {
                return new RadeonGpuLiveTelemetry
                {
                    IsLiveData = adlxTel.IsLiveData,
                    CoreClockMHz = adlxTel.CoreClockMHz,
                    MemoryClockMHz = adlxTel.MemoryClockMHz,
                    CoreVoltageMv = adlxTel.CoreVoltageMv,
                    EdgeTempC = adlxTel.EdgeTempC,
                    HotspotTempC = adlxTel.HotspotTempC,
                    BoardPowerWatts = adlxTel.BoardPowerWatts,
                    FanRpm = adlxTel.FanRpm,
                    FanPercent = mergedFanPct,
                    VramUsedMB = adlxTel.VramUsedMB,
                    GpuLoadPercent = adlxTel.GpuLoadPercent,
                    CurrentFps = adlxTel.CurrentFps,
                    ThermalPasteHealth = adlxTel.ThermalPasteHealth,
                    ThermalPasteColorHex = adlxTel.ThermalPasteColorHex,
                    SourceLabel = adlxTel.SourceLabel
                };
            }
            return adlxTel;
        }

        if (_adlContext == IntPtr.Zero || _adlQueryPmLog == null || _primaryAdapterIndex < 0)
        {
            return new RadeonGpuLiveTelemetry
            {
                IsLiveData = false,
                ThermalPasteHealth = "Driver Adrenalin ADLX/ADL non attivo",
                ThermalPasteColorHex = "#98A2B3",
                SourceLabel = "Adrenalin XML / Safe Mode"
            };
        }

        try
        {
            var pm = new AdlPmLogDataOutput
            {
                Size = Marshal.SizeOf<AdlPmLogDataOutput>(),
                Sensors = new AdlSingleSensorData[256]
            };

            int status = _adlQueryPmLog(_adlContext, _primaryAdapterIndex, ref pm);
            if (status != 0 || pm.Sensors == null || (pm.Sensors[SensorTempEdge].Supported == 0 && pm.Sensors[SensorGfxClk].Supported == 0))
            {
                // Scan adapter indices (multi-output HDMI/DP entries) to find active GPU index
                for (int idx = 0; idx < Math.Min(16, _adapterCount); idx++)
                {
                    pm = new AdlPmLogDataOutput
                    {
                        Size = Marshal.SizeOf<AdlPmLogDataOutput>(),
                        Sensors = new AdlSingleSensorData[256]
                    };
                    status = _adlQueryPmLog(_adlContext, idx, ref pm);
                    if (status == 0 && pm.Sensors != null &&
                        (pm.Sensors[SensorTempEdge].Supported != 0 || pm.Sensors[SensorTempHotspot].Supported != 0 || pm.Sensors[SensorGfxClk].Supported != 0))
                    {
                        _primaryAdapterIndex = idx;
                        break;
                    }
                }
            }

            if (status == 0 && pm.Sensors != null && pm.Sensors.Length > SensorBoardPower)
            {
                int gfxClk = pm.Sensors[SensorGfxClk].Supported != 0 ? pm.Sensors[SensorGfxClk].Value : 0;
                int memClk = pm.Sensors[SensorMemClk].Supported != 0 ? pm.Sensors[SensorMemClk].Value : 0;
                double edge = pm.Sensors[SensorTempEdge].Supported != 0 ? pm.Sensors[SensorTempEdge].Value : 0;
                double hot = pm.Sensors[SensorTempHotspot].Supported != 0 ? pm.Sensors[SensorTempHotspot].Value : 0;
                int fanRpm = pm.Sensors[SensorFanRpm].Supported != 0 ? pm.Sensors[SensorFanRpm].Value : 0;
                int fanPct = pm.Sensors[SensorFanPct].Supported != 0 ? pm.Sensors[SensorFanPct].Value : 0;
                int load = pm.Sensors[SensorGfxActivity].Supported != 0 ? pm.Sensors[SensorGfxActivity].Value : 0;
                int volt = pm.Sensors[SensorGfxVoltage].Supported != 0 ? pm.Sensors[SensorGfxVoltage].Value : 0;
                double power = pm.Sensors[SensorBoardPower].Supported != 0 && pm.Sensors[SensorBoardPower].Value > 0
                    ? pm.Sensors[SensorBoardPower].Value
                    : (pm.Sensors[SensorAsicPower].Supported != 0 ? pm.Sensors[SensorAsicPower].Value : 0);

                // NEVER substitute Edge into Hotspot when Hotspot sensor is unsupported (would hide real thermal state!)
                double delta = (hot > 10 && edge > 10) ? Math.Max(0, hot - edge) : 0;
                var (pasteText, pasteHex) = EvaluateThermalPasteHealth(delta, hot);

                return new RadeonGpuLiveTelemetry
                {
                    IsLiveData = true,
                    CoreClockMHz = gfxClk,
                    MemoryClockMHz = memClk,
                    CoreVoltageMv = volt,
                    EdgeTempC = edge,
                    HotspotTempC = hot,
                    BoardPowerWatts = power,
                    FanRpm = fanRpm,
                    FanPercent = fanPct,
                    GpuLoadPercent = load,
                    ThermalPasteHealth = pasteText,
                    ThermalPasteColorHex = pasteHex,
                    SourceLabel = "AMD ADL Overdrive8 Live"
                };
            }
        }
        catch { }

        return new RadeonGpuLiveTelemetry { IsLiveData = false, SourceLabel = "ADL Inattivo" };
    }

    /// <summary>
    /// Evaluates RDNA 2 / 3 / 4 GPU cooling margin from Edge-to-Hotspot ΔT and absolute Hotspot temperature.
    /// Reports an honest cooling/contact indicator (never claims definitive thermal paste degradation, as ΔT also
    /// depends on board power, fan RPM, cooler design and ambient temperature).
    /// </summary>
    public static (string Label, string ColorHex) EvaluateThermalPasteHealth(double hotspotDeltaC, double hotspotTempC)
    {
        bool en = LocalizationService.IsEnglishGlobal;
        if (hotspotTempC <= 10 || hotspotDeltaC <= 0)
            return (en ? "Hotspot N/A or Idle" : "Hotspot N/D o in attesa carico", "#98A2B3");
        if ((hotspotDeltaC >= 36 && hotspotTempC >= 92) || hotspotTempC >= 104)
            return (en
                ? $"⚠ CRITICAL COOLING MARGIN (ΔT {hotspotDeltaC:F0}°C / {hotspotTempC:F0}°C — Check Cooling / Contact)"
                : $"⚠ MARGINE TERMICO CRITICO (ΔT {hotspotDeltaC:F0}°C / {hotspotTempC:F0}°C — Verifica Raffreddamento/Contatto)", "#E05D66");
        if (hotspotDeltaC >= 30 || hotspotTempC >= 95)
            return (en
                ? $"Elevated ΔT (ΔT {hotspotDeltaC:F0}°C — Monitor Hotspot & Fan Curve)"
                : $"ΔT Elevato (ΔT {hotspotDeltaC:F0}°C — Monitora Hotspot e Ventole)", "#E5A93C");
        if (hotspotDeltaC >= 22 || hotspotTempC >= 88)
            return (en
                ? $"Normal RDNA Load (ΔT {hotspotDeltaC:F0}°C — OK under high TBP)"
                : $"Normale RDNA (ΔT {hotspotDeltaC:F0}°C — OK sotto alto TBP)", "#56C2D6");
        return (en
            ? $"Healthy Cooling Margin (ΔT {hotspotDeltaC:F0}°C)"
            : $"Margine Termico Buono (ΔT {hotspotDeltaC:F0}°C)", "#43C481");
    }

    /// <summary>
    /// Computes the strict intersection of two hardware/safety intervals [minA, maxA] ∩ [minB, maxB].
    /// Returns false (fail-closed) if either range is inverted or the intersection is empty.
    /// </summary>
    public static bool TryIntersectRange(int minA, int maxA, int minB, int maxB, out int lo, out int hi)
    {
        if (minA > maxA || minB > maxB)
        {
            lo = 0;
            hi = -1;
            return false;
        }
        lo = Math.Max(minA, minB);
        hi = Math.Min(maxA, maxB);
        return lo <= hi;
    }

    /// <summary>
    /// Clamps a RadeonTuningProfile strictly within the GPU's RDNA 2 / 3 / 4 hardware safety envelope.
    /// </summary>
    public static int SafeClamp(int value, int min, int max)
        => min <= max ? Math.Clamp(value, min, max) : Math.Clamp(value, max, min);

    public static RadeonTuningProfile ClampProfile(RadeonTuningProfile profile, RadeonGpuSafetyEnvelope env, RadeonDriverReadback? readback = null)
    {
        int maxClk;
        int minClk;
        if (readback != null && readback.UsesCoreClockOffsetMHz)
        {
            // RDNA 4 (RX 9000 Series): ADLX reports MHz frequency offset (e.g. -500..+1000 MHz) instead of absolute MHz!
            int offLo = Math.Max(Math.Min(readback.HwMaxCoreLo, readback.HwMaxCoreHi), -300);
            int offHi = Math.Min(Math.Max(readback.HwMaxCoreLo, readback.HwMaxCoreHi), 300);
            if (offLo > offHi) { offLo = -200; offHi = 200; }
            maxClk = SafeClamp(profile.MaxCoreClockMHz, offLo, offHi);
            int minLo = Math.Min(readback.HwMinCoreLo, readback.HwMinCoreHi);
            int minHi = Math.Max(readback.HwMinCoreLo, readback.HwMinCoreHi);
            minClk = SafeClamp(profile.MinCoreClockMHz, minLo, minHi);
        }
        else if (env.Generation == RadeonRdnaGeneration.Rdna4Rx9000 && profile.MaxCoreClockMHz <= 1200)
        {
            // RDNA 4 offset profile passed without live readback: preserve safe MHz offset range (-300..+300), NEVER clamp 0 up to 1600!
            maxClk = SafeClamp(profile.MaxCoreClockMHz, -300, 300);
            minClk = SafeClamp(profile.MinCoreClockMHz, -300, 300);
        }
        else
        {
            maxClk = SafeClamp(profile.MaxCoreClockMHz, env.MinCoreClockMHz, env.HardMaxCoreClockMHz);
            // Stability guard: enforce >= 200 MHz min/max headroom to prevent idle/transient TDR crashes (e.g. 2470/2570)!
            minClk = SafeClamp(profile.MinCoreClockMHz, 500, Math.Max(500, maxClk - 200));
        }

        int volt = SafeClamp(profile.CoreVoltageOrOffsetMv, env.MinSafeVoltageMv, env.MaxSafeVoltageMv);
        // V/F stability floor for absolute-voltage RDNA 2/3 GPUs: prevent impossible low voltage at high boost clocks (e.g. 950mV @ 2600MHz)!
        if (!env.UsesVoltageOffsetMv)
        {
            if (env.Generation == RadeonRdnaGeneration.Rdna2Rx6000)
            {
                if (maxClk > 2500 && volt < 1125) volt = Math.Min(env.MaxSafeVoltageMv, 1125);
                else if (maxClk >= 2450 && volt < 1085) volt = Math.Min(env.MaxSafeVoltageMv, 1085);
            }
            else if (env.Generation == RadeonRdnaGeneration.Rdna3Rx7000)
            {
                if (maxClk > 2650 && volt < 1075) volt = Math.Min(env.MaxSafeVoltageMv, 1075);
            }
        }

        int vram = SafeClamp(profile.VramClockMHz, 1000, Math.Max(1000, env.HardMaxVramClockMHz));
        // RDNA 2 GDDR6 Fast Timing anti-ECC / anti-artifact guard: cap Fast Timing VRAM <= 2080 MHz!
        if (env.Generation == RadeonRdnaGeneration.Rdna2Rx6000 && profile.VramFastTiming && vram > 2080)
        {
            vram = 2080;
        }
        int pwr = SafeClamp(profile.PowerLimitPercent, env.MinPowerLimitPct, env.MaxPowerLimitPct);

        int[] temps = profile.FanTempsC is { Length: >= 5 } ? (int[])profile.FanTempsC.Clone() : new[] { 35, 50, 65, 78, 88 };
        int[] speeds = profile.FanSpeedsPct is { Length: >= 5 } ? (int[])profile.FanSpeedsPct.Clone() : new[] { 28, 38, 52, 68, 82 };
        for (int i = 0; i < 5; i++)
        {
            temps[i] = Math.Clamp(temps[i], 25 + i, 96 + i);
            if (i > 0 && temps[i] <= temps[i - 1]) temps[i] = Math.Min(100, temps[i - 1] + 2);
            speeds[i] = Math.Clamp(speeds[i], 20, 100);
            if (i > 0 && speeds[i] < speeds[i - 1]) speeds[i] = speeds[i - 1];
        }
        // Thermal-safe fan floor: top curve point must be >= 55%, and fixed fan with positive power limit must be >= 40%
        if (speeds[4] < 55) speeds[4] = 55;
        int minFixedFan = pwr > 0 ? 40 : 25;
        int clampedFixedFan = Math.Clamp(profile.FixedFanSpeedPercent, minFixedFan, 100);

        return new RadeonTuningProfile
        {
            Name = profile.Name,
            MinCoreClockMHz = minClk,
            MaxCoreClockMHz = maxClk,
            CoreVoltageOrOffsetMv = volt,
            VramClockMHz = vram,
            VramFastTiming = profile.VramFastTiming,
            PowerLimitPercent = pwr,
            ZeroRpmEnabled = profile.FixedFanSpeedEnabled ? false : profile.ZeroRpmEnabled,
            MaxFanSpeedPercent = profile.FixedFanSpeedEnabled ? clampedFixedFan : Math.Clamp(speeds[4], 55, 100),
            CustomFanCurveEnabled = profile.CustomFanCurveEnabled,
            FixedFanSpeedEnabled = profile.FixedFanSpeedEnabled,
            FixedFanSpeedPercent = clampedFixedFan,
            FanTempsC = temps,
            FanSpeedsPct = speeds,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    private Od8LimitEntry[]? ReadOd8InitLimits(out int tableCount)
    {
        tableCount = Od8MaxFeatures;
        if (_adlOd8InitGet == null || _adlContext == IntPtr.Zero || _primaryAdapterIndex < 0) return null;

        IntPtr buf = Marshal.AllocHGlobal(2048);
        try
        {
            for (int i = 0; i < 2048; i++) Marshal.WriteByte(buf, i, 0);
            Marshal.WriteInt32(buf, 0, Od8MaxFeatures);
            int st = _adlOd8InitGet(_adlContext, _primaryAdapterIndex, buf);
            if (st != 0) return null;

            tableCount = Math.Clamp(Marshal.ReadInt32(buf, 0), 10, Od8MaxFeatures);
            var limits = new Od8LimitEntry[Od8MaxFeatures];
            for (int k = 0; k < tableCount; k++)
            {
                int off = 8 + k * 16;
                limits[k] = new Od8LimitEntry
                {
                    FeatureId = Marshal.ReadInt32(buf, off + 0),
                    Min = Marshal.ReadInt32(buf, off + 4),
                    Max = Marshal.ReadInt32(buf, off + 8),
                    Default = Marshal.ReadInt32(buf, off + 12)
                };
            }
            return limits;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private int InvokeOd8SetRaw(int tableCount, IReadOnlyList<(int Slot, int Value, bool Reset)> operations)
    {
        if (_adlOd8Set == null || _adlContext == IntPtr.Zero || _primaryAdapterIndex < 0) return -8;

        IntPtr inp = Marshal.AllocHGlobal(2048);
        IntPtr outp = Marshal.AllocHGlobal(2048);
        try
        {
            for (int i = 0; i < 2048; i++)
            {
                Marshal.WriteByte(inp, i, 0);
                Marshal.WriteByte(outp, i, 0);
            }

            Marshal.WriteInt32(inp, 0, tableCount);
            Marshal.WriteInt32(outp, 0, tableCount);

            foreach (var (slot, val, reset) in operations)
            {
                if (slot < 0 || slot >= tableCount) continue;
                int off = 4 + slot * 12;
                Marshal.WriteInt32(inp, off + 0, val);
                Marshal.WriteInt32(inp, off + 4, reset ? 0 : 1); // requested
                Marshal.WriteInt32(inp, off + 8, reset ? 1 : 0); // reset
            }

            return _adlOd8Set(_adlContext, _primaryAdapterIndex, inp, outp);
        }
        finally
        {
            Marshal.FreeHGlobal(inp);
            Marshal.FreeHGlobal(outp);
        }
    }

    /// <summary>
    /// Applies a RadeonTuningProfile LIVE to AMD Radeon RX 6000 / 7000 / 9000 via official
    /// AMD ADL2 Overdrive8 using raw C-layout buffers (verified 0 OK on RX 6900 XT RDNA 2!),
    /// with automatic per-slot fallback if any individual feature is restricted by the VBIOS/driver.
    /// </summary>
    public SmuApplyResult ApplyProfileLive(RadeonTuningProfile profile)
    {
        if (!DetectedGpu.Safety.IsSupported)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = DetectedGpu.CompatibilityNotice };
        }

        // Pass live ADLX readback into ClampProfile so RDNA 4 MHz offset mode (0 MHz) is NEVER warped to 1600 MHz!
        RadeonDriverReadback? currentRb = (_adlx != null && _adlx.IsAvailable)
            ? (_adlx.ReadDriverState() is { IsAvailable: true } freshRb ? freshRb : LastDriverReadback)
            : LastDriverReadback;
        var safe = ClampProfile(profile, DetectedGpu.Safety, currentRb);

        // PRIMARY ENGINE (v5.1.4): Official AMD ADLX (amdadlx64.dll) — verified live with fresh driver readback!
        if (_adlx != null && _adlx.IsAvailable)
        {
            var (adlxRes, rb) = _adlx.ApplyProfileLive(safe, DetectedGpu.Safety);
            LastDriverReadback = rb;
            return adlxRes;
        }

        if (_adlContext == IntPtr.Zero || _adlOd8Set == null || _primaryAdapterIndex < 0)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = true,
                Message = $"Profilo validato ({safe.MaxCoreClockMHz} MHz @ {safe.CoreVoltageOrOffsetMv} mV, VRAM {safe.VramClockMHz} MHz, PL {safe.PowerLimitPercent:+#;-#;0}%). Usa 'Esporta AMD Adrenalin .xml'."
            };
        }

        try
        {
            ReadLiveTelemetry();
            var limits = ReadOd8InitLimits(out int tableCount);

            bool IsSup(int id) => limits != null && id >= 0 && id < tableCount && limits[id].FeatureId != 0;
            int ClampDrv(int id, int val) => (limits != null && id >= 0 && id < tableCount && limits[id].Max >= limits[id].Min)
                ? Math.Clamp(val, limits[id].Min, limits[id].Max)
                : val;

            int appliedMaxClk = safe.MaxCoreClockMHz;
            int appliedMinClk = safe.MinCoreClockMHz;
            int appliedVolt = safe.CoreVoltageOrOffsetMv;
            int appliedVram = safe.VramClockMHz;
            int appliedPl = safe.PowerLimitPercent;

            var ops = new List<(int Slot, int Value, bool Reset)>();

            if (IsSup(Od8GfxClkFmax))
            {
                appliedMaxClk = ClampDrv(Od8GfxClkFmax, safe.MaxCoreClockMHz);
                ops.Add((Od8GfxClkFmax, appliedMaxClk, false));
            }
            if (IsSup(Od8GfxClkFmin))
            {
                appliedMinClk = ClampDrv(Od8GfxClkFmin, Math.Min(safe.MinCoreClockMHz, Math.Max(500, appliedMaxClk - 100)));
                ops.Add((Od8GfxClkFmin, appliedMinClk, false));
            }
            if (IsSup(Od8GfxClkVoltageRdna) && !DetectedGpu.Safety.UsesVoltageOffsetMv)
            {
                appliedVolt = ClampDrv(Od8GfxClkVoltageRdna, safe.CoreVoltageOrOffsetMv);
                ops.Add((Od8GfxClkVoltageRdna, appliedVolt, false));
            }
            else if (IsSup(Od8GfxClkVoltageLegacy) && !DetectedGpu.Safety.UsesVoltageOffsetMv)
            {
                appliedVolt = ClampDrv(Od8GfxClkVoltageLegacy, safe.CoreVoltageOrOffsetMv);
                ops.Add((Od8GfxClkVoltageLegacy, appliedVolt, false));
            }
            if (IsSup(Od8UclkFmax))
            {
                appliedVram = ClampDrv(Od8UclkFmax, safe.VramClockMHz);
                ops.Add((Od8UclkFmax, appliedVram, false));
            }
            if (IsSup(Od8MemoryTimingLevel))
            {
                int timingVal = safe.VramFastTiming ? 1 : limits![Od8MemoryTimingLevel].Default;
                ops.Add((Od8MemoryTimingLevel, ClampDrv(Od8MemoryTimingLevel, timingVal), false));
            }
            if (IsSup(Od8PowerPercentage))
            {
                appliedPl = ClampDrv(Od8PowerPercentage, safe.PowerLimitPercent);
                ops.Add((Od8PowerPercentage, appliedPl, false));
            }
            if (IsSup(Od8FanZeroRpm))
            {
                ops.Add((Od8FanZeroRpm, safe.ZeroRpmEnabled ? 1 : 0, false));
            }

            if (ops.Count == 0)
            {
                return new SmuApplyResult { Success = false, Message = "Nessuna funzione Overdrive8 modificabile esposta dal driver su questa GPU." };
            }

            // 1. Try atomic combined apply first
            int status = InvokeOd8SetRaw(tableCount, ops);
            if (status == 0)
            {
                return new SmuApplyResult
                {
                    Success = true,
                    SimulatedOnly = false,
                    Message = $"GPU LIVE APPLICATO ({DetectedGpu.AdapterName}): Core {appliedMinClk}–{appliedMaxClk} MHz @ {appliedVolt} mV • VRAM {appliedVram} MHz (Fast Timing {(safe.VramFastTiming ? "ON" : "Default")}) • PL {appliedPl:+#;-#;0}%!"
                };
            }

            // 2. Fallback: apply each slot individually ONLY while maintaining clock consistency
            // (never report Success=true on partial apply so caller knows state is incomplete!).
            int okSlots = 0;
            bool maxClockApplied = !ops.Any(o => o.Slot == Od8GfxClkFmax);
            foreach (var op in ops)
            {
                if (op.Slot == Od8GfxClkFmin && !maxClockApplied) continue;
                if (InvokeOd8SetRaw(tableCount, new[] { op }) == 0)
                {
                    okSlots++;
                    if (op.Slot == Od8GfxClkFmax) maxClockApplied = true;
                }
            }

            if (okSlots == ops.Count)
            {
                return new SmuApplyResult
                {
                    Success = true,
                    SimulatedOnly = false,
                    Message = $"GPU LIVE APPLICATO ({okSlots}/{ops.Count} parametri su {DetectedGpu.AdapterName}): Core {appliedMinClk}–{appliedMaxClk} MHz @ {appliedVolt} mV • VRAM {appliedVram} MHz • PL {appliedPl:+#;-#;0}%."
                };
            }

            if (okSlots > 0)
            {
                return new SmuApplyResult
                {
                    Success = false,
                    SimulatedOnly = false,
                    Message = $"⚠ Applicazione ADL Overdrive8 parziale ({okSlots}/{ops.Count} parametri su {DetectedGpu.AdapterName}, codice atomico {status}). Consigliato 'Ripristina Stock' o uso driver ADLX."
                };
            }

            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = false,
                Message = $"AMD Overdrive8 ha restituito codice {status} (verifica in AMD Adrenalin che Ottimizzazione sia sbloccata, oppure importa il profilo .xml)."
            };
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Message = $"Errore ADL Overdrive8 Set: {ex.Message}" };
        }
    }

    /// <summary>
    /// Resets AMD Radeon RX 6000 / 7000 / 9000 clocks, voltage, VRAM timing, and power limit back to safe factory defaults.
    /// </summary>
    public SmuApplyResult ResetGpuToStockLive()
    {
        if (!DetectedGpu.Safety.IsSupported)
        {
            return new SmuApplyResult { Success = true, SimulatedOnly = true, Message = "Impostazioni GPU ripristinate ai valori Stock." };
        }

        // PRIMARY ENGINE (v5.1.4): Official AMD ADLX Factory Reset + Readback!
        if (_adlx != null && _adlx.IsAvailable)
        {
            var (adlxRes, rb) = _adlx.ResetToFactoryLive();
            LastDriverReadback = rb;
            return adlxRes;
        }

        if (_adlContext == IntPtr.Zero || _primaryAdapterIndex < 0)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = "ADL/ADLX non inizializzato: ripristina Stock da AMD Adrenalin." };
        }

        try
        {
            if (_adlOd8Reset != null && _adlOd8Reset(_adlContext, _primaryAdapterIndex) == 0)
            {
                return new SmuApplyResult { Success = true, SimulatedOnly = false, Message = $"GPU {DetectedGpu.AdapterName} ripristinata LIVE ai valori Stock di fabbrica." };
            }

            var limits = ReadOd8InitLimits(out int tableCount);
            if (limits != null)
            {
                var resetOps = new List<(int Slot, int Value, bool Reset)>();
                foreach (int slot in new[] { Od8GfxClkFmax, Od8GfxClkFmin, Od8GfxClkVoltageRdna, Od8UclkFmax, Od8MemoryTimingLevel, Od8PowerPercentage, Od8FanZeroRpm })
                {
                    if (slot < tableCount && limits[slot].FeatureId != 0)
                    {
                        resetOps.Add((slot, limits[slot].Default, true));
                    }
                }

                if (resetOps.Count > 0 && InvokeOd8SetRaw(tableCount, resetOps) == 0)
                {
                    return new SmuApplyResult { Success = true, SimulatedOnly = false, Message = $"GPU {DetectedGpu.AdapterName} ripristinata LIVE a Stock (valori di fabbrica)." };
                }
            }
        }
        catch { }

        return new SmuApplyResult { Success = false, Message = "Ripristino Stock ADL non riuscito (ripristina da AMD Adrenalin)." };
    }

    /// <summary>
    /// Exports a native AMD Software: Adrenalin Edition compatible .xml tuning profile
    /// <summary>
    /// Exports a human-readable XML profile snapshot for backup/reference.
    /// NOTE: Live tuning uses AMD ADLX directly; Adrenalin XML import schema varies across driver branches.
    /// </summary>
    public static string ExportAdrenalinXml(RadeonTuningProfile profile, RadeonGpuInfo gpu)
    {
        var safe = ClampProfile(profile, gpu.Safety);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<!-- Generated by RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} © Hypekagest for {gpu.AdapterName} ({gpu.Safety.ArchitectureLabel}) -->");
        sb.AppendLine("<GPU>");
        sb.AppendLine($"  <ASIC Name=\"{System.Security.SecurityElement.Escape(gpu.AdapterName)}\" Architecture=\"{gpu.Generation}\">");
        sb.AppendLine("    <FEATURE ID=\"100\" Enabled=\"True\">"); // GPU Core Tuning
        sb.AppendLine($"      <STATES><STATE ID=\"0\" Enabled=\"True\" Value=\"{safe.MinCoreClockMHz}\"/><STATE ID=\"1\" Enabled=\"True\" Value=\"{safe.MaxCoreClockMHz}\"/></STATES>");
        sb.AppendLine("    </FEATURE>");
        sb.AppendLine("    <FEATURE ID=\"101\" Enabled=\"True\">"); // Voltage / Offset
        sb.AppendLine($"      <STATES><STATE ID=\"0\" Enabled=\"True\" Value=\"{safe.CoreVoltageOrOffsetMv}\"/></STATES>");
        sb.AppendLine("    </FEATURE>");
        sb.AppendLine("    <FEATURE ID=\"102\" Enabled=\"True\">"); // VRAM Clock + Fast Timing
        sb.AppendLine($"      <STATES><STATE ID=\"0\" Enabled=\"True\" Value=\"{safe.VramClockMHz}\"/><STATE ID=\"1\" Enabled=\"{(safe.VramFastTiming ? "True" : "False")}\" Value=\"{(safe.VramFastTiming ? 1 : 0)}\"/></STATES>");
        sb.AppendLine("    </FEATURE>");
        sb.AppendLine("    <FEATURE ID=\"103\" Enabled=\"True\">"); // Power Limit %
        sb.AppendLine($"      <STATES><STATE ID=\"0\" Enabled=\"True\" Value=\"{safe.PowerLimitPercent}\"/></STATES>");
        sb.AppendLine("    </FEATURE>");
        sb.AppendLine("    <FEATURE ID=\"104\" Enabled=\"True\">"); // Fan / Zero RPM
        sb.AppendLine($"      <STATES><STATE ID=\"0\" Enabled=\"{(safe.ZeroRpmEnabled ? "True" : "False")}\" Value=\"{safe.MaxFanSpeedPercent}\"/></STATES>");
        sb.AppendLine("    </FEATURE>");
        sb.AppendLine("  </ASIC>");
        sb.AppendLine("</GPU>");
        return sb.ToString();
    }

    private void TryInitializeAdl()
    {
        try
        {
            if (!NativeLibrary.TryLoad("atiadlxx.dll", typeof(RadeonGpuBridge).Assembly, DllImportSearchPath.System32, out _adlLib)) return;
            if (!NativeLibrary.TryGetExport(_adlLib, "ADL2_Main_Control_Create", out IntPtr pCreate)) return;
            if (!NativeLibrary.TryGetExport(_adlLib, "ADL2_Main_Control_Destroy", out IntPtr pDestroy)) return;
            if (!NativeLibrary.TryGetExport(_adlLib, "ADL2_Adapter_NumberOfAdapters_Get", out IntPtr pNum)) return;
            if (!NativeLibrary.TryGetExport(_adlLib, "ADL2_New_QueryPMLogData_Get", out IntPtr pPm)) return;

            var create = Marshal.GetDelegateForFunctionPointer<Adl2MainControlCreateDelegate>(pCreate);
            _adlDestroy = Marshal.GetDelegateForFunctionPointer<Adl2MainControlDestroyDelegate>(pDestroy);
            var getNum = Marshal.GetDelegateForFunctionPointer<Adl2AdapterNumberOfAdaptersGetDelegate>(pNum);
            _adlQueryPmLog = Marshal.GetDelegateForFunctionPointer<Adl2NewQueryPMLogDataGetDelegate>(pPm);

            if (NativeLibrary.TryGetExport(_adlLib, "ADL2_Overdrive8_Init_Setting_Get", out IntPtr pOd8Init))
                _adlOd8InitGet = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive8InitSettingGetDelegate>(pOd8Init);
            if (NativeLibrary.TryGetExport(_adlLib, "ADL2_Overdrive8_Setting_Set", out IntPtr pOd8Set))
                _adlOd8Set = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive8SettingSetDelegate>(pOd8Set);
            if (NativeLibrary.TryGetExport(_adlLib, "ADL2_Overdrive8_Setting_Reset", out IntPtr pOd8Reset))
                _adlOd8Reset = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive8SettingResetDelegate>(pOd8Reset);

            if (create(_mallocDelegate, 1, out _adlContext) == 0 && _adlContext != IntPtr.Zero)
            {
                if (getNum(_adlContext, out int count) == 0 && count > 0)
                {
                    _adapterCount = count;
                    int matchedIdx = -1;

                    // Multi-GPU safety: match exact PCI DeviceID or AdapterName via ADL2_Adapter_AdapterInfo_Get
                    // instead of blindly targeting adapter index 0!
                    if (NativeLibrary.TryGetExport(_adlLib, "ADL2_Adapter_AdapterInfo_Get", out IntPtr pInfoGet))
                    {
                        var getInfo = Marshal.GetDelegateForFunctionPointer<Adl2AdapterAdapterInfoGetDelegate>(pInfoGet);
                        int structSize = Marshal.SizeOf<AdlAdapterInfo>();
                        int totalBytes = structSize * count;
                        IntPtr buf = Marshal.AllocHGlobal(totalBytes);
                        try
                        {
                            for (int b = 0; b < totalBytes; b++) Marshal.WriteByte(buf, b, 0);
                            if (getInfo(_adlContext, buf, totalBytes) == 0)
                            {
                                for (int i = 0; i < count; i++)
                                {
                                    var info = Marshal.PtrToStructure<AdlAdapterInfo>(IntPtr.Add(buf, i * structSize));
                                    if (info.VendorId != 1002 && info.VendorId != 0x1002) continue;
                                    int devId = ParsePciDeviceId(info.PnpString ?? info.Udid ?? string.Empty);
                                    if (DetectedGpu.PciDeviceId > 0 && devId == DetectedGpu.PciDeviceId)
                                    {
                                        matchedIdx = info.AdapterIndex;
                                        break;
                                    }
                                    if (matchedIdx < 0 && !string.IsNullOrWhiteSpace(info.AdapterName) &&
                                        DetectedGpu.AdapterName.Contains(info.AdapterName.Trim(), StringComparison.OrdinalIgnoreCase))
                                    {
                                        matchedIdx = info.AdapterIndex;
                                    }
                                }
                            }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }

                    // Only fall back to index 0 when there is a single ADL adapter (unambiguous single-GPU PC)
                    if (matchedIdx < 0 && count == 1)
                        matchedIdx = 0;

                    _primaryAdapterIndex = matchedIdx;
                    if (_primaryAdapterIndex >= 0)
                    {
                        DetectedGpu = new RadeonGpuInfo
                        {
                            AdapterName = DetectedGpu.AdapterName,
                            PnpDeviceId = DetectedGpu.PnpDeviceId,
                            VendorName = DetectedGpu.VendorName,
                            PciDeviceId = DetectedGpu.PciDeviceId,
                            VramTotalGB = DetectedGpu.VramTotalGB,
                            DriverVersion = DetectedGpu.DriverVersion,
                            IsAdlAvailable = true,
                            IsResizableBarLikely = DetectedGpu.IsResizableBarLikely,
                            Generation = DetectedGpu.Generation,
                            Safety = DetectedGpu.Safety,
                            CompatibilityNotice = DetectedGpu.CompatibilityNotice + " • AMD ADL Overdrive8 connesso!"
                        };
                    }
                }
            }
        }
        catch { }
    }

    private static int ParsePciDeviceId(string pnp)
    {
        var m = Regex.Match(pnp, @"DEV_([0-9A-Fa-f]{4})");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int id))
            return id;
        return 0;
    }

    public void Dispose()
    {
        lock (_adlLock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _adlx?.Dispose(); } catch { }
            _adlx = null;
            if (_adlContext != IntPtr.Zero && _adlDestroy != null)
            {
                try { _adlDestroy(_adlContext); } catch { }
                _adlContext = IntPtr.Zero;
            }
            // Do NOT call NativeLibrary.Free(_adlLib) on atiadlxx.dll during process teardown
            // (prevents ucrtbase.dll 0xc0000409 if AMD ADL worker threads are still unwinding).
            _adlLib = IntPtr.Zero;
        }
    }
}
