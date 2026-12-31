namespace RyzenTuner.Models;

public enum VramSpilloverSeverity
{
    Ok,
    Warning,
    Critical
}

/// <summary>
/// Live hardware VRAM &amp; PCIe Shared System Memory spillover telemetry (via DXGI IDXGIAdapter3 or GPU bridge fallback).
/// Detects when a game overflows dedicated GPU VRAM into system RAM over PCIe (primary cause of sudden FPS drops &amp; hitching).
/// </summary>
public sealed class VramSpilloverSnapshot
{
    public bool IsLive { get; init; }
    public string AdapterName { get; init; } = string.Empty;
    public long LocalVramUsedMB { get; init; }
    public long LocalVramBudgetMB { get; init; }
    public long NonLocalSpilloverMB { get; init; }
    public double LocalUsagePercent { get; init; }
    public VramSpilloverSeverity Severity { get; init; } = VramSpilloverSeverity.Ok;
    public string StatusBadge { get; init; } = "VRAM OK";
    public string StatusDetail { get; init; } = "Nessuno swap VRAM → RAM PCIe rilevato.";
    public string AdviceText { get; init; } = string.Empty;
    public string ColorHex => Severity switch
    {
        VramSpilloverSeverity.Critical => "#E05D66",
        VramSpilloverSeverity.Warning => "#E5A93C",
        _ => "#43C481"
    };
    public string CompactDisplay => IsLive
        ? $"VRAM {LocalVramUsedMB}/{LocalVramBudgetMB} MB ({LocalUsagePercent:F0}%) • PCIe Spillover {NonLocalSpilloverMB} MB"
        : "VRAM Monitor in attesa";
}

/// <summary>
/// Decision emitted by the Performance-First Anti-ECC VRAM Auto-Tuner at each frequency step.
/// Stops BEFORE GDDR6/GDDR6X silent ECC error-correction degrades real FPS or introduces multi-monitor artifacts.
/// </summary>
public sealed class VramAntiEccStepResult
{
    public int TestedVramMHz { get; init; }
    public bool TestedFastTiming { get; init; }
    public double MeasuredFps { get; init; }
    public double MeasuredStutterPct { get; init; }
    public double DeltaFromBaselinePct { get; init; }
    public double DeltaFromPeakPct { get; init; }
    public bool EccRegressionDetected { get; init; }
    public bool PlateauReached { get; init; }
    public bool ShouldStop { get; init; }
    public int RecommendedSafeVramMHz { get; init; }
    public bool RecommendedFastTiming { get; init; }
    public string VerdictMessage { get; init; } = string.Empty;
}
