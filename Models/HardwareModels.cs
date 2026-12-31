using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RyzenTuner.Models;

public enum RyzenGeneration
{
    Unknown,
    Zen2Matisse,      // Ryzen 3000
    Zen3Vermeer,      // Ryzen 5000
    Zen4Raphael,      // Ryzen 7000
    Zen5GraniteRidge  // Ryzen 9000
}

public enum OperatingMode
{
    StockEco,
    Pbo2CurveOptimizer,
    HybridOcDynamic,
    ManualAllCoreOc
}

public enum CoreDiagnosticState
{
    Untested,
    Testing,
    ProbingDeeper,
    StableConverged,
    Unstable,
    WheaDetected
}

public enum WorkloadMode
{
    GamingSim,
    TransientBurst,
    IdleTransientDcfr,
    Avx2Heavy,
    MixedFloatInt,
    CacheStress
}

public sealed class WorkloadOption
{
    public WorkloadMode Mode { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public override string ToString() => DisplayName;
}

/// <summary>
/// Strict per-architecture hardware safety guardrails so the software can never command
/// unsafe voltages, thermal limits, or invalid SMU margins.
/// </summary>
public sealed class RyzenSafetyEnvelope
{
    public RyzenGeneration Generation { get; init; }
    public string Codename { get; init; } = "Generic";
    public string GenerationLabel { get; init; } = "AMD Ryzen";
    // Hard safety clamps (FAIL-CLOSED defaults for unknown/future CPUs!)
    public bool IsX3D { get; init; }
    public bool SupportsManualAllCoreOc { get; init; }
    public bool SupportsCurveOptimizer { get; init; }
    public bool SupportsCurveShaper { get; init; }
    /// <summary>True on all non-X3D CPUs AND on Zen 5 X3D (9800X3D/9900X3D/9950X3D) where AMD unlocked +200 MHz PBO Boost Override.</summary>
    public bool SupportsPboBoostOverride => !IsX3D || Generation == RyzenGeneration.Zen5GraniteRidge;
    public string X3DProtectionNote { get; init; } = string.Empty;

    public double MinSafeVoltageV { get; init; } = 0.900;
    public double DefaultAllCoreVoltageV { get; init; } = 1.125;
    public double RecommendedMaxDailyVoltageV { get; init; } = 1.125;
    /// <summary>
    /// Threshold above which RyzenTuner shows a prominent high-voltage cooling/degradation warning.
    /// Auto-tuning/AI never exceeds this threshold automatically; only manual user slider adjustments can go up to HardMaxVoltageV.
    /// </summary>
    public double VoltageWarningThresholdV { get; init; } = 1.150;
    public double HardMaxVoltageV { get; init; } = 1.150;
    public int MinManualFreqMHz { get; init; } = 3200;
    public int DefaultAllCoreFreqMHz { get; init; } = 4200;
    public int HardMaxManualFreqMHz { get; init; } = 4600;
    public int DefaultThermalAbortC { get; init; } = 85;
    public int HardMaxThermalC { get; init; } = 89;
    public int MinCoOffset { get; init; } = -30;
    public int MaxCoOffset { get; init; } = 30;
    public int DefaultPptW { get; init; } = 88;
    public int DefaultTdcA { get; init; } = 60;
    public int DefaultEdcA { get; init; } = 90;
    public int HardMaxPptW { get; init; } = 250;
    public int HardMaxTdcA { get; init; } = 180;
    public int HardMaxEdcA { get; init; } = 240;

