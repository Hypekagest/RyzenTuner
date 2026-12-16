using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Exports a high-DPI shareable "Silicon Lottery Certificate" PNG card (Feature #12)
/// branded RyzenTuner by Hypekagest with verified hardware metrics and SHA-256 digest.
/// </summary>
public static class SiliconCertificateService
{
    public static string ComputeVerificationHash(SiliconCertificateData data)
    {
        string coSig = string.Join(",", data.PerCoreCo.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"));
        string raw = $"{data.CpuName}|{data.SiliconScore}|{data.GamingTargetFreqMHz}|{coSig}|{data.BenchmarkSingleCore}|{data.BenchmarkMultiCore}|{data.IssuedAtUtc:yyyyMMddHHmm}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16];
    }

    public static string ExportCertificatePng(SiliconCertificateData data, string outputPath)
    {
        string hash = string.IsNullOrWhiteSpace(data.VerificationHash)
            ? ComputeVerificationHash(data)
            : data.VerificationHash;

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        const int width = 1200;
        const int height = 675;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(18, 20, 26),
                Color.FromRgb(26, 30, 39),
                new Point(0, 0),
                new Point(1, 1));
            var cardBrush = new SolidColorBrush(Color.FromRgb(29, 32, 39));
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(46, 51, 64)), 1.5);
            var accentOrange = new SolidColorBrush(Color.FromRgb(255, 123, 41));
            var accentGreen = new SolidColorBrush(Color.FromRgb(67, 196, 129));
            var accentCyan = new SolidColorBrush(Color.FromRgb(86, 194, 214));
            var textPrimary = new SolidColorBrush(Color.FromRgb(228, 231, 236));
            var textMuted = new SolidColorBrush(Color.FromRgb(152, 162, 179));

            // Background + outer frame
            dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(0, 0, width, height), 16, 16);
            dc.DrawRectangle(accentOrange, null, new Rect(0, 0, width, 5));

            // Header
            DrawText(dc, "RYZENTUNER v5.0  •  SILICON LOTTERY CERTIFICATE", 42, 34, 15, accentOrange, FontWeights.SemiBold);
            DrawText(dc, data.CpuName, 42, 62, 30, textPrimary, FontWeights.SemiBold);
            DrawText(dc, $"{data.Architecture}   |   CPPC Gold Core: {data.CppcGoldCoreLabel}   |   RAM: {data.RamSummary}", 42, 106, 14, textMuted, FontWeights.Normal);

            // Top-Right Silicon Score Badge
            dc.DrawRoundedRectangle(cardBrush, new Pen(accentGreen, 1.5), new Rect(920, 32, 238, 106), 12, 12);
            DrawText(dc, "SILICON SCORE", 944, 46, 12, textMuted, FontWeights.SemiBold);
            DrawText(dc, $"{data.SiliconScore}/100", 944, 66, 34, accentGreen, FontWeights.SemiBold);
            DrawText(dc, $"{data.SiliconGrade} • Top {Math.Max(1, 100 - data.FleetPercentile)}%", 944, 110, 12, accentCyan, FontWeights.Normal);

            // 4 Metric Tiles
            DrawMetricTile(dc, cardBrush, borderPen, 42, 164, 266, 116, "GAMING OC TARGET",
                data.GamingTargetFreqMHz > 0 ? $"{data.GamingTargetFreqMHz} MHz" : "PBO2 Auto",
                "Profilo ALL (GAME) verificato", accentCyan, textPrimary, textMuted);

            DrawMetricTile(dc, cardBrush, borderPen, 324, 164, 266, 116, "VRM & VDROOP SVI2",
                data.VrmImpedanceMilliohm.HasValue ? $"{data.VrmImpedanceMilliohm:F2} mΩ" : $"-{data.PeakVdroopMv:F0} mV",
                $"Picco Vdroop: -{data.PeakVdroopMv:F0} mV", accentGreen, textPrimary, textMuted);

            DrawMetricTile(dc, cardBrush, borderPen, 606, 164, 266, 116, "BENCHMARK SC / MC",
                data.BenchmarkMultiCore > 0 ? $"{data.BenchmarkSingleCore} / {data.BenchmarkMultiCore}" : "Non eseguito",
                "RyzenTuner Native Bench", textPrimary, textPrimary, textMuted);

            DrawMetricTile(dc, cardBrush, borderPen, 888, 164, 270, 116, "CLOUD FLEET RANK",
                $"Percentile {data.FleetPercentile}°",
                $"Su {data.FleetTotalSamples} campioni fleet", accentOrange, textPrimary, textMuted);

            // Per-Core Curve Optimizer Map Card
            dc.DrawRoundedRectangle(cardBrush, borderPen, new Rect(42, 304, 1116, 250), 12, 12);
            DrawText(dc, "PER-CORE CURVE OPTIMIZER MAP (VERIFICATA)", 66, 324, 13, textMuted, FontWeights.SemiBold);

            var sortedCo = data.PerCoreCo.OrderBy(k => k.Key).Take(16).ToList();
            if (sortedCo.Count == 0)
            {
                DrawText(dc, "Nessun offset Curve Optimizer salvato.", 66, 372, 16, textMuted, FontWeights.Normal);
            }
            else
            {
                int cols = Math.Min(8, sortedCo.Count);
                double tileW = (1068.0 - (cols - 1) * 12) / Math.Max(1, cols);
                for (int i = 0; i < sortedCo.Count; i++)
                {
                    int row = i / 8;
                    int col = i % 8;
                    double x = 66 + col * (tileW + 12);
                    double y = 362 + row * 86;
                    var kv = sortedCo[i];
                    var pillBg = new SolidColorBrush(Color.FromRgb(22, 24, 29));
                    var coColor = kv.Value <= -20 ? accentGreen : (kv.Value < 0 ? accentCyan : textPrimary);
                    dc.DrawRoundedRectangle(pillBg, borderPen, new Rect(x, y, tileW, 74), 8, 8);
                    DrawText(dc, $"CORE {kv.Key}", x + 12, y + 10, 11, textMuted, FontWeights.Normal);
                    DrawText(dc, kv.Value > 0 ? $"+{kv.Value}" : kv.Value.ToString(), x + 12, y + 32, 22, coColor, FontWeights.SemiBold);
                }
            }

            // Footer
            DrawText(dc, $"SHA-256 Digest: {hash}   •   Generato il {data.IssuedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}", 42, 594, 13, textMuted, FontWeights.Normal);
            DrawText(dc, "RyzenTuner by Hypekagest © 2026 — Tutti i diritti riservati (Zero-WinRing0 / PawnIO)", 42, 622, 13, accentOrange, FontWeights.Normal);
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(outputPath))
        {
            encoder.Save(fs);
        }

        return hash;
    }

    private static void DrawMetricTile(
        DrawingContext dc,
        Brush cardBrush,
        Pen borderPen,
        double x, double y, double w, double h,
        string label, string value, string sub,
        Brush valueBrush, Brush primaryBrush, Brush mutedBrush)
    {
        dc.DrawRoundedRectangle(cardBrush, borderPen, new Rect(x, y, w, h), 12, 12);
        DrawText(dc, label, x + 18, y + 16, 11, mutedBrush, FontWeights.SemiBold);
        DrawText(dc, value, x + 18, y + 42, 24, valueBrush, FontWeights.SemiBold);
        DrawText(dc, sub, x + 18, y + 84, 12, mutedBrush, FontWeights.Normal);
    }

    private static void DrawText(DrawingContext dc, string text, double x, double y, double size, Brush brush, FontWeight weight)
    {
        var ft = new FormattedText(
            text ?? string.Empty,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            1.0);
        dc.DrawText(ft, new Point(x, y));
    }
}
