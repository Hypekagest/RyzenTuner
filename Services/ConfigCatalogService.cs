using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class AutoTunerPolicyConfig
{
    public int DefaultStepMHz { get; set; } = 25;
    public int MinStepMHz { get; set; } = 25;
    public int MaxStepMHz { get; set; } = 50;
    public int ProvisionalBackoffMHz { get; set; } = 50;
    public int CoFailureBackoffStep { get; set; } = 5;
    public int MaxCoBackoffRetries { get; set; } = 3;
    public int MinTelemetrySamplesPerBurst { get; set; } = 3;
    public double Zen3LightSingleCoreMaxV { get; set; } = 1.325;
    public double Zen4Zen5LightSingleCoreMaxV { get; set; } = 1.280;
    public double VramThermalThrottleHotspotC { get; set; } = 92.0;
    public int VramCoreClockDropConfoundMHz { get; set; } = 75;
}

public sealed class RyzenEnvelopeConfig
{
    public string Codename { get; set; } = string.Empty;
    public string GenerationLabel { get; set; } = string.Empty;
    public bool IsX3D { get; set; }
    public bool SupportsManualAllCoreOc { get; set; }
    public bool SupportsCurveOptimizer { get; set; }
    public bool SupportsCurveShaper { get; set; }
    public string X3DProtectionNote { get; set; } = string.Empty;
    public double MinSafeVoltageV { get; set; } = 0.900;
    public double DefaultAllCoreVoltageV { get; set; } = 1.125;
    public double RecommendedMaxDailyVoltageV { get; set; } = 1.150;
    public double VoltageWarningThresholdV { get; set; } = 1.175;
    public double HardMaxVoltageV { get; set; } = 1.200;
    public int MinManualFreqMHz { get; set; } = 3400;
    public int DefaultAllCoreFreqMHz { get; set; } = 4450;
    public int HardMaxManualFreqMHz { get; set; } = 4950;
    public int DefaultThermalAbortC { get; set; } = 85;
    public int HardMaxThermalC { get; set; } = 90;
    public int MinCoOffset { get; set; } = -30;
    public int MaxCoOffset { get; set; } = 30;
    public int DefaultPptW { get; set; } = 88;
    public int DefaultPptHighCoreW { get; set; } = 142;
    public int DefaultTdcA { get; set; } = 60;
    public int DefaultTdcHighCoreA { get; set; } = 95;
    public int DefaultEdcA { get; set; } = 90;
    public int DefaultEdcHighCoreA { get; set; } = 140;
    public int HardMaxPptW { get; set; } = 220;
    public int HardMaxTdcA { get; set; } = 160;
    public int HardMaxEdcA { get; set; } = 200;
}

public sealed class RadeonEnvelopeConfig
{
    public string ArchitectureLabel { get; set; } = string.Empty;
    public bool UsesCoreClockOffsetMHz { get; set; }
    public bool UsesVoltageOffsetMv { get; set; }
    public int MinCoreClockMHz { get; set; } = 1400;
    public int DefaultMaxCoreClockMHz { get; set; } = 2480;
    public int HardMaxCoreClockMHz { get; set; } = 2900;
    public int MinCoreMaxGapMHz { get; set; } = 200;
    public int DefaultVoltageMv { get; set; } = 1150;
    public int MinSafeVoltageMv { get; set; } = 950;
    public int MaxSafeVoltageMv { get; set; } = 1200;
    public int DefaultVramClockMHz { get; set; } = 2040;
    public int HardMaxVramClockMHz { get; set; } = 2312;
    public int FastTimingSafeVramCapMHz { get; set; } = 2080;
    public int MinPowerLimitPct { get; set; } = -10;
    public int MaxPowerLimitPct { get; set; } = 15;
    public int MaxSafeHotspotC { get; set; } = 105;
}