    public static RyzenSafetyEnvelope ForGeneration(RyzenGeneration gen, int physicalCores, string processorName = "")
    {
        bool highCoreCount = physicalCores >= 12;
        bool isX3D = processorName.Contains("X3D", StringComparison.OrdinalIgnoreCase);
        string upper = processorName.ToUpperInvariant();
        bool isCezanne = gen == RyzenGeneration.Zen3Vermeer && !isX3D &&
            (upper.Contains("5500") || upper.Contains("5600G") || upper.Contains("5700G") ||
             upper.Contains("5300G") || upper.Contains("5500GT") || upper.Contains("5600GT") ||
             upper.Contains("5600GE") || upper.Contains("5700GE") ||
             upper.Contains("5900H") || upper.Contains("5800H") || upper.Contains("5600H") ||
             upper.Contains("5800U") || upper.Contains("5600U") || upper.Contains("5400U") || upper.Contains("5300U") ||
             (upper.Contains("5700") && !upper.Contains("5700X")));
        bool isPhoenix = gen == RyzenGeneration.Zen4Raphael && !isX3D &&
            (upper.Contains("8700") || upper.Contains("8600") || upper.Contains("8500") || upper.Contains("8400") || upper.Contains("8300"));
        bool isRenoir = gen == RyzenGeneration.Zen2Matisse &&
            (upper.Contains("4700") || upper.Contains("4600") || upper.Contains("4500") || upper.Contains("4300") || upper.Contains("4100"));

        // Softcoded CPU safety envelope lookup (Config\hardware_catalog.json, strictly clamped by ConfigCatalogService)
        string? catalogKey = gen switch
        {
            RyzenGeneration.Zen5GraniteRidge => isX3D ? "Zen5GraniteRidgeX3D" : "Zen5GraniteRidge",
            RyzenGeneration.Zen4Raphael => isX3D ? "Zen4RaphaelX3D" : "Zen4Raphael",
            RyzenGeneration.Zen3Vermeer => isX3D ? "Zen3VermeerX3D" : "Zen3Vermeer",
            RyzenGeneration.Zen2Matisse => "Zen2Matisse",
            _ => null
        };

        if (catalogKey != null &&
            Services.ConfigCatalogService.Hardware.RyzenEnvelopes.TryGetValue(catalogKey, out var cfg))
        {
            string codename = cfg.Codename;
            string genLabel = cfg.GenerationLabel;
            int defFreq = cfg.DefaultAllCoreFreqMHz;
            int hardMaxFreq = cfg.HardMaxManualFreqMHz;
            int defPpt = highCoreCount ? cfg.DefaultPptHighCoreW : cfg.DefaultPptW;
            int defTdc = highCoreCount ? cfg.DefaultTdcHighCoreA : cfg.DefaultTdcA;
            int defEdc = highCoreCount ? cfg.DefaultEdcHighCoreA : cfg.DefaultEdcA;

            if (isCezanne)
            {
                codename = "Cezanne (Zen 3)";
                genLabel = "AMD Ryzen 5000 Series (Cezanne • Zen 3 • AM4)";
                defFreq = Math.Min(defFreq, 4200);
                hardMaxFreq = Math.Min(hardMaxFreq, 4650);
                defPpt = cfg.DefaultPptW;
                defTdc = cfg.DefaultTdcA;
                defEdc = cfg.DefaultEdcA;
            }
            else if (isPhoenix)
            {
                codename = "Phoenix (Zen 4)";
                genLabel = "AMD Ryzen 8000G Series (Phoenix • Zen 4 • AM5)";
            }
            else if (isRenoir)
            {
                codename = "Renoir (Zen 2)";
                genLabel = "AMD Ryzen 4000 Series (Renoir • Zen 2 • AM4)";
            }

            return new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = codename,
                GenerationLabel = genLabel,
                IsX3D = isX3D || cfg.IsX3D,
                SupportsManualAllCoreOc = cfg.SupportsManualAllCoreOc,
                SupportsCurveOptimizer = cfg.SupportsCurveOptimizer,
                SupportsCurveShaper = cfg.SupportsCurveShaper,
                X3DProtectionNote = cfg.X3DProtectionNote,
                MinSafeVoltageV = cfg.MinSafeVoltageV,
                DefaultAllCoreVoltageV = cfg.DefaultAllCoreVoltageV,
                RecommendedMaxDailyVoltageV = cfg.RecommendedMaxDailyVoltageV,
                VoltageWarningThresholdV = cfg.VoltageWarningThresholdV,
                HardMaxVoltageV = cfg.HardMaxVoltageV,
                MinManualFreqMHz = cfg.MinManualFreqMHz,
                DefaultAllCoreFreqMHz = defFreq,
                HardMaxManualFreqMHz = hardMaxFreq,
                DefaultThermalAbortC = cfg.DefaultThermalAbortC,
                HardMaxThermalC = cfg.HardMaxThermalC,
                MinCoOffset = cfg.MinCoOffset,
                MaxCoOffset = cfg.MaxCoOffset,
                DefaultPptW = defPpt,
                DefaultTdcA = defTdc,
                DefaultEdcA = defEdc,
                HardMaxPptW = cfg.HardMaxPptW,
                HardMaxTdcA = cfg.HardMaxTdcA,
                HardMaxEdcA = cfg.HardMaxEdcA
            };
        }

        // Fail-closed fallback (also covers RyzenGeneration.Unknown or missing Config\hardware_catalog.json)
        return BuildHardFallbackEnvelope(gen, highCoreCount, isX3D, isCezanne, isPhoenix, isRenoir);
    }

    private static RyzenSafetyEnvelope BuildHardFallbackEnvelope(
        RyzenGeneration gen, bool highCoreCount, bool isX3D, bool isCezanne, bool isPhoenix, bool isRenoir)
    {
        if (gen == RyzenGeneration.Zen5GraniteRidge && isX3D)
        {
            return new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = "Granite Ridge X3D (Zen 5 • 3D V-Cache)",
                GenerationLabel = "AMD Ryzen 9000X3D Series (Zen 5 • AM5)",
                IsX3D = true,
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = true,
                X3DProtectionNote = "Ryzen 9000X3D (2ª gen 3D V-Cache): OC sbloccato con limiti Vcore extra-conservativi (daily 1.140V, max 1.195V • VSoC ≤ 1.20V).",
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.120,
                RecommendedMaxDailyVoltageV = 1.140,
                VoltageWarningThresholdV = 1.175,
                HardMaxVoltageV = 1.195,
                MinManualFreqMHz = 4200,
                DefaultAllCoreFreqMHz = 5100,
                HardMaxManualFreqMHz = 5450,
                DefaultThermalAbortC = 87,
                HardMaxThermalC = 92,
                MinCoOffset = -40,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 162 : 120,
                DefaultTdcA = highCoreCount ? 120 : 88,
                DefaultEdcA = highCoreCount ? 160 : 120,
                HardMaxPptW = 240,
                HardMaxTdcA = 180,
                HardMaxEdcA = 230
            };
        }

