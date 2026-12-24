namespace RyzenTuner.Models;

// =========================================================================
// v5.1.0 — DRAM OC LAB MODELS (DDR4 / DDR5, XMP / EXPO, WEB PRESETS & ML)
// =========================================================================

public enum DramDieType
{
    AutoDetect,
    Ddr4SamsungBDie,
    Ddr4SamsungCDie,
    Ddr4HynixCjr,
    Ddr4HynixDjr,
    Ddr4MicronRevE,
    Ddr4UniversalSafe,
    Ddr5HynixADie,
    Ddr5HynixMDie,
    Ddr5SamsungBDie,
    Ddr5MicronSafe
}

public sealed class DramOcPreset
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string SourceBadge { get; init; } = "Community Web";
    public bool IsDdr5 { get; init; }
    public DramDieType DieType { get; init; }
    public string TierLabel { get; init; } = "Daily";
    public int TargetSpeedMtps { get; init; } // e.g. 3600 MHz (DDR4) or 6000 MT/s (DDR5)
    public int TargetFclkMHz { get; init; }
    public bool ForceUclk1To1 { get; init; } = true;

    // Primary Timings
    public int Tcl { get; init; }
    public int Trcdrd { get; init; }
    public int Trcdwr { get; init; }
    public int Trp { get; init; }
    public int Tras { get; init; }
    public int Trc { get; init; }

    // Secondary & Refresh Timings
    public int Trfc { get; init; }
    public int Trefi { get; init; }
    public int Trrds { get; init; }
    public int Trrdl { get; init; }
    public int Tfaw { get; init; }
    public int Twtrs { get; init; }
    public int Twtrl { get; init; }
    public int Twr { get; init; }
    public int Trtp { get; init; }
    public int TrdrdScl { get; init; }
    public int TwrwrScl { get; init; }
    public bool GearDownMode { get; init; } = true;
    public string CommandRate { get; init; } = "1T";

    // Gaming Latency & Dual-Rank / Interleaving Subtimings (1% Low FPS boosters)
    public int Tcke { get; init; } = 0;                            // 0 = Auto (safe for Ryzen Master without PDM control)
    public int TrdrdSd { get; init; } = 5;
    public int TrdrdDd { get; init; } = 5;
    public int TwrwrSd { get; init; } = 7;
    public int TwrwrDd { get; init; } = 7;
    public bool BankGroupSwapEnabled { get; init; } = false;       // BGS Disabled = lower gaming latency
    public bool BankGroupSwapAltEnabled { get; init; } = true;     // BGS Alt Enabled = higher 1% Low FPS on Ryzen
    public bool PowerDownModeEnabled { get; init; } = false;       // PDM Disabled on DDR4 (matched to MCR on AM5 DDR5)
    public string ProcOdtOhms { get; init; } = "Auto";             // Always Auto by default (forcing wrong Ohm breaks AGESA POST)
    public bool KeepRiskySubtimingsAuto { get; init; } = true;     // Keeps SD/DD/SC/tCKE/Trfc2/Trfc4/ProcODT/RTT on Auto for safe POST
    public bool KeepAuxVoltagesAuto { get; init; } = false;        // True on live/XMP-stock Safe presets (keeps PMIC VDD/VTT/VDDP/VDDG Auto to avoid RM 1.342V cap)

    // Voltages (strictly safe daily envelope)
    public double VdimmVolts { get; init; }
    public double VddqVolts { get; init; }
    public double VsocVolts { get; init; }
    public double VddioVolts { get; init; }

    public string Notes { get; init; } = string.Empty;

    public string SpeedUnit => IsDdr5 ? "MT/s" : "MHz";
    public string CompactSummary =>
        $"{(IsDdr5 ? "DDR5" : "DDR4")} {TargetSpeedMtps} {SpeedUnit} • CL{Tcl}-{Trcdrd}-{Trp}-{Tras} • tRC {Trc} • tRFC {Trfc}{(Trefi > 0 ? $" • tREFI {Trefi}" : "")} • {VdimmVolts:F2}V";
    public override string ToString() => $"{Name} ({TargetSpeedMtps} {SpeedUnit} CL{Tcl})";
}