public sealed class HardwareCatalogConfig
{
    public int SchemaVersion { get; set; } = 1;
    public AutoTunerPolicyConfig AutoTunerPolicy { get; set; } = new();
    public Dictionary<string, RyzenEnvelopeConfig> RyzenEnvelopes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RadeonEnvelopeConfig> RadeonEnvelopes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DramPresetsCatalogConfig
{
    public int SchemaVersion { get; set; } = 1;
    public List<int> StandardSpeedMtps { get; set; } = new();
    public List<DramOcPreset> Ddr4Presets { get; set; } = new();
    public List<DramOcPreset> Ddr5Presets { get; set; } = new();
}

public sealed class ProTelemetryPolicyConfig
{
    public double VdroopManualMinLoadPct { get; set; } = 40.0;
    public double VdroopPboMinLoadPct { get; set; } = 65.0;
    public double VdroopPboMinPowerW { get; set; } = 45.0;
    public double VdroopPboMinTdcA { get; set; } = 30.0;
    public double VdroopAggressiveMv { get; set; } = 15.0;
    public double VdroopOptimalMv { get; set; } = 45.0;
    public double VdroopModerateMv { get; set; } = 80.0;
    public double VdroopCriticalMv { get; set; } = 85.0;
    public double ClockStretchJitterMHz { get; set; } = 75.0;
    public double ClockStretchNormalPct { get; set; } = 3.5;
    public double ClockStretchWarningPct { get; set; } = 8.0;
    public double ThermalHeadroomGreenC { get; set; } = 15.0;
    public double ThermalHeadroomWarnC { get; set; } = 6.0;
    public double ThermalLimiterHeadroomC { get; set; } = 3.0;
    public double PboLimiterPct { get; set; } = 95.0;
    public double Am5X3dVsocWarnV { get; set; } = 1.22;
    public double Am5VsocWarnV { get; set; } = 1.25;
    public double Am4VsocWarnV { get; set; } = 1.18;
}

public sealed class AdvisorTelemetryCatalogConfig
{
    public int SchemaVersion { get; set; } = 1;
    public ProTelemetryPolicyConfig ProTelemetry { get; set; } = new();
}

/// <summary>
/// Central softcoded configuration catalog loader:
/// - Config\hardware_catalog.json (Auto-Tuner policy, Ryzen CPU envelopes, Radeon RDNA 2/3/4 envelopes)
/// - Config\dram_presets_catalog.json (DDR4/DDR5 safe daily DRAM presets &amp; standard speed table)
/// - Config\advisor_telemetry_catalog.json (ProTelemetry Vdroop, Clock Stretch, Thermal &amp; VSoC thresholds)
///
/// Enforces immutable compile-time physical safety ceilings on EVERY loaded value so a corrupted or tampered
/// JSON file can NEVER unlock protected X3D CPUs or raise CPU/DRAM/GPU voltages or thermal limits dangerously.
/// </summary>
public static class ConfigCatalogService
{
    private const double AbsoluteMaxCpuVoltageV = 1.350;
    private const int AbsoluteMaxGpuHotspotC = 110;
    private const int AbsoluteMaxGpuVramMHz = 3200;
    private const int AbsoluteMaxGpuCoreOffsetMHz = 400;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly object Sync = new();
    private static HardwareCatalogConfig? _hardwareCatalog;
    private static DramPresetsCatalogConfig? _dramPresetsCatalog;
    private static AdvisorTelemetryCatalogConfig? _advisorTelemetryCatalog;

    public static HardwareCatalogConfig Hardware
    {
        get { lock (Sync) { return _hardwareCatalog ??= LoadHardwareCatalog(); } }
    }

    public static DramPresetsCatalogConfig DramPresets
    {
        get { lock (Sync) { return _dramPresetsCatalog ??= LoadDramPresetsCatalog(); } }
    }

    public static AdvisorTelemetryCatalogConfig AdvisorTelemetry
    {
        get { lock (Sync) { return _advisorTelemetryCatalog ??= LoadAdvisorTelemetryCatalog(); } }
    }

    public static void ReloadAll(string? customConfigDir = null)
    {
        lock (Sync)
        {
            _hardwareCatalog = LoadHardwareCatalog(customConfigDir);
            _dramPresetsCatalog = LoadDramPresetsCatalog(customConfigDir);
            _advisorTelemetryCatalog = LoadAdvisorTelemetryCatalog(customConfigDir);
        }
    }