        if (gen == RyzenGeneration.Zen4Raphael && isX3D)
        {
            return new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = "Raphael X3D (Zen 4 • 3D V-Cache)",
                GenerationLabel = "AMD Ryzen 7000X3D Series (Zen 4 • AM5)",
                IsX3D = true,
                SupportsManualAllCoreOc = false,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                X3DProtectionNote = "PROTEZIONE 3D V-CACHE (7000X3D): OC manuale Vcore e iGPU bloccati (VSoC ≤ 1.20V). Usa Curve Optimizer + Hybrid OC PBO2 Eco!",
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.080,
                RecommendedMaxDailyVoltageV = 1.100,
                HardMaxVoltageV = 1.120,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 4850,
                HardMaxManualFreqMHz = 5050,
                DefaultThermalAbortC = 84,
                HardMaxThermalC = 89,
                MinCoOffset = -35,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 142 : 95,
                DefaultTdcA = highCoreCount ? 105 : 75,
                DefaultEdcA = highCoreCount ? 145 : 105,
                HardMaxPptW = 180,
                HardMaxTdcA = 140,
                HardMaxEdcA = 180
            };
        }

        if (gen == RyzenGeneration.Zen3Vermeer && isX3D)
        {
            return new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = "Vermeer X3D (Zen 3 • 3D V-Cache)",
                GenerationLabel = "AMD Ryzen 5000X3D Series (Zen 3 • AM4)",
                IsX3D = true,
                SupportsManualAllCoreOc = false,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                X3DProtectionNote = "PROTEZIONE 3D V-CACHE (5000X3D): OC manuale Vcore bloccato (CO solo negativo -30..0). Usa Curve Optimizer + Hybrid OC PBO2 Eco!",
                MinSafeVoltageV = 0.925,
                DefaultAllCoreVoltageV = 1.120,
                RecommendedMaxDailyVoltageV = 1.135,
                HardMaxVoltageV = 1.150,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = 4450,
                HardMaxManualFreqMHz = 4550,
                DefaultThermalAbortC = 84,
                HardMaxThermalC = 89,
                MinCoOffset = -30,
                MaxCoOffset = 0,
                DefaultPptW = 115,
                DefaultTdcA = 80,
                DefaultEdcA = 115,
                HardMaxPptW = 160,
                HardMaxTdcA = 120,
                HardMaxEdcA = 160
            };
        }

        return gen switch
        {
            RyzenGeneration.Zen5GraniteRidge => new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = "Granite Ridge (Zen 5)",
                GenerationLabel = "AMD Ryzen 9000 Series (Zen 5 • AM5)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = true,
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.140,
                RecommendedMaxDailyVoltageV = 1.200,
                VoltageWarningThresholdV = 1.220,
                HardMaxVoltageV = 1.280,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 5200,
                HardMaxManualFreqMHz = 5650,
                DefaultThermalAbortC = 90,
                HardMaxThermalC = 95,
                MinCoOffset = -40,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 200 : 120,
                DefaultTdcA = highCoreCount ? 140 : 90,
                DefaultEdcA = highCoreCount ? 180 : 125,
                HardMaxPptW = 260,
                HardMaxTdcA = 190,
                HardMaxEdcA = 250
            },
            RyzenGeneration.Zen4Raphael => new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = isPhoenix ? "Phoenix (Zen 4)" : "Raphael (Zen 4)",
                GenerationLabel = isPhoenix ? "AMD Ryzen 8000G Series (Phoenix • Zen 4 • AM5)" : "AMD Ryzen 7000 Series (Zen 4 • AM5)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.155,
                RecommendedMaxDailyVoltageV = 1.200,
                VoltageWarningThresholdV = 1.235,
                HardMaxVoltageV = 1.300,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 5100,
                HardMaxManualFreqMHz = 5550,
                DefaultThermalAbortC = 90,
                HardMaxThermalC = 95,
                MinCoOffset = -35,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 200 : 120,
                DefaultTdcA = highCoreCount ? 140 : 85,
                DefaultEdcA = highCoreCount ? 180 : 125,
                HardMaxPptW = 250,
                HardMaxTdcA = 185,
                HardMaxEdcA = 240
            },
            RyzenGeneration.Zen3Vermeer => new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = isCezanne ? "Cezanne (Zen 3)" : "Vermeer (Zen 3)",
                GenerationLabel = isCezanne ? "AMD Ryzen 5000 Series (Cezanne • Zen 3 • AM4)" : "AMD Ryzen 5000 Series (Zen 3 • AM4)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.925,
                DefaultAllCoreVoltageV = 1.185,
                RecommendedMaxDailyVoltageV = 1.250,
                VoltageWarningThresholdV = 1.275,
                HardMaxVoltageV = 1.350,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = isCezanne ? 4200 : 4450,
                HardMaxManualFreqMHz = isCezanne ? 4650 : 4950,
                DefaultThermalAbortC = 86,
                HardMaxThermalC = 90,
                MinCoOffset = -30,
                MaxCoOffset = 30,
                DefaultPptW = isCezanne ? 88 : (highCoreCount ? 142 : 88),
                DefaultTdcA = isCezanne ? 60 : (highCoreCount ? 95 : 60),
                DefaultEdcA = isCezanne ? 90 : (highCoreCount ? 140 : 90),
                HardMaxPptW = 220,
                HardMaxTdcA = 160,
                HardMaxEdcA = 200
            },
            RyzenGeneration.Zen2Matisse => new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = isRenoir ? "Renoir (Zen 2)" : "Matisse (Zen 2)",
                GenerationLabel = isRenoir ? "AMD Ryzen 4000 Series (Renoir • Zen 2 • AM4)" : "AMD Ryzen 3000 Series (Zen 2 • AM4)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = false,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.950,
                DefaultAllCoreVoltageV = 1.175,
                RecommendedMaxDailyVoltageV = 1.225,
                VoltageWarningThresholdV = 1.250,
                HardMaxVoltageV = 1.325,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = 4150,
                HardMaxManualFreqMHz = 4550,
                DefaultThermalAbortC = 86,
                HardMaxThermalC = 90,
                MinCoOffset = -30,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 142 : 88,
                DefaultTdcA = highCoreCount ? 95 : 60,
                DefaultEdcA = highCoreCount ? 140 : 90,
                HardMaxPptW = 200,
                HardMaxTdcA = 140,
                HardMaxEdcA = 180
            },
            _ => new RyzenSafetyEnvelope
            {
                Generation = RyzenGeneration.Unknown,
                Codename = isX3D ? "Future/Unknown X3D (Protetto)" : "CPU Non Mappata (Solo Lettura)",
                GenerationLabel = "Modalità Diagnostica Sicura (Read-Only SMU — OC Bloccato)",
                IsX3D = isX3D,
                SupportsManualAllCoreOc = false,
                SupportsCurveOptimizer = false,
                SupportsCurveShaper = false,
                X3DProtectionNote = "PROTEZIONE FAIL-CLOSED: CPU futura/non mappata rilevata — scrittura SMU e OC manuale bloccati finché non validata.",
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.100,
                RecommendedMaxDailyVoltageV = 1.125,
                HardMaxVoltageV = 1.150,
                DefaultThermalAbortC = 85,
                HardMaxThermalC = 89
            }
        };
    }

    public double ClampVoltage(double volts) => Math.Clamp(volts, MinSafeVoltageV, HardMaxVoltageV);
    public int ClampFrequencyMHz(int mhz) => Math.Clamp(mhz, MinManualFreqMHz, HardMaxManualFreqMHz);
    public int ClampCo(int offset) => Math.Clamp(offset, MinCoOffset, MaxCoOffset);
    public int ClampPpt(int watts) => Math.Clamp(watts, 45, HardMaxPptW);
    public int ClampTdc(int amps) => Math.Clamp(amps, 35, HardMaxTdcA);
    public int ClampEdc(int amps) => Math.Clamp(amps, 45, HardMaxEdcA);
}

