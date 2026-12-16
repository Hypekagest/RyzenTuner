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

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlCreateDelegate(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlDestroyDelegate(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterNumberOfAdaptersGetDelegate(IntPtr context, out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2NewQueryPMLogDataGetDelegate(IntPtr context, int adapterIndex, ref AdlPmLogDataOutput output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8InitSettingGetDelegate(IntPtr context, int adapterIndex, ref AdlOd8InitSetting output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8SettingSetDelegate(IntPtr context, int adapterIndex, ref AdlOd8SetSetting input, ref AdlOd8CurrentSetting output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive8SettingResetDelegate(IntPtr context, int adapterIndex);

    private readonly AdlMainMallocCallback _mallocDelegate;
    private Adl2MainControlDestroyDelegate? _adlDestroy;
    private Adl2NewQueryPMLogDataGetDelegate? _adlQueryPmLog;
    private Adl2Overdrive8InitSettingGetDelegate? _adlOd8InitGet;
    private Adl2Overdrive8SettingSetDelegate? _adlOd8Set;
    private Adl2Overdrive8SettingResetDelegate? _adlOd8Reset;

    // RDNA 2 / 3 / 4 Overdrive8 requires 48 slots (indices 36 = VRAM Timing, 37 = Core Voltage mV!)
    private const int Od8MaxFeatures = 48;
    private const int Od8GfxClkFmax = 0;
    private const int Od8GfxClkFmin = 1;
    private const int Od8GfxClkVoltageLegacy = 7;
    private const int Od8UclkFmax = 8;
    private const int Od8PowerPercentage = 9;
    private const int Od8FanZeroRpm = 15;
    private const int Od8MemoryTimingLevel = 36;
    private const int Od8GfxClkVoltageRdna = 37;

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8SingleInitSetting
    {
        public int FeatureId;
        public int MinValue;
        public int MaxValue;
        public int DefaultValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8InitSetting
    {
        public int Count;
        public int Overdrive8Capabilities;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = Od8MaxFeatures)]
        public AdlOd8SingleInitSetting[] Settings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8SingleSetSetting
    {
        public int Value;
        public int Requested;
        public int Reset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8SetSetting
    {
        public int Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = Od8MaxFeatures)]
        public AdlOd8SingleSetSetting[] Settings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8CurrentSetting
    {
        public int Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = Od8MaxFeatures)]
        public int[] Settings;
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

    public RadeonGpuInfo DetectedGpu { get; private set; }

    public RadeonGpuBridge()
    {
        _mallocDelegate = size => Marshal.AllocHGlobal(size);
        DetectedGpu = DetectSupportedRadeonGpu();
        if (DetectedGpu.Safety.IsSupported)
        {
            TryInitializeAdl();
        }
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
        return gen switch
        {
            RadeonRdnaGeneration.Rdna4Rx9000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = "RDNA 4 • AMD Radeon RX 9000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = true, // RDNA 4 uses negative voltage offset (-mV)
                MinCoreClockMHz = 1800,
                DefaultMaxCoreClockMHz = name.Contains("9070 XT", StringComparison.OrdinalIgnoreCase) ? 3050 : 2800,
                HardMaxCoreClockMHz = 3450,
                DefaultVoltageMv = -45,
                MinSafeVoltageMv = -120,
                MaxSafeVoltageMv = 0,
                DefaultVramClockMHz = 2650,
                HardMaxVramClockMHz = 2850,
                MinPowerLimitPct = -30,
                MaxPowerLimitPct = 10,
                MaxSafeHotspotC = 100
            },
            RadeonRdnaGeneration.Rdna3Rx7000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = "RDNA 3 • AMD Radeon RX 7000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = false,
                MinCoreClockMHz = 1600,
                DefaultMaxCoreClockMHz = name.Contains("7900", StringComparison.OrdinalIgnoreCase) ? 2750 : 2600,
                HardMaxCoreClockMHz = 3200,
                DefaultVoltageMv = 1100,
                MinSafeVoltageMv = 950,
                MaxSafeVoltageMv = 1175,
                DefaultVramClockMHz = 2550,
                HardMaxVramClockMHz = 2750,
                MinPowerLimitPct = -10,
                MaxPowerLimitPct = 15,
                MaxSafeHotspotC = 105
            },
            RadeonRdnaGeneration.Rdna2Rx6000 => new RadeonGpuSafetyEnvelope
            {
                Generation = gen,
                ArchitectureLabel = "RDNA 2 • AMD Radeon RX 6000 Series",
                IsSupported = true,
                UsesVoltageOffsetMv = false,
                MinCoreClockMHz = 1500,
                DefaultMaxCoreClockMHz = name.Contains("69", StringComparison.OrdinalIgnoreCase) || name.Contains("68", StringComparison.OrdinalIgnoreCase) ? 2450 : 2600,
                HardMaxCoreClockMHz = 2900,
                DefaultVoltageMv = 1075,
                MinSafeVoltageMv = 925,
                MaxSafeVoltageMv = 1200,
                DefaultVramClockMHz = 2100,
                HardMaxVramClockMHz = 2312,
                MinPowerLimitPct = -10,
                MaxPowerLimitPct = 15,
                MaxSafeHotspotC = 105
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
        if (!DetectedGpu.Safety.IsSupported || _adlContext == IntPtr.Zero || _adlQueryPmLog == null || _primaryAdapterIndex < 0)
        {
            return new RadeonGpuLiveTelemetry
            {
                IsLiveData = false,
                ThermalPasteHealth = DetectedGpu.Safety.IsSupported ? "Driver Adrenalin ADL non attivo" : "GPU non RX 6000–9000",
                ThermalPasteColorHex = "#98A2B3",
                SourceLabel = DetectedGpu.Safety.IsSupported ? "Adrenalin XML / Safe Mode" : "Esclusa (Solo RX 6000–9000)"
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

                if (hot <= 0 && edge > 0) hot = edge;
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

    public static (string Label, string ColorHex) EvaluateThermalPasteHealth(double hotspotDeltaC, double hotspotTempC)
    {
        if (hotspotTempC <= 10) return ("In attesa carico", "#98A2B3");
        if (hotspotDeltaC >= 28 || hotspotTempC >= 102)
            return ($"⚠ CRITICO (ΔT {hotspotDeltaC:F0}°C — Probabile Pump-Out Pasta Termica!)", "#E05D66");
        if (hotspotDeltaC >= 20 || hotspotTempC >= 92)
            return ($"Discreto (ΔT {hotspotDeltaC:F0}°C — Monitorare Hotspot)", "#E5A93C");
        return ($"Eccellente (ΔT {hotspotDeltaC:F0}°C — Pasta Termica Sana)", "#43C481");
    }

    /// <summary>
    /// Clamps a RadeonTuningProfile strictly within the GPU's RDNA 2 / 3 / 4 hardware safety envelope.
    /// </summary>
    public static RadeonTuningProfile ClampProfile(RadeonTuningProfile profile, RadeonGpuSafetyEnvelope env)
    {
        int maxClk = Math.Clamp(profile.MaxCoreClockMHz, env.MinCoreClockMHz, env.HardMaxCoreClockMHz);
        int minClk = Math.Clamp(profile.MinCoreClockMHz, 500, Math.Max(500, maxClk - 100));
        int volt = Math.Clamp(profile.CoreVoltageOrOffsetMv, env.MinSafeVoltageMv, env.MaxSafeVoltageMv);
        int vram = Math.Clamp(profile.VramClockMHz, 1000, env.HardMaxVramClockMHz);
        int pwr = Math.Clamp(profile.PowerLimitPercent, env.MinPowerLimitPct, env.MaxPowerLimitPct);

        return new RadeonTuningProfile
        {
            Name = profile.Name,
            MinCoreClockMHz = minClk,
            MaxCoreClockMHz = maxClk,
            CoreVoltageOrOffsetMv = volt,
            VramClockMHz = vram,
            VramFastTiming = profile.VramFastTiming,
            PowerLimitPercent = pwr,
            ZeroRpmEnabled = profile.ZeroRpmEnabled,
            MaxFanSpeedPercent = Math.Clamp(profile.MaxFanSpeedPercent, 35, 100),
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Applies a RadeonTuningProfile LIVE to AMD Radeon RX 6000 / 7000 / 9000 via official
    /// AMD ADL2 Overdrive8 (ADL2_Overdrive8_Setting_Set), strictly clamped to BOTH
    /// RadeonGpuSafetyEnvelope AND the GPU's hardware min/max ranges.
    /// </summary>
    public SmuApplyResult ApplyProfileLive(RadeonTuningProfile profile)
    {
        if (!DetectedGpu.Safety.IsSupported)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = DetectedGpu.CompatibilityNotice };
        }

        var safe = ClampProfile(profile, DetectedGpu.Safety);
        if (_adlContext == IntPtr.Zero || _adlOd8Set == null || _primaryAdapterIndex < 0)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = true,
                Message = $"Profilo validato ({safe.MaxCoreClockMHz} MHz @ {safe.CoreVoltageOrOffsetMv} mV, VRAM {safe.VramClockMHz} MHz, PL {safe.PowerLimitPercent:+#;-#;0}%). ADL2 Overdrive8 Write non esposto dal driver: usa 'Esporta AMD Adrenalin .xml' per applicarlo."
            };
        }

        try
        {
            // Ensure active adapter index is resolved
            ReadLiveTelemetry();

            var initOut = new AdlOd8InitSetting
            {
                Count = Od8MaxFeatures,
                Settings = new AdlOd8SingleInitSetting[Od8MaxFeatures]
            };

            AdlOd8SingleInitSetting[]? limits = null;
            int tableCount = Od8MaxFeatures;
            if (_adlOd8InitGet != null && _adlOd8InitGet(_adlContext, _primaryAdapterIndex, ref initOut) == 0 && initOut.Settings != null)
            {
                tableCount = Math.Clamp(initOut.Count, 10, Od8MaxFeatures);
                limits = initOut.Settings;
            }

            bool IsFeatureSupported(int id) =>
                limits != null && id >= 0 && id < tableCount && limits[id].FeatureId != 0;

            int ClampDriver(int id, int val)
            {
                if (limits != null && id >= 0 && id < tableCount && limits[id].MaxValue >= limits[id].MinValue && limits[id].MaxValue > 0)
                {
                    return Math.Clamp(val, limits[id].MinValue, limits[id].MaxValue);
                }
                return val;
            }

            var setReq = new AdlOd8SetSetting
            {
                Count = tableCount,
                Settings = new AdlOd8SingleSetSetting[Od8MaxFeatures]
            };
            var curOut = new AdlOd8CurrentSetting
            {
                Count = tableCount,
                Settings = new int[Od8MaxFeatures]
            };

            int appliedMaxClk = safe.MaxCoreClockMHz;
            int appliedMinClk = safe.MinCoreClockMHz;
            int appliedVolt = safe.CoreVoltageOrOffsetMv;
            int appliedVram = safe.VramClockMHz;
            int appliedPl = safe.PowerLimitPercent;

            // ONLY set Requested = 1 on indices explicitly marked supported (FeatureId != 0)
            // — requesting an unsupported OD8 slot (e.g. legacy slot 7 on RDNA 2) causes ADL_ERR_NOT_SUPPORTED (-8)!
            if (IsFeatureSupported(Od8GfxClkFmax))
            {
                appliedMaxClk = ClampDriver(Od8GfxClkFmax, safe.MaxCoreClockMHz);
                setReq.Settings[Od8GfxClkFmax] = new AdlOd8SingleSetSetting { Value = appliedMaxClk, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8GfxClkFmin))
            {
                appliedMinClk = ClampDriver(Od8GfxClkFmin, Math.Min(safe.MinCoreClockMHz, appliedMaxClk - 100));
                setReq.Settings[Od8GfxClkFmin] = new AdlOd8SingleSetSetting { Value = appliedMinClk, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8GfxClkVoltageRdna))
            {
                appliedVolt = ClampDriver(Od8GfxClkVoltageRdna, safe.CoreVoltageOrOffsetMv);
                setReq.Settings[Od8GfxClkVoltageRdna] = new AdlOd8SingleSetSetting { Value = appliedVolt, Requested = 1, Reset = 0 };
            }
            else if (IsFeatureSupported(Od8GfxClkVoltageLegacy) && !DetectedGpu.Safety.UsesVoltageOffsetMv)
            {
                appliedVolt = ClampDriver(Od8GfxClkVoltageLegacy, safe.CoreVoltageOrOffsetMv);
                setReq.Settings[Od8GfxClkVoltageLegacy] = new AdlOd8SingleSetSetting { Value = appliedVolt, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8UclkFmax))
            {
                appliedVram = ClampDriver(Od8UclkFmax, safe.VramClockMHz);
                setReq.Settings[Od8UclkFmax] = new AdlOd8SingleSetSetting { Value = appliedVram, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8MemoryTimingLevel))
            {
                int timingVal = safe.VramFastTiming ? 1 : (limits![Od8MemoryTimingLevel].DefaultValue);
                timingVal = Math.Clamp(timingVal, limits![Od8MemoryTimingLevel].MinValue, limits[Od8MemoryTimingLevel].MaxValue);
                setReq.Settings[Od8MemoryTimingLevel] = new AdlOd8SingleSetSetting { Value = timingVal, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8PowerPercentage))
            {
                appliedPl = Math.Clamp(safe.PowerLimitPercent, limits![Od8PowerPercentage].MinValue, limits[Od8PowerPercentage].MaxValue);
                setReq.Settings[Od8PowerPercentage] = new AdlOd8SingleSetSetting { Value = appliedPl, Requested = 1, Reset = 0 };
            }
            if (IsFeatureSupported(Od8FanZeroRpm))
            {
                setReq.Settings[Od8FanZeroRpm] = new AdlOd8SingleSetSetting { Value = safe.ZeroRpmEnabled ? 1 : 0, Requested = 1, Reset = 0 };
            }

            int status = _adlOd8Set(_adlContext, _primaryAdapterIndex, ref setReq, ref curOut);
            if (status == 0)
            {
                return new SmuApplyResult
                {
                    Success = true,
                    SimulatedOnly = false,
                    Message = $"GPU LIVE APPLICATO ({DetectedGpu.AdapterName}): Core {appliedMinClk}–{appliedMaxClk} MHz @ {appliedVolt} mV • VRAM {appliedVram} MHz (Fast Timing {(safe.VramFastTiming ? "ON" : "Default")}) • PL {appliedPl:+#;-#;0}%!"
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
        if (!DetectedGpu.Safety.IsSupported || _adlContext == IntPtr.Zero || _primaryAdapterIndex < 0)
        {
            return new SmuApplyResult { Success = true, SimulatedOnly = true, Message = "Impostazioni GPU ripristinate ai valori Stock." };
        }

        try
        {
            if (_adlOd8Reset != null && _adlOd8Reset(_adlContext, _primaryAdapterIndex) == 0)
            {
                return new SmuApplyResult { Success = true, SimulatedOnly = false, Message = $"GPU {DetectedGpu.AdapterName} ripristinata LIVE ai valori Stock di fabbrica via ADL2 Overdrive8." };
            }

            if (_adlOd8Set != null && _adlOd8InitGet != null)
            {
                var initOut = new AdlOd8InitSetting { Count = Od8MaxFeatures, Settings = new AdlOd8SingleInitSetting[Od8MaxFeatures] };
                int tableCount = Od8MaxFeatures;
                AdlOd8SingleInitSetting[]? limits = null;
                if (_adlOd8InitGet(_adlContext, _primaryAdapterIndex, ref initOut) == 0 && initOut.Settings != null)
                {
                    tableCount = Math.Clamp(initOut.Count, 10, Od8MaxFeatures);
                    limits = initOut.Settings;
                }

                var resetReq = new AdlOd8SetSetting { Count = tableCount, Settings = new AdlOd8SingleSetSetting[Od8MaxFeatures] };
                var curOut = new AdlOd8CurrentSetting { Count = tableCount, Settings = new int[Od8MaxFeatures] };
                for (int i = 0; i < tableCount; i++)
                {
                    if (limits != null && limits[i].FeatureId != 0)
                    {
                        resetReq.Settings[i] = new AdlOd8SingleSetSetting { Value = limits[i].DefaultValue, Requested = 0, Reset = 1 };
                    }
                }
                if (_adlOd8Set(_adlContext, _primaryAdapterIndex, ref resetReq, ref curOut) == 0)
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
    /// for 1-click import inside Adrenalin Performance -> Tuning.
    /// </summary>
    public static string ExportAdrenalinXml(RadeonTuningProfile profile, RadeonGpuInfo gpu)
    {
        var safe = ClampProfile(profile, gpu.Safety);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<!-- Generated by RyzenTuner v5.1.0 © Hypekagest for {gpu.AdapterName} ({gpu.Safety.ArchitectureLabel}) -->");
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
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out _adlLib)) return;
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
                    _primaryAdapterIndex = 0;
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
        if (_adlContext != IntPtr.Zero && _adlDestroy != null)
        {
            try { _adlDestroy(_adlContext); } catch { }
            _adlContext = IntPtr.Zero;
        }
        if (_adlLib != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_adlLib); } catch { }
            _adlLib = IntPtr.Zero;
        }
    }
}