public sealed class DramStabilityTestResult
{
    public bool Passed { get; init; }
    public int BitErrorsDetected { get; init; }
    public double ReadBandwidthGBs { get; init; }
    public double WriteBandwidthGBs { get; init; }
    public double CopyBandwidthGBs { get; init; }
    public double MeasuredLatencyNs { get; init; }
    public double DurationSeconds { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class DramMlPrediction
{
    public DramOcPreset RecommendedPreset { get; init; } = new();
    public double PredictedStabilityPercent { get; init; }
    public double EstimatedLatencyGainNs { get; init; }
    public double EstimatedGamingLowFpsGainPercent { get; init; }
    public int LocalSamples { get; init; }
    public int FleetSamples { get; init; }
    public string Rationale { get; init; } = string.Empty;
}

public sealed class DramStickIdentity
{
    public bool IsDetected { get; init; }
    public string DetectionSource { get; init; } = "In attesa lettura SPD";
    public int StickCount { get; init; }
    public string ModuleManufacturer { get; init; } = "-";
    public string PartNumber { get; init; } = "-";
    public string DramChipManufacturer { get; init; } = "Sconosciuto";
    public int DieDensityMbit { get; init; }
    public int DramStepping { get; init; }
    public string RankLabel { get; init; } = "-";
    public bool HasXmp { get; init; }
    public bool HasExpo { get; init; }
    public DramDieType DetectedDieType { get; init; } = DramDieType.AutoDetect;
    public string DetectedDieLabel { get; init; } = "Non ancora rilevato";
    public string RecommendedPresetId { get; init; } = string.Empty;
    public string ConfidenceLabel { get; init; } = "-";
    public string Summary { get; init; } = "Clicca 'Leggi Chip RAM (SPD)' per identificare marca, modello e die reale montato sui banchi.";
}

// =========================================================================
// v5.1.0 — AMD RADEON GPU LAB MODELS (EXCLUSIVELY RX 6000 / 7000 / 9000)
// =========================================================================

public enum RadeonRdnaGeneration
{
    Unsupported,
    Rdna2Rx6000, // RX 6400 .. RX 6950 XT (Navi 21/22/23/24)
    Rdna3Rx7000, // RX 7600 .. RX 7900 XTX (Navi 31/32/33)
    Rdna4Rx9000  // RX 9060 / 9060 XT / 9070 / 9070 XT (Navi 44/48)
}

public sealed class RadeonGpuSafetyEnvelope
{
    public RadeonRdnaGeneration Generation { get; init; }
    public string ArchitectureLabel { get; init; } = "Non Supportata";
    public bool IsSupported { get; init; }
    public bool UsesVoltageOffsetMv { get; init; } // True on RDNA 4 (RX 9000), absolute mV on RDNA 2/3
    public int MinCoreClockMHz { get; init; } = 500;
    public int DefaultMaxCoreClockMHz { get; init; } = 2400;
    public int HardMaxCoreClockMHz { get; init; } = 3100;
    public int DefaultVoltageMv { get; init; } = 1150; // or -40 mV offset on RDNA 4
    public int MinSafeVoltageMv { get; init; } = 900;  // or -120 mV offset on RDNA 4
    public int MaxSafeVoltageMv { get; init; } = 1200; // or 0 mV offset on RDNA 4
    public int DefaultVramClockMHz { get; init; } = 2000;
    public int HardMaxVramClockMHz { get; init; } = 2750;
    public int MinPowerLimitPct { get; init; } = -10;
    public int MaxPowerLimitPct { get; init; } = 15;
    public int MaxSafeHotspotC { get; init; } = 105;
}

public sealed class RadeonGpuInfo
{
    public string AdapterName { get; init; } = "Nessuna GPU AMD RX 6000–9000 rilevata";
    public string PnpDeviceId { get; init; } = string.Empty;
    public string VendorName { get; init; } = "Unknown";
    public int PciDeviceId { get; init; }
    public double VramTotalGB { get; init; }
    public string DriverVersion { get; init; } = "-";
    public bool IsAdlAvailable { get; init; }
    public bool IsResizableBarLikely { get; init; }
    public RadeonRdnaGeneration Generation { get; init; } = RadeonRdnaGeneration.Unsupported;
    public RadeonGpuSafetyEnvelope Safety { get; init; } = new();
    public string CompatibilityNotice { get; init; } = string.Empty;
}

public sealed class RadeonGpuLiveTelemetry
{
    public bool IsLiveData { get; init; }
    public int CoreClockMHz { get; init; }
    public int MemoryClockMHz { get; init; }
    public int CoreVoltageMv { get; init; }
    public double EdgeTempC { get; init; }
    public double HotspotTempC { get; init; }
    public double HotspotDeltaC => (HotspotTempC > 10 && EdgeTempC > 10) ? Math.Round(HotspotTempC - EdgeTempC, 1) : 0;
    public double BoardPowerWatts { get; init; }
    public int FanRpm { get; init; }
    public int FanPercent { get; init; }
    public int VramUsedMB { get; init; }
    public string FanRpmDisplay => FanRpm > 0
        ? (FanPercent > 0 ? $"{FanRpm} RPM ({FanPercent}%)" : $"{FanRpm} RPM")
        : (SourceLabel.Contains("Zero-RPM", StringComparison.OrdinalIgnoreCase) ? "0 RPM (Zero-RPM)" : "0 RPM");
    public string VramUsedDisplay => VramUsedMB > 0
        ? $"VRAM: {VramUsedMB} MB usati"
        : $"VRAM: {MemoryClockMHz} MHz";
    public int GpuLoadPercent { get; init; }
    public int CurrentFps { get; init; }
    public string ThermalPasteHealth { get; init; } = "N/D";
    public string ThermalPasteColorHex { get; init; } = "#98A2B3";
    public string SourceLabel { get; init; } = "Rilevamento WMI";
}

public sealed class RadeonFanCurvePoint
{
    public int TempC { get; set; }
    public int FanPercent { get; set; }
}

public sealed class RadeonDriverReadback
{
    public bool IsAvailable { get; init; }
    public bool IsAtFactory { get; init; } = true;
    public int MinCoreClockMHz { get; init; } = 500;
    public int MaxCoreClockMHz { get; init; } = 2400;
    public int CoreVoltageMv { get; init; } = 1150;
    public int VramClockMHz { get; init; } = 2000;
    public bool VramFastTiming { get; init; }
    public int PowerLimitPercent { get; init; }
    public bool ZeroRpmSupported { get; init; }
    public bool ZeroRpmEnabled { get; init; }
    public bool HasFanCurve { get; init; }
    public List<RadeonFanCurvePoint> FanCurvePoints { get; init; } = new();

    // Real VBIOS hardware ranges reported by ADLX
    public int HwMinCoreLo { get; init; } = 500;
    public int HwMinCoreHi { get; init; } = 3000;
    public int HwMaxCoreLo { get; init; } = 500;
    public int HwMaxCoreHi { get; init; } = 3000;
    public int HwVoltageLo { get; init; } = 825;
    public int HwVoltageHi { get; init; } = 1200;
    public int HwVramLo { get; init; } = 1500;
    public int HwVramHi { get; init; } = 2750;
    public int HwPowerLimitLo { get; init; } = -10;
    public int HwPowerLimitHi { get; init; } = 15;
    public int HwFanSpeedLo { get; init; } = 20;
    public int HwFanSpeedHi { get; init; } = 100;
    public int HwFanTempLo { get; init; } = 25;
    public int HwFanTempHi { get; init; } = 100;

    /// <summary>True on RDNA 4 (RX 9000) where ADLX exposes core clock as MHz offset (e.g. -500..+1000 MHz) instead of absolute MHz.</summary>
    public bool UsesCoreClockOffsetMHz => IsAvailable && (HwMaxCoreLo < 0 || HwMaxCoreHi <= 1200);
    /// <summary>True on RDNA 4 (RX 9000) where ADLX exposes voltage as negative mV offset (e.g. -200..0 mV).</summary>
    public bool UsesVoltageOffsetMvFromHw => IsAvailable && (HwVoltageLo < 0 || HwVoltageHi <= 200);

    public string Summary { get; init; } = "In attesa lettura driver ADLX...";
}

public sealed class RadeonTuningProfile
{
    public string Name { get; set; } = "Radeon Daily Undervolt";
    public int MinCoreClockMHz { get; set; } = 2100;
    public int MaxCoreClockMHz { get; set; } = 2550;
    public int CoreVoltageOrOffsetMv { get; set; } = 1080; // Absolute mV (RDNA 2/3) or negative offset mV (RDNA 4)
    public int VramClockMHz { get; set; } = 2150;
    public bool VramFastTiming { get; set; } = true;
    public int PowerLimitPercent { get; set; } = 10;
    public bool ZeroRpmEnabled { get; set; } = true;
    public int MaxFanSpeedPercent { get; set; } = 75;
    public bool CustomFanCurveEnabled { get; set; } = true;
    public bool FixedFanSpeedEnabled { get; set; }
    public int FixedFanSpeedPercent { get; set; } = 55;
    public int[] FanTempsC { get; set; } = new[] { 35, 50, 65, 78, 88 };
    public int[] FanSpeedsPct { get; set; } = new[] { 28, 38, 52, 68, 82 };
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public enum HudPosition
{
    TopLeft,
    TopCenter,
    TopRight,
    BottomLeft,
    BottomRight
}

public sealed class HudOverlaySettings
{
    public HudPosition Position { get; set; } = HudPosition.TopLeft;
    public bool IsVerticalLayout { get; set; }
    public int OpacityPercent { get; set; } = 86;
    public int FontSize { get; set; } = 11;

    // CPU metrics toggles
    public bool ShowProfile { get; set; } = true;
    public bool ShowCpuClock { get; set; } = true;
    public bool ShowCpuLoad { get; set; } = true;
    public bool ShowCpuTemp { get; set; } = true;
    public bool ShowVdroop { get; set; } = true;
    public bool ShowCpuPower { get; set; } = true;
    public bool ShowLimiter { get; set; } = true;

    // GPU metrics toggles (AMD Radeon RX 6000–9000)
    public bool ShowGpuClockVram { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public bool ShowGpuPowerFan { get; set; } = true;

    // Frametime & 1% Low Stutter Monitor toggle
    public bool ShowFrametime { get; set; } = true;
}

public sealed class HudTelemetrySnapshot
{
    public string Profile { get; init; } = "PBO2";
    public string CpuClock { get; init; } = "0 MHz";
    public string CpuLoad { get; init; } = "0%";
    public string CpuTemp { get; init; } = "0°C";
    public string Vdroop { get; init; } = "-";
    public string VdroopHex { get; init; } = "#43C481";
    public string CpuPower { get; init; } = "0W";
    public string Limiter { get; init; } = "LIBERO";
    public string LimiterHex { get; init; } = "#43C481";
    public bool HasGpuData { get; init; }
    public string GpuClockVram { get; init; } = "-";
    public string GpuTemp { get; init; } = "-";
    public string GpuPowerFan { get; init; } = "-";
    public string FrametimeText { get; init; } = "-";
    public string FrametimeHex { get; init; } = "#43C481";
}

public sealed class RadeonAutoTuneResult
{
    public bool Success { get; init; }
    public RadeonTuningProfile BestProfile { get; init; } = new();
    public bool VramEccRegressionDetected { get; init; }
    public int OptimalVramClockMHz { get; init; }
    public double PeakHotspotTempC { get; init; }
    public double PeakHotspotDeltaC { get; init; }
    public double ComputeGainPercent { get; init; }
    public string Summary { get; init; } = string.Empty;
}