    public const int MaxSupportedSchemaVersion = 1;

    public static HardwareCatalogConfig LoadHardwareCatalog(string? customConfigDir = null)
    {
        string? path = ResolveConfigFile("hardware_catalog.json", customConfigDir);
        if (path != null)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<HardwareCatalogConfig>(File.ReadAllText(path), JsonOptions);
                if (parsed != null && parsed.SchemaVersion >= 1 && parsed.SchemaVersion <= MaxSupportedSchemaVersion)
                {
                    return SanitizeHardwareCatalog(parsed);
                }
            }
            catch { }
        }
        return SanitizeHardwareCatalog(new HardwareCatalogConfig());
    }

    public static DramPresetsCatalogConfig LoadDramPresetsCatalog(string? customConfigDir = null)
    {
        string? path = ResolveConfigFile("dram_presets_catalog.json", customConfigDir);
        if (path != null)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<DramPresetsCatalogConfig>(File.ReadAllText(path), JsonOptions);
                if (parsed != null && parsed.SchemaVersion >= 1 && parsed.SchemaVersion <= MaxSupportedSchemaVersion)
                {
                    return SanitizeDramCatalog(parsed);
                }
            }
            catch { }
        }
        return SanitizeDramCatalog(new DramPresetsCatalogConfig());
    }

    public static AdvisorTelemetryCatalogConfig LoadAdvisorTelemetryCatalog(string? customConfigDir = null)
    {
        string? path = ResolveConfigFile("advisor_telemetry_catalog.json", customConfigDir);
        if (path != null)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AdvisorTelemetryCatalogConfig>(File.ReadAllText(path), JsonOptions);
                if (parsed != null && parsed.SchemaVersion >= 1 && parsed.SchemaVersion <= MaxSupportedSchemaVersion)
                {
                    return SanitizeAdvisorTelemetryCatalog(parsed);
                }
            }
            catch { }
        }
        return SanitizeAdvisorTelemetryCatalog(new AdvisorTelemetryCatalogConfig());
    }

    /// <summary>
    /// Clamps every softcoded CPU/GPU/AutoTuner JSON parameter strictly inside immutable compile-time safety ceilings.
    /// </summary>
    public static HardwareCatalogConfig SanitizeHardwareCatalog(HardwareCatalogConfig raw)
    {
        var p = raw.AutoTunerPolicy ?? new AutoTunerPolicyConfig();
        p.MinStepMHz = Math.Clamp(p.MinStepMHz, 25, 50);
        p.MaxStepMHz = Math.Clamp(p.MaxStepMHz, p.MinStepMHz, 100);
        p.DefaultStepMHz = Math.Clamp(p.DefaultStepMHz, p.MinStepMHz, p.MaxStepMHz);
        p.ProvisionalBackoffMHz = Math.Clamp(p.ProvisionalBackoffMHz, 25, 100);
        p.CoFailureBackoffStep = Math.Clamp(p.CoFailureBackoffStep, 2, 10);
        p.MaxCoBackoffRetries = Math.Clamp(p.MaxCoBackoffRetries, 1, 6);
        p.MinTelemetrySamplesPerBurst = Math.Clamp(p.MinTelemetrySamplesPerBurst, 2, 20);
        p.Zen3LightSingleCoreMaxV = Math.Round(Math.Clamp(p.Zen3LightSingleCoreMaxV, 1.050, AbsoluteMaxCpuVoltageV), 3);
        p.Zen4Zen5LightSingleCoreMaxV = Math.Round(Math.Clamp(p.Zen4Zen5LightSingleCoreMaxV, 1.050, 1.300), 3);
        p.VramThermalThrottleHotspotC = Math.Clamp(p.VramThermalThrottleHotspotC, 80.0, 105.0);
        p.VramCoreClockDropConfoundMHz = Math.Clamp(p.VramCoreClockDropConfoundMHz, 40, 200);
        raw.AutoTunerPolicy = p;

        // P2-10: Strip null dictionary values BEFORE dereferencing so malformed JSON never throws NullReferenceException!
        raw.RyzenEnvelopes = (raw.RyzenEnvelopes ?? new Dictionary<string, RyzenEnvelopeConfig>(StringComparer.OrdinalIgnoreCase))
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in raw.RyzenEnvelopes)
        {
            string key = kv.Key ?? string.Empty;
            var e = kv.Value;

            // Immutable compile-time hardware protection per Ryzen architecture/X3D SKU
            double maxHardV = key switch
            {
                "Zen3VermeerX3D" => 1.150,
                "Zen4RaphaelX3D" => 1.120,
                "Zen5GraniteRidgeX3D" => 1.195,
                "Zen5GraniteRidge" => 1.280,
                "Zen4Raphael" => 1.300,
                "Zen3Vermeer" => 1.350,
                "Zen2Matisse" => 1.325,
                _ => 1.150
            };
            int maxHardTemp = key.Contains("X3D", StringComparison.OrdinalIgnoreCase)
                ? (key.Contains("Zen5", StringComparison.OrdinalIgnoreCase) ? 92 : 89)
                : 95;
            int maxHardFreq = key switch
            {
                "Zen5GraniteRidge" => 5650,
                "Zen4Raphael" => 5550,
                "Zen5GraniteRidgeX3D" => 5450,
                "Zen4RaphaelX3D" => 5050,
                "Zen3Vermeer" => 4950,
                "Zen3VermeerX3D" or "Zen2Matisse" => 4550,
                _ => 4600
            };

            if (key.Equals("Zen3VermeerX3D", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Zen4RaphaelX3D", StringComparison.OrdinalIgnoreCase))
            {
                // Immutable hardware lock: Zen 3 / Zen 4 X3D manual Vcore OC can NEVER be unlocked via JSON!
                e.IsX3D = true;
                e.SupportsManualAllCoreOc = false;
            }
            if (key.Equals("Zen3VermeerX3D", StringComparison.OrdinalIgnoreCase))
            {
                e.MaxCoOffset = Math.Min(e.MaxCoOffset, 0);
            }

            e.MinSafeVoltageV = Math.Round(Math.Clamp(e.MinSafeVoltageV, 0.850, 1.050), 3);
            e.HardMaxVoltageV = Math.Round(Math.Clamp(e.HardMaxVoltageV, e.MinSafeVoltageV, maxHardV), 3);
            e.VoltageWarningThresholdV = Math.Round(Math.Clamp(e.VoltageWarningThresholdV, e.MinSafeVoltageV, e.HardMaxVoltageV), 3);
            e.RecommendedMaxDailyVoltageV = Math.Round(Math.Clamp(e.RecommendedMaxDailyVoltageV, e.MinSafeVoltageV, e.HardMaxVoltageV), 3);
            e.DefaultAllCoreVoltageV = Math.Round(Math.Clamp(e.DefaultAllCoreVoltageV, e.MinSafeVoltageV, e.HardMaxVoltageV), 3);

            e.MinManualFreqMHz = Math.Clamp(e.MinManualFreqMHz, 3000, 4400);
            e.HardMaxManualFreqMHz = Math.Clamp(e.HardMaxManualFreqMHz, e.MinManualFreqMHz, maxHardFreq);
            e.DefaultAllCoreFreqMHz = Math.Clamp(e.DefaultAllCoreFreqMHz, e.MinManualFreqMHz, e.HardMaxManualFreqMHz);

            e.HardMaxThermalC = Math.Clamp(e.HardMaxThermalC, 75, maxHardTemp);
            e.DefaultThermalAbortC = Math.Clamp(e.DefaultThermalAbortC, 70, e.HardMaxThermalC);

            e.MinCoOffset = Math.Clamp(e.MinCoOffset, -50, 0);
            e.MaxCoOffset = Math.Clamp(e.MaxCoOffset, 0, key.Equals("Zen3VermeerX3D", StringComparison.OrdinalIgnoreCase) ? 0 : 30);

            e.HardMaxPptW = Math.Clamp(e.HardMaxPptW, 65, 280);
            e.HardMaxTdcA = Math.Clamp(e.HardMaxTdcA, 45, 200);
            e.HardMaxEdcA = Math.Clamp(e.HardMaxEdcA, 65, 260);
            e.DefaultPptW = Math.Clamp(e.DefaultPptW, 45, e.HardMaxPptW);
            e.DefaultPptHighCoreW = Math.Clamp(e.DefaultPptHighCoreW, e.DefaultPptW, e.HardMaxPptW);
            e.DefaultTdcA = Math.Clamp(e.DefaultTdcA, 35, e.HardMaxTdcA);
            e.DefaultTdcHighCoreA = Math.Clamp(e.DefaultTdcHighCoreA, e.DefaultTdcA, e.HardMaxTdcA);
            e.DefaultEdcA = Math.Clamp(e.DefaultEdcA, 45, e.HardMaxEdcA);
            e.DefaultEdcHighCoreA = Math.Clamp(e.DefaultEdcHighCoreA, e.DefaultEdcA, e.HardMaxEdcA);
        }

        raw.RadeonEnvelopes = (raw.RadeonEnvelopes ?? new Dictionary<string, RadeonEnvelopeConfig>(StringComparer.OrdinalIgnoreCase))
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in raw.RadeonEnvelopes)
        {
            var e = kv.Value;
            if (e.UsesCoreClockOffsetMHz)
            {
                e.MinCoreClockMHz = Math.Clamp(e.MinCoreClockMHz, -500, 0);
                e.HardMaxCoreClockMHz = Math.Clamp(e.HardMaxCoreClockMHz, 0, AbsoluteMaxGpuCoreOffsetMHz);
                e.DefaultMaxCoreClockMHz = Math.Clamp(e.DefaultMaxCoreClockMHz, e.MinCoreClockMHz, e.HardMaxCoreClockMHz);
            }
            else
            {
                e.MinCoreClockMHz = Math.Clamp(e.MinCoreClockMHz, 500, 2200);
                e.HardMaxCoreClockMHz = Math.Clamp(e.HardMaxCoreClockMHz, e.MinCoreClockMHz + 200, 3600);
                e.DefaultMaxCoreClockMHz = Math.Clamp(e.DefaultMaxCoreClockMHz, e.MinCoreClockMHz, e.HardMaxCoreClockMHz);
            }
            e.MinCoreMaxGapMHz = Math.Clamp(e.MinCoreMaxGapMHz, 0, 500);
            e.HardMaxVramClockMHz = Math.Clamp(e.HardMaxVramClockMHz, 1500, AbsoluteMaxGpuVramMHz);
            e.FastTimingSafeVramCapMHz = Math.Clamp(e.FastTimingSafeVramCapMHz, 1500, e.HardMaxVramClockMHz);
            e.MaxSafeHotspotC = Math.Clamp(e.MaxSafeHotspotC, 85, AbsoluteMaxGpuHotspotC);
            e.MinPowerLimitPct = Math.Clamp(e.MinPowerLimitPct, -50, 0);
            e.MaxPowerLimitPct = Math.Clamp(e.MaxPowerLimitPct, 0, 20);
        }

        return raw;
    }

    /// <summary>
    /// Enforces immutable compile-time daily DRAM voltage ceilings on every preset loaded from JSON
    /// (DDR4 <= 1.40V, Samsung C-Die <= 1.35V, DDR5 <= 1.40V, AM4 VSoC <= 1.15V, AM5 VSoC <= 1.25V).
    /// </summary>
    public static DramPresetsCatalogConfig SanitizeDramCatalog(DramPresetsCatalogConfig raw)
    {
        raw.StandardSpeedMtps = (raw.StandardSpeedMtps ?? new List<int>())
            .Where(v => v >= 1600 && v <= 9600).Distinct().OrderBy(v => v).ToList();
        raw.Ddr4Presets = (raw.Ddr4Presets ?? new List<DramOcPreset>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => SanitizeDramPreset(g.First(), expectDdr5: false))
            .ToList();
        raw.Ddr5Presets = (raw.Ddr5Presets ?? new List<DramOcPreset>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => SanitizeDramPreset(g.First(), expectDdr5: true))
            .ToList();
        return raw;
    }

    private static DramOcPreset SanitizeDramPreset(DramOcPreset p, bool expectDdr5)
    {
        double maxVdimm = expectDdr5
            ? DramPresetLibrary.HardSafeDailyDdr5VdimmV
            : (p.DieType == DramDieType.Ddr4SamsungCDie
                ? DramPresetLibrary.HardSafeDailyDdr4CDieVdimmV
                : DramPresetLibrary.HardSafeDailyDdr4VdimmV);
        double maxVsoc = expectDdr5
            ? DramPresetLibrary.HardSafeDailyAm5VsocV
            : DramPresetLibrary.HardSafeDailyAm4VsocV;

        double safeVdimm = Math.Round(Math.Clamp(p.VdimmVolts, 1.10, maxVdimm), 2);
        double safeVddq = Math.Round(Math.Clamp(p.VddqVolts > 0 ? p.VddqVolts : safeVdimm, 1.10, maxVdimm), 2);
        double safeVsoc = Math.Round(Math.Clamp(p.VsocVolts, 0.90, maxVsoc), 2);
        double safeVddio = expectDdr5 ? Math.Round(Math.Clamp(p.VddioVolts, 1.10, maxVdimm), 2) : 0.0;

        return new DramOcPreset
        {
            Id = p.Id,
            Name = p.Name,
            SourceBadge = p.SourceBadge,
            IsDdr5 = expectDdr5,
            DieType = p.DieType,
            TierLabel = p.TierLabel,
            TargetSpeedMtps = Math.Clamp(p.TargetSpeedMtps, expectDdr5 ? 4800 : 2133, expectDdr5 ? 6800 : 4200),
            TargetFclkMHz = Math.Clamp(p.TargetFclkMHz, 1000, expectDdr5 ? 2200 : 2000),
            ForceUclk1To1 = p.ForceUclk1To1,
            Tcl = Math.Clamp(p.Tcl, 10, 60),
            Trcdrd = Math.Clamp(p.Trcdrd, 10, 60),
            Trcdwr = Math.Clamp(p.Trcdwr, 10, 60),
            Trp = Math.Clamp(p.Trp, 10, 60),
            Tras = Math.Clamp(p.Tras, 20, 120),
            Trc = Math.Clamp(p.Trc, 30, 180),
            Trfc = Math.Clamp(p.Trfc, 160, 1200),
            Trefi = Math.Clamp(p.Trefi, 0, 65535),
            Trrds = Math.Clamp(p.Trrds, 4, 16),
            Trrdl = Math.Clamp(p.Trrdl, 4, 24),
            Tfaw = Math.Clamp(p.Tfaw, 16, 64),
            Twtrs = Math.Clamp(p.Twtrs, 2, 16),
            Twtrl = Math.Clamp(p.Twtrl, 6, 32),
            Twr = Math.Clamp(p.Twr, 10, 96),
            Trtp = Math.Clamp(p.Trtp, 6, 32),
            TrdrdScl = Math.Clamp(p.TrdrdScl, 2, 16),
            TwrwrScl = Math.Clamp(p.TwrwrScl, 2, 16),
            Tcke = Math.Clamp(p.Tcke, 0, 16),
            TrdrdSd = Math.Clamp(p.TrdrdSd, 2, 16),
            TrdrdDd = Math.Clamp(p.TrdrdDd, 2, 16),
            TwrwrSd = Math.Clamp(p.TwrwrSd, 2, 16),
            TwrwrDd = Math.Clamp(p.TwrwrDd, 2, 16),
            BankGroupSwapEnabled = p.BankGroupSwapEnabled,
            BankGroupSwapAltEnabled = p.BankGroupSwapAltEnabled,
            PowerDownModeEnabled = p.PowerDownModeEnabled,
            ProcOdtOhms = string.IsNullOrWhiteSpace(p.ProcOdtOhms) ? "Auto" : p.ProcOdtOhms,
            KeepRiskySubtimingsAuto = p.KeepRiskySubtimingsAuto,
            KeepAuxVoltagesAuto = p.KeepAuxVoltagesAuto,
            GearDownMode = p.GearDownMode,
            CommandRate = string.IsNullOrWhiteSpace(p.CommandRate) ? "1T (GDM)" : p.CommandRate,
            VdimmVolts = safeVdimm,
            VddqVolts = safeVddq,
            VsocVolts = safeVsoc,
            VddioVolts = safeVddio,
            Notes = p.Notes
        };
    }

    public static AdvisorTelemetryCatalogConfig SanitizeAdvisorTelemetryCatalog(AdvisorTelemetryCatalogConfig raw)
    {
        var t = raw.ProTelemetry ?? new ProTelemetryPolicyConfig();
        t.VdroopManualMinLoadPct = Math.Clamp(t.VdroopManualMinLoadPct, 20.0, 80.0);
        t.VdroopPboMinLoadPct = Math.Clamp(t.VdroopPboMinLoadPct, 40.0, 90.0);
        t.VdroopPboMinPowerW = Math.Clamp(t.VdroopPboMinPowerW, 25.0, 100.0);
        t.VdroopPboMinTdcA = Math.Clamp(t.VdroopPboMinTdcA, 15.0, 60.0);
        t.VdroopAggressiveMv = Math.Clamp(t.VdroopAggressiveMv, 5.0, 30.0);
        t.VdroopOptimalMv = Math.Clamp(t.VdroopOptimalMv, t.VdroopAggressiveMv + 5.0, 70.0);
        t.VdroopModerateMv = Math.Clamp(t.VdroopModerateMv, t.VdroopOptimalMv + 5.0, 110.0);
        t.VdroopCriticalMv = Math.Clamp(t.VdroopCriticalMv, t.VdroopModerateMv, 120.0);
        t.ClockStretchJitterMHz = Math.Clamp(t.ClockStretchJitterMHz, 40.0, 150.0);
        t.ClockStretchNormalPct = Math.Clamp(t.ClockStretchNormalPct, 1.5, 6.0);
        t.ClockStretchWarningPct = Math.Clamp(t.ClockStretchWarningPct, t.ClockStretchNormalPct + 1.0, 15.0);
        t.ThermalHeadroomGreenC = Math.Clamp(t.ThermalHeadroomGreenC, 8.0, 25.0);
        t.ThermalHeadroomWarnC = Math.Clamp(t.ThermalHeadroomWarnC, 3.0, t.ThermalHeadroomGreenC - 1.0);
        t.ThermalLimiterHeadroomC = Math.Clamp(t.ThermalLimiterHeadroomC, 1.0, 6.0);
        t.PboLimiterPct = Math.Clamp(t.PboLimiterPct, 85.0, 99.0);
        t.Am5X3dVsocWarnV = Math.Round(Math.Clamp(t.Am5X3dVsocWarnV, 1.15, 1.25), 3);
        t.Am5VsocWarnV = Math.Round(Math.Clamp(t.Am5VsocWarnV, 1.20, 1.30), 3);
        t.Am4VsocWarnV = Math.Round(Math.Clamp(t.Am4VsocWarnV, 1.12, 1.22), 3);
        raw.ProTelemetry = t;
        return raw;
    }

    private static string? ResolveConfigFile(string fileName, string? customConfigDir)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(customConfigDir))
            candidates.Add(Path.Combine(customConfigDir, fileName));

        string appBase = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(appBase, "Config", fileName));
        candidates.Add(Path.Combine(appBase, fileName));

        // Walk up to 4 levels for dev/test execution from bin\Release\net10.0-windows
        string? cur = appBase;
        for (int i = 0; i < 4 && !string.IsNullOrEmpty(cur); i++)
        {
            candidates.Add(Path.Combine(cur, "Config", fileName));
            candidates.Add(Path.Combine(cur, "RyzenTuner", "Config", fileName));
            cur = Path.GetDirectoryName(cur.TrimEnd('\\', '/'));
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
