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
    public bool IsX3D { get; init; }
    public bool SupportsManualAllCoreOc { get; init; } = true;
    public bool SupportsCurveOptimizer { get; init; } = true;
    public bool SupportsCurveShaper { get; init; }
    public string X3DProtectionNote { get; init; } = string.Empty;

    // Hard safety clamps (never bypassed)
    public double MinSafeVoltageV { get; init; } = 0.900;
    public double DefaultAllCoreVoltageV { get; init; } = 1.200;
    public double RecommendedMaxDailyVoltageV { get; init; } = 1.250;
    public double HardMaxVoltageV { get; init; } = 1.325;
    public int MinManualFreqMHz { get; init; } = 3200;
    public int DefaultAllCoreFreqMHz { get; init; } = 4450;
    public int HardMaxManualFreqMHz { get; init; } = 5200;
    public int DefaultThermalAbortC { get; init; } = 88;
    public int HardMaxThermalC { get; init; } = 95;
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
                X3DProtectionNote = "Ryzen 9000X3D (2ª gen 3D V-Cache): OC sbloccato con limiti Vcore extra-sicuri (max 1.240V).",
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.150,
                RecommendedMaxDailyVoltageV = 1.180,
                HardMaxVoltageV = 1.240,
                MinManualFreqMHz = 4200,
                DefaultAllCoreFreqMHz = 5100,
                HardMaxManualFreqMHz = 5500,
                DefaultThermalAbortC = 89,
                HardMaxThermalC = 95,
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
                X3DProtectionNote = "PROTEZIONE 3D V-CACHE (7000X3D): OC manuale Vcore bloccato per proteggere la cache 3D. Usa Curve Optimizer + Hybrid OC PBO2 Eco!",
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.100,
                RecommendedMaxDailyVoltageV = 1.120,
                HardMaxVoltageV = 1.150,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 4850,
                HardMaxManualFreqMHz = 5050,
                DefaultThermalAbortC = 85,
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
                X3DProtectionNote = "PROTEZIONE 3D V-CACHE (5000X3D): OC manuale Vcore bloccato per sicurezza hardware. Usa Curve Optimizer + Hybrid OC PBO2 Eco!",
                MinSafeVoltageV = 0.925,
                DefaultAllCoreVoltageV = 1.150,
                RecommendedMaxDailyVoltageV = 1.150,
                HardMaxVoltageV = 1.180,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = 4450,
                HardMaxManualFreqMHz = 4550,
                DefaultThermalAbortC = 85,
                HardMaxThermalC = 90,
                MinCoOffset = -30,
                MaxCoOffset = 30,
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
                DefaultAllCoreVoltageV = 1.165,
                RecommendedMaxDailyVoltageV = 1.200,
                HardMaxVoltageV = 1.260,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 5200,
                HardMaxManualFreqMHz = 5700,
                DefaultThermalAbortC = 92,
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
                Codename = "Raphael (Zen 4)",
                GenerationLabel = "AMD Ryzen 7000 Series (Zen 4 • AM5)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.900,
                DefaultAllCoreVoltageV = 1.185,
                RecommendedMaxDailyVoltageV = 1.220,
                HardMaxVoltageV = 1.280,
                MinManualFreqMHz = 3800,
                DefaultAllCoreFreqMHz = 5100,
                HardMaxManualFreqMHz = 5600,
                DefaultThermalAbortC = 92,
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
                Codename = "Vermeer (Zen 3)",
                GenerationLabel = "AMD Ryzen 5000 Series (Zen 3 • AM4)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.925,
                DefaultAllCoreVoltageV = 1.200,
                RecommendedMaxDailyVoltageV = 1.250,
                HardMaxVoltageV = 1.325,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = 4450,
                HardMaxManualFreqMHz = 4950,
                DefaultThermalAbortC = 88,
                HardMaxThermalC = 90,
                MinCoOffset = -30,
                MaxCoOffset = 30,
                DefaultPptW = highCoreCount ? 142 : 88,
                DefaultTdcA = highCoreCount ? 95 : 60,
                DefaultEdcA = highCoreCount ? 140 : 90,
                HardMaxPptW = 220,
                HardMaxTdcA = 160,
                HardMaxEdcA = 200
            },
            RyzenGeneration.Zen2Matisse => new RyzenSafetyEnvelope
            {
                Generation = gen,
                Codename = "Matisse (Zen 2)",
                GenerationLabel = "AMD Ryzen 3000 Series (Zen 2 • AM4)",
                SupportsManualAllCoreOc = true,
                SupportsCurveOptimizer = false,
                SupportsCurveShaper = false,
                MinSafeVoltageV = 0.950,
                DefaultAllCoreVoltageV = 1.200,
                RecommendedMaxDailyVoltageV = 1.225,
                HardMaxVoltageV = 1.300,
                MinManualFreqMHz = 3400,
                DefaultAllCoreFreqMHz = 4150,
                HardMaxManualFreqMHz = 4600,
                DefaultThermalAbortC = 88,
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
                Codename = "Generic CPU",
                GenerationLabel = "Modalità Diagnostica Sicura (Read-Only SMU)",
                SupportsCurveOptimizer = true,
                SupportsCurveShaper = false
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
        set { if (Math.Abs(_loadPercent - value) > 0.2) { _loadPercent = value; OnPropertyChanged(); } }
    }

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

    public string DiagnosticStateLabel => DiagnosticState switch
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
        get => _qualityBadge;
        set { if (_qualityBadge != value) { _qualityBadge = value; OnPropertyChanged(); } }
    }

    public string StatusNote
    {
        get => _statusNote;
        set { if (_statusNote != value) { _statusNote = value; OnPropertyChanged(); } }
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

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class HybridOcConfig
{
    public bool Enabled { get; set; }
    public int P2EnterLoadPercent { get; set; } = 70;
    public int P1ReturnLoadPercent { get; set; } = 45;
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
}

public sealed class AutoTunerProfileCardItem
{
    public required TuningProfile Profile { get; init; }
    public required string Name { get; init; }
    public required string CoSummary { get; init; }
    public required string MetaSummary { get; init; }
    public bool IsActive { get; init; }
    public string BorderHex => IsActive ? "#43C481" : "#2E3340";
    public string BadgeText => IsActive ? "ATTIVO" : "PRONTO";
    public string BadgeBgHex => IsActive ? "#182C23" : "#232732";
    public string BadgeFgHex => IsActive ? "#43C481" : "#98A2B3";
    public string ActionButtonText => IsActive ? "✓ Attivo" : "⚡ Attiva";
}

/// <summary>
/// Dynamic workload/custom profile row displayed in the Control Center Profiles Table
/// (1T-4T, 5T-8T, 9T-16T, ALL (GAME), ALL (AVX2), AUTO-TUNER, CUSTOM #1/#2, MANUAL OC).
/// Persisted automatically in %LocalAppData%\RyzenTuner\Profiles\_profiles_table.json.
/// </summary>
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
    public string ActionButtonText => _isActive ? "✓" : "⚡";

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
