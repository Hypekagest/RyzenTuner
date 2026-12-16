namespace RyzenTuner.Models;

// =========================================================================
// v5.1.0 — DRAM OC LAB MODELS (DDR4 / DDR5, XMP / EXPO, WEB PRESETS & ML)
// =========================================================================

public enum DramDieType
{
    AutoDetect,
    Ddr4SamsungBDie,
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
    public int GpuLoadPercent { get; init; }
    public string ThermalPasteHealth { get; init; } = "N/D";
    public string ThermalPasteColorHex { get; init; } = "#98A2B3";
    public string SourceLabel { get; init; } = "Rilevamento WMI";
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
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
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
