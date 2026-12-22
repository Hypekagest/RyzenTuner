using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class TuningCompareSnapshot
{
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public string Label { get; set; } = "Baseline (Prima)";
    public string ProfileName { get; set; } = "Stock";
    public string CpuModel { get; set; } = string.Empty;
    public string GpuModel { get; set; } = string.Empty;
    public double CpuPeakClockMHz { get; set; }
    public double CpuTempC { get; set; }
    public double CpuPowerW { get; set; }
    public double GpuTempC { get; set; }
    public double GpuPowerW { get; set; }
    public double AverageFps { get; set; }
    public double OnePercentLowFps { get; set; }
    public int BenchSingleCore { get; set; }
    public int BenchMultiCore { get; set; }
    public double AverageCoOffset { get; set; }
}

public sealed class BeforeAfterStorage
{
    public TuningCompareSnapshot? Baseline { get; set; }
    public TuningCompareSnapshot? After { get; set; }
}

public sealed class TuningCompareReport
{
    public bool HasBaseline { get; init; }
    public bool HasAfter { get; init; }
    public string Headline { get; init; } = "Salva prima una Baseline (Prima), poi applica il tuning e clicca 'Misura Dopo'.";
    public string DeltaSummaryBadges { get; init; } = string.Empty;
    public string MarkdownReport { get; init; } = string.Empty;
}