public sealed class CpuTopologyInfo
{
    public string ProcessorName { get; set; } = "Unknown CPU";
    public string VendorIdentifier { get; set; } = string.Empty;
    public string ArchitectureNote { get; set; } = string.Empty;
    public RyzenGeneration Generation { get; set; } = RyzenGeneration.Unknown;
    public RyzenSafetyEnvelope SafetyEnvelope { get; set; } = RyzenSafetyEnvelope.ForGeneration(RyzenGeneration.Unknown, 6);
    public bool IsAmdRyzen { get; set; }
    public int PhysicalCores { get; set; }
    public int LogicalProcessors { get; set; }
    public bool SmtEnabled => LogicalProcessors > PhysicalCores;
    public int CcdCount { get; set; } = 1;
    public int BaseClockMHz { get; set; }
    public int L2CacheKBPerCore { get; set; }
    public int L3CacheMBTotal { get; set; }
    public List<CoreMapping> CoreMappings { get; set; } = new();
}

public sealed class CoreMapping
{
    public int PhysicalCoreIndex { get; set; }
    public int CcdIndex { get; set; }
    public List<int> LogicalProcessorIndices { get; set; } = new();
}

public sealed class CoreTelemetry : INotifyPropertyChanged
{
    private double _currentClockMHz;
    private double _maxClockMHz;
    private double _loadPercent;
    private int _curveOptimizerOffset;
    private int _recommendedCoOffset;
    private CoreDiagnosticState _diagnosticState = CoreDiagnosticState.Untested;
    private string _statusNote = "Non testato";
    private string _qualityBadge = "Da analizzare";
    private int _wheaCount;
    private bool _hasConverged;
    private double _measuredMaxBoostMHz;
    private int _aiPredictedCo;
    private double _aiWheaRiskPercent;
    private int _cppcScore;
    private int _cppcRank;
    private int? _liveBiosCoOffset;
    private double _perCoreVidVolts;
    private double _effectiveClockMHz;

    public int CoreIndex { get; init; }
    public int CcdIndex { get; init; }
    public string LogicalThreadsLabel { get; init; } = string.Empty;
    public List<int> LogicalIndices { get; init; } = new();

    public string CoreTitle => $"CORE {CoreIndex}";
    public string CcdLabel => $"CCD {CcdIndex}";

    public double CurrentClockMHz
    {
        get => _currentClockMHz;
        set { if (Math.Abs(_currentClockMHz - value) > 0.5) { _currentClockMHz = value; OnPropertyChanged(); } }
    }

    public double MaxClockMHz
    {
        get => _maxClockMHz;
        set { if (Math.Abs(_maxClockMHz - value) > 0.5) { _maxClockMHz = value; OnPropertyChanged(); } }
    }

