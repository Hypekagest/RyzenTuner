using System.Text;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Generates a comprehensive Markdown diagnostic & tuning report summarizing
/// CPU topology, per-core stability results, CO recommendations, benchmarks, and WHEA logs.
/// </summary>
public static class ReportService
{
    public static string GenerateFullDiagnosticReport(
        CpuTopologyInfo topology,
        TuningProfile? profile,
        IReadOnlyList<CoreTelemetry> cores,
        IReadOnlyList<WheaEventEntry> wheaEvents,
        IReadOnlyList<BenchmarkResult> benchmarks,
        string activePowerPlanName,
        ProTelemetrySnapshot? proTelemetry = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} by Hypekagest © 2026 — Report Diagnostica & Tuning");
        sb.AppendLine($"Generato il: **{DateTime.Now:yyyy-MM-dd HH:mm:ss}** | *Copyright © 2026 Hypekagest — Tutti i diritti riservati. Vietata la distribuzione senza consenso.*");
        sb.AppendLine();
        sb.AppendLine("## 1. Sistema & CPU");
        sb.AppendLine($"- **Processore:** {topology.ProcessorName}");
        sb.AppendLine($"- **Architettura:** {topology.ArchitectureNote}");
        sb.AppendLine($"- **Topologia:** {topology.PhysicalCores} Core Fisici / {topology.LogicalProcessors} Thread ({topology.CcdCount} CCD)");
        sb.AppendLine($"- **Cache:** L2 {topology.L2CacheKBPerCore} KB/core • L3 {topology.L3CacheMBTotal} MB totali");
        sb.AppendLine($"- **Piano energetico Windows attivo:** {activePowerPlanName}");
        sb.AppendLine($"- **Sicurezza Driver:** Zero-WinRing0 (Compatibile Windows Defender & HVCI)");
        if (proTelemetry != null)
        {
            sb.AppendLine($"- **Vdroop Live / Picco:** {proTelemetry.VdroopDisplay} ({proTelemetry.VdroopSubText})");
            sb.AppendLine($"- **Clock Stretching:** {proTelemetry.ClockStretchDisplay} ({proTelemetry.ClockStretchSubText})");
            sb.AppendLine($"- **Bottleneck Limiter:** {proTelemetry.ActiveLimiterLabel} ({proTelemetry.ActiveLimiterSubText})");
            sb.AppendLine($"- **VSoC & Infinity Fabric:** {proTelemetry.VsocFabricDisplay} ({proTelemetry.VsocFabricSubText})");
            sb.AppendLine($"- **Margine Termico & Efficienza:** {proTelemetry.ThermalHeadroomDisplay} • {proTelemetry.EfficiencyDisplay} ({proTelemetry.EfficiencySubText})");
        }
        sb.AppendLine();

        sb.AppendLine("## 2. Matrice Stabilità & Curve Optimizer Per-Core");
        sb.AppendLine("| Core | CCD | Thread | CO Profilo | CO Consigliato | WHEA | Stato | Qualità Stimata |");
        sb.AppendLine("|---:|---:|:---|---:|---:|---:|:---|:---|");
        foreach (var c in cores)
        {
            string quality = CurveOptimizerAdvisor.ClassifyCoreQuality(c.RecommendedCoOffset, c.HasConverged);
            sb.AppendLine($"| Core #{c.CoreIndex} | CCD {c.CcdIndex} | {c.LogicalThreadsLabel} | {c.CurveOptimizerDisplay} | {c.RecommendedCoDisplay} | {c.WheaCount} | {c.DiagnosticStateLabel} | {quality} |");
        }
        sb.AppendLine();

        if (benchmarks.Count > 0)
        {
            sb.AppendLine("## 3. Storico Benchmark (Single-Core / Multi-Core)");
            sb.AppendLine("| Data | Profilo | Single-Core | Delta SC | Multi-Core | Delta MC | MP Ratio |");
            sb.AppendLine("|:---|:---|---:|:---|---:|:---|---:|");
            foreach (var b in benchmarks.Take(10))
            {
                sb.AppendLine($"| {b.Timestamp:yyyy-MM-dd HH:mm} | {b.ProfileName} | {b.SingleCoreScore} | {b.SingleCoreDeltaText} | {b.MultiCoreScore} | {b.MultiCoreDeltaText} | {b.MpRatio:F2}x |");
            }
            sb.AppendLine();
        }

        sb.AppendLine($"## 4. Eventi WHEA Recenti ({wheaEvents.Count})");
        if (wheaEvents.Count == 0)
        {
            sb.AppendLine("- Nessun errore hardware WHEA rilevato negli ultimi 14 giorni.");
        }
        else
        {
            foreach (var ev in wheaEvents.Take(15))
            {
                sb.AppendLine($"- `{ev.Timestamp:yyyy-MM-dd HH:mm:ss}` — **WHEA-{ev.EventId}** ({ev.CoreDisplay}) — {ev.ErrorType} — {ev.Summary}");
            }
        }
        sb.AppendLine();

        if (profile != null)
        {
            var ps = new ProfileService();
            sb.AppendLine("## 5. Scheda BIOS / UEFI Pronta all'Uso");
            sb.AppendLine("```text");
            sb.AppendLine(ps.GenerateBiosGuide(profile, topology).TrimEnd());
            sb.AppendLine("```");
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("*Copyright © 2026 Hypekagest — Tutti i diritti riservati. È vietata la distribuzione senza consenso.*");

        return sb.ToString();
    }
}