/// <summary>
/// Persists a Before/After tuning benchmark snapshot (CPU score, temperatures, power draw,
/// and live game FPS + 1% Low) across restarts so users can objectively measure real gains.
/// </summary>
public sealed class BeforeAfterCompareService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;

    public BeforeAfterCompareService(string profilesDirectory)
    {
        _filePath = Path.Combine(profilesDirectory, "_before_after_compare.json");
    }

    public BeforeAfterStorage Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var data = JsonSerializer.Deserialize<BeforeAfterStorage>(File.ReadAllText(_filePath), JsonOptions);
                if (data != null) return data;
            }
        }
        catch { }
        return new BeforeAfterStorage();
    }

    public void Save(BeforeAfterStorage storage)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(storage, JsonOptions));
        }
        catch { }
    }

    public void Reset()
    {
        try { if (File.Exists(_filePath)) File.Delete(_filePath); } catch { }
    }

    public static TuningCompareReport ComputeComparison(TuningCompareSnapshot? before, TuningCompareSnapshot? after, bool english = false)
    {
        if (before == null)
        {
            return new TuningCompareReport
            {
                HasBaseline = false,
                HasAfter = false,
                Headline = english
                    ? "Step 1: Click 'Save Baseline (Before)' before tuning to record Stock performance."
                    : "Passo 1: Clicca 'Salva Baseline (Prima)' prima del tuning per registrare i valori Stock."
            };
        }

        if (after == null)
        {
            string baseLineInfo = $"Baseline '{before.ProfileName}' ({before.CapturedAtUtc.ToLocalTime():dd/MM HH:mm}) • SC {before.BenchSingleCore} / MC {before.BenchMultiCore}" +
                                  (before.CpuTempC > 0 ? $" • CPU {before.CpuTempC:F1}°C" : "") +
                                  (before.OnePercentLowFps >= 10 ? $" • 1% Low {before.OnePercentLowFps:F0} FPS" : "");
            return new TuningCompareReport
            {
                HasBaseline = true,
                HasAfter = false,
                Headline = english
                    ? $"Baseline saved! Now apply your tuning and click 'Measure After'. ({baseLineInfo})"
                    : $"Baseline salvata! Ora applica il tuning e clicca 'Misura Dopo'. ({baseLineInfo})"
            };
        }

        var badges = new List<string>();
        var inv = CultureInfo.InvariantCulture;

        if (before.BenchMultiCore > 0 && after.BenchMultiCore > 0)
        {
            double pct = ((after.BenchMultiCore - before.BenchMultiCore) * 100.0) / before.BenchMultiCore;
            badges.Add($"Multi-Core {(pct >= 0 ? "+" : "")}{pct.ToString("F1", inv)}%");
        }
        if (before.BenchSingleCore > 0 && after.BenchSingleCore > 0)
        {
            double pct = ((after.BenchSingleCore - before.BenchSingleCore) * 100.0) / before.BenchSingleCore;
            badges.Add($"Single-Core {(pct >= 0 ? "+" : "")}{pct.ToString("F1", inv)}%");
        }
        if (before.OnePercentLowFps >= 10 && after.OnePercentLowFps >= 10)
        {
            double pct = ((after.OnePercentLowFps - before.OnePercentLowFps) * 100.0) / before.OnePercentLowFps;
            badges.Add($"1% Low FPS {(pct >= 0 ? "+" : "")}{pct.ToString("F1", inv)}%");
        }
        if (before.AverageFps >= 10 && after.AverageFps >= 10)
        {
            double pct = ((after.AverageFps - before.AverageFps) * 100.0) / before.AverageFps;
            badges.Add($"Avg FPS {(pct >= 0 ? "+" : "")}{pct.ToString("F1", inv)}%");
        }
        if (before.CpuTempC > 15 && after.CpuTempC > 15)
        {
            double dT = after.CpuTempC - before.CpuTempC;
            badges.Add($"CPU Temp {(dT >= 0 ? "+" : "")}{dT.ToString("F1", inv)}°C");
        }
        if (before.CpuPowerW > 5 && after.CpuPowerW > 5)
        {
            double dW = after.CpuPowerW - before.CpuPowerW;
            badges.Add($"CPU Power {(dW >= 0 ? "+" : "")}{dW.ToString("F1", inv)}W");
        }

        string badgeLine = badges.Count > 0 ? string.Join("  •  ", badges) : (english ? "Measured cleanly" : "Confronto completato");

        var md = new StringBuilder();
        md.AppendLine("# RyzenTuner — Before vs After Tuning Report");
        md.AppendLine($"- **CPU:** {after.CpuModel}");
        if (!string.IsNullOrWhiteSpace(after.GpuModel)) md.AppendLine($"- **GPU:** {after.GpuModel}");
        md.AppendLine($"- **Baseline:** {before.ProfileName} ({before.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm})");
        md.AppendLine($"- **Tuned:** {after.ProfileName} ({after.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm})");
        md.AppendLine();
        md.AppendLine("| Metric | Before | After | Delta |");
        md.AppendLine("|---|---:|---:|---:|");
        if (before.BenchSingleCore > 0 || after.BenchSingleCore > 0)
            md.AppendLine($"| CPU Single-Core | {before.BenchSingleCore} | {after.BenchSingleCore} | {FormatPct(before.BenchSingleCore, after.BenchSingleCore)} |");
        if (before.BenchMultiCore > 0 || after.BenchMultiCore > 0)
            md.AppendLine($"| CPU Multi-Core | {before.BenchMultiCore} | {after.BenchMultiCore} | {FormatPct(before.BenchMultiCore, after.BenchMultiCore)} |");
        if (before.AverageFps >= 10 || after.AverageFps >= 10)
            md.AppendLine($"| Game Avg FPS | {before.AverageFps:F0} | {after.AverageFps:F0} | {FormatPct(before.AverageFps, after.AverageFps)} |");
        if (before.OnePercentLowFps >= 10 || after.OnePercentLowFps >= 10)
            md.AppendLine($"| Game 1% Low FPS | {before.OnePercentLowFps:F0} | {after.OnePercentLowFps:F0} | {FormatPct(before.OnePercentLowFps, after.OnePercentLowFps)} |");
        if (before.CpuTempC > 15 || after.CpuTempC > 15)
            md.AppendLine($"| CPU Temp | {before.CpuTempC:F1}°C | {after.CpuTempC:F1}°C | {(after.CpuTempC - before.CpuTempC):+0.0;-0.0;0.0}°C |");
        if (before.CpuPowerW > 5 || after.CpuPowerW > 5)
            md.AppendLine($"| CPU Package Power | {before.CpuPowerW:F1} W | {after.CpuPowerW:F1} W | {(after.CpuPowerW - before.CpuPowerW):+0.0;-0.0;0.0} W |");
        if (before.GpuTempC > 15 || after.GpuTempC > 15)
            md.AppendLine($"| GPU Temp | {before.GpuTempC:F0}°C | {after.GpuTempC:F0}°C | {(after.GpuTempC - before.GpuTempC):+0;-0;0}°C |");
        md.AppendLine();
        md.AppendLine($"**Summary:** {badgeLine}");

        return new TuningCompareReport
        {
            HasBaseline = true,
            HasAfter = true,
            Headline = english ? $"Real Measured Gain: {badgeLine}" : $"Guadagno Reale Misurato: {badgeLine}",
            DeltaSummaryBadges = badgeLine,
            MarkdownReport = md.ToString()
        };
    }

    private static string FormatPct(double before, double after)
    {
        if (before <= 0) return "-";
        double pct = ((after - before) * 100.0) / before;
        return $"{pct:+0.0;-0.0;0.0}%";
    }
}