    public double LoadPercent
    {
        get => _loadPercent;
        set
        {
            if (Math.Abs(_loadPercent - value) > 0.2)
            {
                _loadPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HeatTileBgHex));
                OnPropertyChanged(nameof(HeatTileBorderHex));
                OnPropertyChanged(nameof(HeatIntensityLabel));
            }
        }
    }

    public string HeatTileBgHex => WheaCount > 0 || DiagnosticState == CoreDiagnosticState.WheaDetected
        ? "#33181D"
        : LoadPercent >= 80 ? "#311E17"
        : LoadPercent >= 40 ? "#242219"
        : LoadPercent >= 12 ? "#17252B"
        : "#141A22";

    public string HeatTileBorderHex => WheaCount > 0 || DiagnosticState == CoreDiagnosticState.WheaDetected
        ? "#E05D66"
        : LoadPercent >= 80 ? "#E87635"
        : LoadPercent >= 40 ? "#E5A93C"
        : LoadPercent >= 12 ? "#56C2D6"
        : "#2E3545";

    public string HeatIntensityLabel => WheaCount > 0
        ? $"WHEA:{WheaCount}"
        : (CppcRank == 1 ? "★ GOLD #1"
            : CppcRank == 2 ? "★ GOLD #2"
            : LoadPercent >= 80 ? "HOT"
            : LoadPercent >= 35 ? "ACTIVE"
            : "COOL");

    public int CurveOptimizerOffset
    {
        get => _curveOptimizerOffset;
        set
        {
            int clamped = Math.Clamp(value, -50, 30);
            if (_curveOptimizerOffset != clamped)
            {
                _curveOptimizerOffset = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CurveOptimizerDisplay));
            }
        }
    }

    public string CurveOptimizerDisplay => CurveOptimizerOffset == 0
        ? "0"
        : (CurveOptimizerOffset > 0 ? $"+{CurveOptimizerOffset}" : CurveOptimizerOffset.ToString());

    public int RecommendedCoOffset
    {
        get => _recommendedCoOffset;
        set
        {
            int clamped = Math.Clamp(value, -50, 30);
            if (_recommendedCoOffset != clamped)
            {
                _recommendedCoOffset = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RecommendedCoDisplay));
            }
        }
    }

    public string RecommendedCoDisplay => RecommendedCoOffset == 0
        ? "0"
        : (RecommendedCoOffset > 0 ? $"+{RecommendedCoOffset}" : RecommendedCoOffset.ToString());

    public CoreDiagnosticState DiagnosticState
    {
        get => _diagnosticState;
        set
        {
            if (_diagnosticState != value)
            {
                _diagnosticState = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DiagnosticStateLabel));
                OnPropertyChanged(nameof(StateColorHex));
            }
        }
    }

    public string DiagnosticStateLabel => Services.LocalizationService.IsEnglishGlobal
        ? DiagnosticState switch
        {
            CoreDiagnosticState.Untested => "Idle",
            CoreDiagnosticState.Testing => "Testing...",
            CoreDiagnosticState.ProbingDeeper => "Probing limit...",
            CoreDiagnosticState.StableConverged => "Stable",
            CoreDiagnosticState.Unstable => "Unstable",
            CoreDiagnosticState.WheaDetected => "WHEA Error",
            _ => "N/A"
        }
        : DiagnosticState switch
        {
            CoreDiagnosticState.Untested => "In attesa",
            CoreDiagnosticState.Testing => "In test...",
            CoreDiagnosticState.ProbingDeeper => "Ricerca limite...",
            CoreDiagnosticState.StableConverged => "Stabile",
            CoreDiagnosticState.Unstable => "Instabile",
            CoreDiagnosticState.WheaDetected => "Errore WHEA",
            _ => "N/D"
        };

    public string StateColorHex => DiagnosticState switch
    {
        CoreDiagnosticState.Testing or CoreDiagnosticState.ProbingDeeper => "#56C2D6",
        CoreDiagnosticState.StableConverged => "#43C481",
        CoreDiagnosticState.Unstable => "#E5A93C",
        CoreDiagnosticState.WheaDetected => "#E05D66",
        _ => "#7B8494"
    };

    public bool HasConverged
    {
        get => _hasConverged;
        set { if (_hasConverged != value) { _hasConverged = value; OnPropertyChanged(); } }
    }

    public string QualityBadge
    {
        get => Services.LocalizationService.IsEnglishGlobal && _qualityBadge == "Da analizzare"
            ? "Pending"
            : _qualityBadge;
        set { if (_qualityBadge != value) { _qualityBadge = value; OnPropertyChanged(); } }
    }

    public string StatusNote
    {
        get => Services.LocalizationService.IsEnglishGlobal && _statusNote == "Non testato"
            ? "Not tested"
            : _statusNote;
        set { if (_statusNote != value) { _statusNote = value; OnPropertyChanged(); } }
    }

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(DiagnosticStateLabel));
        OnPropertyChanged(nameof(QualityBadge));
        OnPropertyChanged(nameof(StatusNote));
    }

    public int WheaCount
    {
        get => _wheaCount;
        set { if (_wheaCount != value) { _wheaCount = value; OnPropertyChanged(); } }
    }

    public double MeasuredMaxBoostMHz
    {
        get => _measuredMaxBoostMHz;
        set { if (Math.Abs(_measuredMaxBoostMHz - value) > 0.5) { _measuredMaxBoostMHz = value; OnPropertyChanged(); OnPropertyChanged(nameof(MeasuredMaxBoostDisplay)); } }
    }

    public string MeasuredMaxBoostDisplay => MeasuredMaxBoostMHz > 100 ? $"{MeasuredMaxBoostMHz:F0} MHz" : "-";

    public int AiPredictedCo
    {
        get => _aiPredictedCo;
        set { if (_aiPredictedCo != value) { _aiPredictedCo = value; OnPropertyChanged(); OnPropertyChanged(nameof(AiPredictedCoDisplay)); } }
    }

    public string AiPredictedCoDisplay => AiPredictedCo == 0 ? "0" : (AiPredictedCo > 0 ? $"+{AiPredictedCo}" : AiPredictedCo.ToString());

    public double AiWheaRiskPercent
    {
        get => _aiWheaRiskPercent;
        set { if (Math.Abs(_aiWheaRiskPercent - value) > 0.1) { _aiWheaRiskPercent = value; OnPropertyChanged(); OnPropertyChanged(nameof(AiWheaRiskDisplay)); } }
    }

    public string AiWheaRiskDisplay => $"{AiWheaRiskPercent:F1}%";

    public int CppcScore
    {
        get => _cppcScore;
        set { if (_cppcScore != value) { _cppcScore = value; OnPropertyChanged(); OnPropertyChanged(nameof(CppcDisplay)); } }
    }

    public int CppcRank
    {
        get => _cppcRank;
        set { if (_cppcRank != value) { _cppcRank = value; OnPropertyChanged(); OnPropertyChanged(nameof(CppcDisplay)); OnPropertyChanged(nameof(CppcBadgeColorHex)); } }
    }

    public string CppcDisplay => _cppcScore > 0
        ? (_cppcRank == 1 ? $"★ CPPC {_cppcScore}" : (_cppcRank == 2 ? $"☆ CPPC {_cppcScore}" : $"CPPC {_cppcScore}"))
        : string.Empty;

    public string CppcBadgeColorHex => _cppcRank switch
    {
        1 => "#E5A93C",
        2 => "#98A2B3",
        _ => "#6E7687"
    };

    public int? LiveBiosCoOffset
    {
        get => _liveBiosCoOffset;
        set { if (_liveBiosCoOffset != value) { _liveBiosCoOffset = value; OnPropertyChanged(); OnPropertyChanged(nameof(LiveBiosCoDisplay)); } }
    }

    public string LiveBiosCoDisplay => _liveBiosCoOffset.HasValue
        ? (_liveBiosCoOffset.Value > 0 ? $"+{_liveBiosCoOffset.Value}" : _liveBiosCoOffset.Value.ToString())
        : "-";

    public double PerCoreVidVolts
    {
        get => _perCoreVidVolts;
        set { if (Math.Abs(_perCoreVidVolts - value) > 0.002) { _perCoreVidVolts = value; OnPropertyChanged(); OnPropertyChanged(nameof(PerCoreVidDisplay)); } }
    }

    public string PerCoreVidDisplay => _perCoreVidVolts > 0.5 ? $"{_perCoreVidVolts:F3}V" : "-";

    public double EffectiveClockMHz
    {
        get => _effectiveClockMHz;
        set { if (Math.Abs(_effectiveClockMHz - value) > 1.0) { _effectiveClockMHz = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class HybridOcConfig
{
    public bool Enabled { get; set; }
    public int P2EnterLoadPercent { get; set; } = 50;
    public int P1ReturnLoadPercent { get; set; } = 30;
    public int HysteresisSeconds { get; set; } = 2;

    // P2 Heavy All-Core target (0 = resolved dynamically from RyzenSafetyEnvelope)
    public int P2AllCoreFreqMHz { get; set; }
    public double P2TargetVoltageV { get; set; } = 1.200;

    // Thermal & WHEA Watchdog
    public int ThermalAbortC { get; set; } = 88;
    public bool RevertOnWhea { get; set; } = true;
}

public sealed class TuningProfile
{
    public string Name { get; set; } = "Default";
    public string Description { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public OperatingMode Mode { get; set; } = OperatingMode.Pbo2CurveOptimizer;

    // PBO2 Limits
    public int PptWatts { get; set; } = 142;
    public int TdcAmps { get; set; } = 95;
    public int EdcAmps { get; set; } = 140;
    public int MaxBoostOverrideMHz { get; set; } = 0; // -200 to +200 MHz
    public int PboScalar { get; set; } = 1; // 1x to 10x
    public int ThermalThrottleLimitC { get; set; } = 85;

    // Manual All-Core OC / Hybrid P2 (0 = resolved dynamically from RyzenSafetyEnvelope)
    public int ManualAllCoreFreqMHz { get; set; }
    public double ManualVoltageV { get; set; } = 1.200;

    // Zen 5 Curve Shaper summary offsets (optional for Ryzen 9000 BIOS export)
    public int CurveShaperMinFreqOffset { get; set; } = 0;
    public int CurveShaperMedFreqOffset { get; set; } = -10;
    public int CurveShaperHighFreqOffset { get; set; } = -15;
    public int CurveShaperMaxFreqOffset { get; set; } = -10;

    // Per-core Curve Optimizer offsets (indexed by physical core)
    public Dictionary<int, int> PerCoreCoOffsets { get; set; } = new();

    // Per-core measured peak stable frequencies (MHz) from Per-Core Gaming OC Auto-Tuner
    public Dictionary<int, int> PerCoreMaxFreqMHz { get; set; } = new();

    // P1-04 (T09): Immutable certification fingerprint tied to the EXACT verified configuration.
    // Must be cleared immediately whenever any tuning parameter is edited!
    public string CertifiedConfigFingerprint { get; set; } = string.Empty;
    public bool IsHardwareCertified { get; set; }

    public string ComputeCurrentFingerprint()
    {
        string coPart = PerCoreCoOffsets == null || PerCoreCoOffsets.Count == 0
            ? string.Empty
            : string.Join(",", PerCoreCoOffsets.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"));
        return $"{Mode}|{ManualAllCoreFreqMHz}@{ManualVoltageV:F3}|PBO:{PptWatts}/{TdcAmps}/{EdcAmps}/{ThermalThrottleLimitC}/{PboScalar}/{MaxBoostOverrideMHz}|CO:{coPart}";
    }

    public bool IsCertificationValid() =>
        IsHardwareCertified &&
        !string.IsNullOrEmpty(CertifiedConfigFingerprint) &&
        string.Equals(CertifiedConfigFingerprint, ComputeCurrentFingerprint(), StringComparison.Ordinal);

    public void InvalidateCertification()
    {
        IsHardwareCertified = false;
        CertifiedConfigFingerprint = string.Empty;
    }

    public void MarkHardwareCertified()
    {
        CertifiedConfigFingerprint = ComputeCurrentFingerprint();
        IsHardwareCertified = true;
    }
}

public sealed class AutoTunerProfileCardItem
{
    public required TuningProfile Profile { get; init; }
    public required string Name { get; init; }
    public required string CoSummary { get; init; }
    public required string MetaSummary { get; init; }
    public bool IsActive { get; init; }
    public string BorderHex => IsActive ? "#43C481" : "#2E3340";
    public string BadgeText => Services.LocalizationService.IsEnglishGlobal
        ? (IsActive ? "ACTIVE" : "READY")
        : (IsActive ? "ATTIVO" : "PRONTO");
    public string BadgeBgHex => IsActive ? "#182C23" : "#232732";
    public string BadgeFgHex => IsActive ? "#43C481" : "#98A2B3";
    public string ActionButtonText => Services.LocalizationService.IsEnglishGlobal
        ? (IsActive ? "✓ Active" : "⚡ Apply")
        : (IsActive ? "✓ Attivo" : "⚡ Applica");
}

/// <summary>
/// Dynamic workload/custom profile row displayed in the Control Center Profiles Table
/// (1T-4T, 5T-8T, 9T-16T, ALL (GAME), ALL (AVX2), AUTO-TUNER, CUSTOM #1/#2, MANUAL OC).
/// Persisted automatically in %LocalAppData%\RyzenTuner\Profiles\_profiles_table.json.
/// </summary>
public enum ProfileRowScope
{
    Auto = 0,
    DynamicPbo = 1,
    SingleCoreOnly = 2,
    PerCore = 3,
    AllCoreGaming = 4,
    AllCoreAvx2 = 5,
    ManualAllCore = 6
}

public sealed class ProfileTableRow : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private bool _enabled = true;
    private int _vidMv = 1180;
    private int _targetFreqMHz = 4450;
    private bool _dynamic = true;
    private int _thermalLimitC = 85;
    private int _pptWatts = 142;
    private int _tdcAmps = 95;
    private int _edcAmps = 140;
    private int _pboScalar = 1;
    private bool _isActive;
    private bool _isManualOcRow;
    private ProfileRowScope _scope = ProfileRowScope.Auto;
    private Dictionary<int, int> _perCoreCo = new();
    private DateTime _updatedAtUtc = DateTime.UtcNow;

    public string Name { get => _name; set { if (_name != value) { _name = value; OnPropertyChanged(); } } }
    public bool Enabled { get => _enabled; set { if (_enabled != value) { _enabled = value; OnPropertyChanged(); } } }
    public int VidMv { get => _vidMv; set { if (_vidMv != value) { _vidMv = Math.Clamp(value, 850, 1400); OnPropertyChanged(); OnPropertyChanged(nameof(VidColorHex)); } } }
    public int TargetFreqMHz { get => _targetFreqMHz; set { if (_targetFreqMHz != value) { _targetFreqMHz = Math.Clamp(value, 2500, 6200); OnPropertyChanged(); } } }
    public bool Dynamic { get => _dynamic; set { if (_dynamic != value) { _dynamic = value; OnPropertyChanged(); } } }
    public int ThermalLimitC { get => _thermalLimitC; set { if (_thermalLimitC != value) { _thermalLimitC = Math.Clamp(value, 60, 95); OnPropertyChanged(); } } }
    public int PptWatts { get => _pptWatts; set { if (_pptWatts != value) { _pptWatts = value; OnPropertyChanged(); } } }
    public int TdcAmps { get => _tdcAmps; set { if (_tdcAmps != value) { _tdcAmps = value; OnPropertyChanged(); } } }
    public int EdcAmps { get => _edcAmps; set { if (_edcAmps != value) { _edcAmps = value; OnPropertyChanged(); } } }
    public int PboScalar { get => _pboScalar; set { if (_pboScalar != value) { _pboScalar = Math.Clamp(value, 1, 10); OnPropertyChanged(); } } }
    public bool IsManualOcRow { get => _isManualOcRow; set { if (_isManualOcRow != value) { _isManualOcRow = value; OnPropertyChanged(); } } }
    public DateTime UpdatedAtUtc { get => _updatedAtUtc; set { _updatedAtUtc = value; OnPropertyChanged(); } }

    public ProfileRowScope Scope { get => _scope; set { if (_scope != value) { _scope = value; OnPropertyChanged(); } } }

    /// <summary>
    /// P0-01: Resolves the binding execution scope for this row (safely handling legacy JSON rows).
    /// 1T-4T / Single-Core / intermediate interpolated tiers NEVER resolve to global ManualAllCore.
    /// </summary>
    public ProfileRowScope ResolveEffectiveScope()
    {
        if (_scope != ProfileRowScope.Auto)
            return _scope;

        string n = _name ?? string.Empty;
        if (n.StartsWith("1T", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("1T-4T", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("SINGLE", StringComparison.OrdinalIgnoreCase))
        {
            return _dynamic ? ProfileRowScope.DynamicPbo : ProfileRowScope.SingleCoreOnly;
        }
        if (n.Contains("5T-8T", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("9T-16T", StringComparison.OrdinalIgnoreCase))
        {
            return ProfileRowScope.DynamicPbo;
        }
        if (_isManualOcRow || n.Contains("MANUAL", StringComparison.OrdinalIgnoreCase))
            return ProfileRowScope.ManualAllCore;
        if (!_dynamic && n.Contains("AVX2", StringComparison.OrdinalIgnoreCase))
            return ProfileRowScope.AllCoreAvx2;
        if (!_dynamic && n.Contains("GAME", StringComparison.OrdinalIgnoreCase))
            return ProfileRowScope.AllCoreGaming;
        return _dynamic ? ProfileRowScope.DynamicPbo : ProfileRowScope.ManualAllCore;
    }

    public bool PermitsGlobalAllCoreOc =>
        ResolveEffectiveScope() is ProfileRowScope.AllCoreGaming or ProfileRowScope.AllCoreAvx2 or ProfileRowScope.ManualAllCore;

    public Dictionary<int, int> PerCoreCo
    {
        get => _perCoreCo;
        set { _perCoreCo = value ?? new(); OnPropertyChanged(); OnPropertyChanged(nameof(CoAvgDisplay)); }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(NameColorHex));
            }
        }
    }

    public string CoAvgDisplay => _perCoreCo.Count > 0
        ? $"{_perCoreCo.Values.Average():+0.#;-0.#;0}"
        : "0";

    public string VidColorHex => _vidMv switch
    {
        <= 1150 => "#43C481",
        <= 1240 => "#E5A93C",
        _ => "#E05D66"
    };

    public string NameColorHex => _isActive ? "#43C481" : "#E4E7EC";
    public string ActionButtonText => Services.LocalizationService.IsEnglishGlobal
        ? (_isActive ? "✓ Active" : "⚡ Apply")
        : (_isActive ? "✓ Attivo" : "⚡ Applica");

    public void RefreshLocalizedLabels() => OnPropertyChanged(nameof(ActionButtonText));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class WheaEventEntry
{
    public DateTime Timestamp { get; init; }
    public int EventId { get; init; }
    public string Level { get; init; } = string.Empty;
    public int? ApicId { get; init; }
    public int? MappedPhysicalCore { get; init; }
    public string ErrorType { get; init; } = string.Empty;
    public string Bank { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;

    public string CoreDisplay => MappedPhysicalCore.HasValue
        ? $"Core #{MappedPhysicalCore.Value} (APIC {ApicId})"
        : (ApicId.HasValue ? $"APIC {ApicId}" : "N/D");
}

// =========================================================================
// v5.0.0 — ENTHUSIAST LAB & PRO HARDWARE TELEMETRY MODELS
// =========================================================================

public sealed class BiosSmuSyncSnapshot
{
    public bool IsLiveData { get; init; }
    public DateTime CapturedAtUtc { get; init; } = DateTime.UtcNow;
    public Dictionary<int, int> LivePerCoreCo { get; init; } = new();
    public int? FMaxMHz { get; init; }
    public double? PboScalar { get; init; }
    public int? FusedPptW { get; init; }
    public int? FusedTdcA { get; init; }
    public int? FusedEdcA { get; init; }
    public bool IsManualOcActive { get; init; }
    public bool? IsProchotEnabled { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class CppcCcdTelemetrySnapshot
{
    public bool IsLiveData { get; init; }
    public Dictionary<int, int> PerCoreCppcScore { get; init; } = new();
    public Dictionary<int, double> PerCoreVidVolts { get; init; } = new();
    public Dictionary<int, double> PerCoreHwClockMHz { get; init; } = new();
    public double? Ccd0TempC { get; init; }
    public double? Ccd1TempC { get; init; }
}

public sealed class MemoryTimingsSnapshot
{
    public bool IsLiveData { get; init; }
    public string MemoryType { get; init; } = "DDR4/DDR5";
    public string TotalCapacityLabel { get; init; } = "-";
    public bool? IsExpoActive { get; init; }
    public bool IsDdr5 { get; init; }
    /// <summary>Physical memory clock (MCLK) in MHz (e.g., 1800 MHz for DDR4-3600, 3000 MHz for DDR5-6000).</summary>
    public double DramFreqMHz { get; init; }
    /// <summary>Effective DDR data rate (e.g., 3600 MHz for DDR4-3600, 6000 MT/s for DDR5-6000).</summary>
    public double EffectiveMtps => DramFreqMHz > 100 ? DramFreqMHz * 2.0 : 0;
    public string SpeedUnit => IsDdr5 ? "MT/s" : "MHz";
    public string SpeedDisplay => EffectiveMtps > 200
        ? $"{EffectiveMtps:F0} {SpeedUnit}"
        : "-";
    public int Tcl { get; init; }
    public int Trcdrd { get; init; }
    public int Trcdwr { get; init; }
    public int Trp { get; init; }
    public int Tras { get; init; }
    public int Trc { get; init; }
    public int Trfc { get; init; }
    public double TrfcNs { get; init; }
    public int Trrds { get; init; }
    public int Trrdl { get; init; }
    public int Tfaw { get; init; }
    public int Trefi { get; init; }
    public bool GearDownMode { get; init; }
    public string CommandRate { get; init; } = "1T";
    public double? FclkMHz { get; init; }
    public double? UclkMHz { get; init; }
    public double? MclkMHz { get; init; }
    public string SyncRatioLabel { get; init; } = "N/D";
    public double EstimatedLatencyNs { get; init; }
    public string GamingBottleneckGrade { get; init; } = "N/D";
    public string GamingBottleneckColorHex { get; init; } = "#98A2B3";
    public string TuningAdvice { get; init; } = string.Empty;

    public string PrimaryTimingsDisplay => Tcl > 0
        ? $"{MemoryType} {EffectiveMtps:F0} {SpeedUnit} (MCLK {DramFreqMHz:F0} MHz)  •  CL{Tcl}-{Trcdrd}-{Trp}-{Tras} (tRC {Trc}, tRFC {Trfc})"
        : (Services.LocalizationService.IsEnglishGlobal ? "Enable PawnIO / Run RAM scan" : "Attiva PawnIO / Avvia lettura RAM");
}

/// <summary>
/// Zen 5 (Ryzen 9000) 15-point Curve Shaper Matrix: 5 Frequency bands x 3 Temperature bands.
/// </summary>
public sealed class CurveShaperBandRow : INotifyPropertyChanged
{
    private int _lowTempMargin;
    private int _medTempMargin;
    private int _highTempMargin;

    public int FrequencyTierIndex { get; init; }
    public string BandName { get; init; } = string.Empty;
    public string BandHint { get; init; } = string.Empty;

    public int LowTempMargin
    {
        get => _lowTempMargin;
        set { int c = Math.Clamp(value, -30, 30); if (_lowTempMargin != c) { _lowTempMargin = c; OnPropertyChanged(); } }
    }

    public int MedTempMargin
    {
        get => _medTempMargin;
        set { int c = Math.Clamp(value, -30, 30); if (_medTempMargin != c) { _medTempMargin = c; OnPropertyChanged(); } }
    }

    public int HighTempMargin
    {
        get => _highTempMargin;
        set { int c = Math.Clamp(value, -30, 30); if (_highTempMargin != c) { _highTempMargin = c; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? p = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

public sealed class AppProfileRule
{
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TargetProfileRowName { get; set; } = "ALL (GAME)";
    public string GpuProfileName { get; set; } = string.Empty;
    public bool EnableHybridOc { get; set; }
    public bool EnableGameBoost { get; set; } = true;
    public bool PinToX3dCcd0 { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public string LauncherSource { get; set; } = "Built-in";
}

public sealed class VfCurvePoint
{
    public int FrequencyMHz { get; init; }
    public double StockVoltageV { get; init; }
    public double TunedVoltageV { get; init; }
    public double EffectiveFreqMHz { get; init; }
    public bool IsClockStretchZone { get; init; }
}

public sealed class VrmLlcAdviceResult
{
    public bool Success { get; init; }
    public double IdleVcoreV { get; init; }
    public double LoadVcoreV { get; init; }
    public double LoadVidV { get; init; }
    public double MeasuredVdroopMv { get; init; }
    public double LoadCurrentAmps { get; init; }
    public double? VrmImpedanceMilliohm { get; init; }
    public string CurrentLlcGrade { get; init; } = "N/D";
    public string RecommendedBiosLlc { get; init; } = string.Empty;
    public string ExpectedGainSummary { get; init; } = string.Empty;
    public string AccentColorHex { get; init; } = "#43C481";
}

public sealed class SiliconCertificateData
{
    public string CpuName { get; init; } = string.Empty;
    public string Architecture { get; init; } = string.Empty;
    public int SiliconScore { get; init; }
    public string SiliconGrade { get; init; } = string.Empty;
    public string CppcGoldCoreLabel { get; init; } = "-";
    public Dictionary<int, int> PerCoreCo { get; init; } = new();
    public int GamingTargetFreqMHz { get; init; }
    public double? VrmImpedanceMilliohm { get; init; }
    public double PeakVdroopMv { get; init; }
    public int BenchmarkSingleCore { get; init; }
    public int BenchmarkMultiCore { get; init; }
    public int FleetPercentile { get; init; }
    public int FleetTotalSamples { get; init; }
    public string RamSummary { get; init; } = "-";
    public DateTime IssuedAtUtc { get; init; } = DateTime.UtcNow;
    public string VerificationHash { get; init; } = string.Empty;
}

public sealed class CcdHeatmapGroup
{
    public int CcdIndex { get; init; }
    public string RoleBadge { get; init; } = string.Empty;
    public string Header => string.IsNullOrEmpty(RoleBadge) ? $"CCD {CcdIndex}" : $"CCD {CcdIndex} • {RoleBadge}";
    public string Summary { get; init; } = string.Empty;
    public List<CoreTelemetry> Cores { get; init; } = new();
}
