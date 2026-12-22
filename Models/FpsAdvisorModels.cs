namespace RyzenTuner.Models;

public enum BottleneckCategory
{
    IdleNoGame,
    GpuOptimalBound,
    CpuSingleThreadBound,
    CpuMultiCoreBound,
    RamLatencyBound,
    GpuDownclockRdna,
    FpsCapOrVsync,
    ThermalOrPowerThrottle
}

public enum AuditSeverity
{
    Ok,
    Info,
    Warning,
    Critical
}

/// <summary>
/// Live verified hardware/OS state collected by the System Audit so Live Bottleneck hints and
/// Match Session recommendations NEVER suggest enabling something that is ALREADY active (e.g. SAM/ReBAR or FCLK 1:1).
/// </summary>
public sealed class AdvisorSystemContext
{
    public bool? IsReBarEnabled { get; init; }
    public ulong ReBarApertureMB { get; init; }
    public bool? IsRamSynced1To1 { get; init; }
    public bool CanTightenSubTimings { get; init; }
    public string RamSubTimingSummary { get; init; } = string.Empty;
    public bool IsVbsEnabled { get; init; }
    public bool IsGpuMinClockLocked { get; init; }
    public bool HasSuboptimalGameConfig { get; init; }
}

public sealed class LiveBottleneckSnapshot
{
    public BottleneckCategory Category { get; init; } = BottleneckCategory.IdleNoGame;
    public string BadgeTitle { get; init; } = "IN ATTESA GIOCO 3D";
    public string BadgeColorHex { get; init; } = "#8B95A5";
    public string DiagnosisLine { get; init; } = "Avvia un gioco 3D: l'algoritmo incrocerà Core singolo, GPU, Clock, RAM e FPS ETW in tempo reale.";
    public string ImmediateActionHint { get; init; } = "Esegui la Scansione Sistema qui sotto per verificare lo stato reale del PC (SAM/ReBAR, RAM 1:1, timing, VBS, GPU).";

    public double CpuAvgLoadPct { get; init; }
    public double HottestCoreLoadPct { get; init; }
    public int HottestCoreIndex { get; init; }
    public int GpuLoadPct { get; init; }
    public int GpuClockMHz { get; init; }
    public int GpuTargetMaxClockMHz { get; init; }
    public int GpuHeadroomPct => Math.Clamp(100 - GpuLoadPct, 0, 100);
    public double CurrentFps { get; init; }
    public double OnePercentLowFps { get; init; }
    public string ActiveGameName { get; init; } = "-";
    public bool IsGamingActive { get; init; }
}

public sealed class SystemAuditCheckItem
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string StatusValue { get; init; } = string.Empty;
    public string EstimatedGainBadge { get; init; } = string.Empty;
    public string Explanation { get; init; } = string.Empty;
    public string ActionRecommendation { get; init; } = string.Empty;
    public AuditSeverity Severity { get; init; } = AuditSeverity.Ok;
    public string FixActionKey { get; init; } = string.Empty; // Optional 1-click fix key

    public string SeverityColorHex => Severity switch
    {
        AuditSeverity.Critical => "#E05D66",
        AuditSeverity.Warning => "#E5A93C",
        AuditSeverity.Info => "#56C2D6",
        _ => "#43C481"
    };

    public string SeverityBadge => Services.LocalizationService.IsEnglishGlobal
        ? Severity switch
        {
            AuditSeverity.Critical => "CRITICAL",
            AuditSeverity.Warning => "OPTIMIZABLE",
            AuditSeverity.Info => "INFO",
            _ => "OPTIMAL"
        }
        : Severity switch
        {
            AuditSeverity.Critical => "CRITICO",
            AuditSeverity.Warning => "OTTIMIZZABILE",
            AuditSeverity.Info => "INFO",
            _ => "OTTIMALE"
        };

    public bool HasOneClickFix => !string.IsNullOrEmpty(FixActionKey);
}

public sealed class CodConfigAuditResult
{
    public bool Found { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public int CurrentWorkerCount { get; init; }
    public int RecommendedWorkerCount { get; init; }
    public bool IsOptimal => Found && CurrentWorkerCount == RecommendedWorkerCount;
}

public sealed class GameSessionSummary
{
    public bool HasData { get; init; }
    public string GameName { get; init; } = "Nessuna sessione registrata";
    public int SampleCount { get; init; }
    public double DurationMinutes => Math.Round(SampleCount / 60.0, 1);

    public double PctGpuOptimal { get; init; }
    public double PctCpuSingleThread { get; init; }
    public double PctCpuMultiOrLimiter { get; init; }
    public double PctRamLatency { get; init; }
    public double PctGpuDownclock { get; init; }
    public double PctFpsCap { get; init; }
    public double PctThrottle { get; init; }

    public double AvgFps { get; init; }
    public double AvgOnePercentLowFps { get; init; }
    public double AvgGpuLoadPct { get; init; }
    public double AvgCpuLoadPct { get; init; }
    public double PeakSingleCoreLoadPct { get; init; }
    public double AvgGpuClockMHz { get; init; }

    public string DominantBottleneckTitle { get; init; } = Services.LocalizationService.IsEnglishGlobal
        ? "Launch a game with Watchdog enabled"
        : "Avvia una partita con il Watchdog attivo";
    public string DominantBottleneckColorHex { get; init; } = "#8B95A5";
    public string ExecutiveVerdict { get; init; } = Services.LocalizationService.IsEnglishGlobal
        ? "Play for at least 20–30 seconds: RyzenTuner will profile your full bottleneck balance and generate tailored fixes for your PC."
        : "Gioca almeno 20–30 secondi: RyzenTuner registrerà il profilo completo del collo di bottiglia e genererà solo i consigli realmente applicabili al tuo PC.";
    public List<string> TopRecommendations { get; init; } = new();
}
