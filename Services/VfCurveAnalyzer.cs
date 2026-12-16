using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Builds a live Stock vs Tuned Voltage-Frequency (V/F) curve and highlights the
/// Ryzen Clock Stretching / Vdroop Red Zone for interactive visual inspection (Feature #9).
/// </summary>
public static class VfCurveAnalyzer
{
    public static List<VfCurvePoint> BuildCurve(
        RyzenSafetyEnvelope env,
        int avgCoOffset,
        int targetFreqMHz,
        double measuredVdroopMv,
        double currentClockStretchPct)
    {
        var points = new List<VfCurvePoint>();
        int minFreq = Math.Max(2600, env.MinManualFreqMHz - 400);
        int maxFreq = Math.Min(env.HardMaxManualFreqMHz + 200, Math.Max(targetFreqMHz + 250, env.DefaultAllCoreFreqMHz + 300));
        int step = Math.Max(150, (maxFreq - minFreq) / 10);

        // Approximate Ryzen V/F exponential curve from minFreq (~0.85V) to maxFreq (~1.35V stock)
        double coShiftVolts = avgCoOffset * 0.004; // ~4 mV per CO count
        double vdroopVolts = Math.Max(0, measuredVdroopMv) / 1000.0;

        for (int f = minFreq; f <= maxFreq; f += step)
        {
            double norm = Math.Clamp((double)(f - minFreq) / Math.Max(1, maxFreq - minFreq), 0.0, 1.0);
            double stockV = Math.Round(0.84 + 0.16 * norm + 0.36 * norm * norm, 3);
            double tunedV = Math.Round(Math.Clamp(stockV + coShiftVolts - (vdroopVolts * 0.35 * norm), 0.72, env.HardMaxVoltageV + 0.05), 3);

            // Detect where voltage under load falls below minimum stable silicon V/F knee
            double minStableKneeV = 0.80 + 0.14 * norm + 0.31 * norm * norm;
            double deficitMv = (minStableKneeV - tunedV) * 1000.0;
            bool isStretch = deficitMv > 28.0 || (norm > 0.78 && currentClockStretchPct >= 5.0);

            double stretchRatio = isStretch
                ? Math.Clamp(Math.Max(currentClockStretchPct / 100.0, (deficitMv - 20.0) / 350.0), 0.03, 0.18)
                : 0.0;
            double effFreq = Math.Round(f * (1.0 - stretchRatio), 0);

            points.Add(new VfCurvePoint
            {
                FrequencyMHz = f,
                StockVoltageV = stockV,
                TunedVoltageV = tunedV,
                EffectiveFreqMHz = effFreq,
                IsClockStretchZone = isStretch
            });
        }

        return points;
    }
}
