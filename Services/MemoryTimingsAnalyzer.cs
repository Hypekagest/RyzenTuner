using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// ZenTimings-style RAM & Infinity Fabric (FCLK:UCLK:MCLK) bottleneck analyzer.
/// Evaluates primary/secondary timings, 1:1 vs 2:1 IMC sync ratio, EXPO/XMP status,
/// and estimates first-word latency + real gaming FPS impact.
/// </summary>
public static class MemoryTimingsAnalyzer
{
    public static MemoryTimingsSnapshot Analyze(
        bool isLive,
        string memoryType,
        string totalCapacity,
        bool? isExpoActive,
        double dramFreqMHz,
        int tcl,
        int trcdrd,
        int trcdwr,
        int trp,
        int tras,
        int trc,
        int trfc,
        double trfcNs,
        int trrds,
        int trrdl,
        int tfaw,
        int trefi,
        bool gdm,
        string cmdRate,
        double? fclkMHz,
        double? uclkMHz,
        double? mclkMHz,
        RyzenGeneration generation)
    {
        bool isDdr5 = memoryType.Contains("DDR5", StringComparison.OrdinalIgnoreCase) ||
                      generation >= RyzenGeneration.Zen4Raphael;

        double effMclk = mclkMHz ?? (dramFreqMHz > 400 ? dramFreqMHz : 0);
        double effFreq = dramFreqMHz > 400 ? dramFreqMHz : effMclk;
        double mtps = effFreq * 2.0;

        // First-word CAS latency in nanoseconds: (tCL * 2000) / MTps
        double casNs = (tcl > 0 && mtps > 800) ? (tcl * 2000.0 / mtps) : 0;
        double estLatencyNs = 0;
        if (casNs > 0)
        {
            double basePlatformOverhead = isDdr5 ? 52.0 : 48.0;
            double trfcPenalty = trfcNs > 250 ? Math.Min(6.0, (trfcNs - 250) * 0.02) : 0;
            estLatencyNs = Math.Round(basePlatformOverhead + casNs + trfcPenalty, 1);
        }

        // Evaluate FCLK:UCLK:MCLK sync ratio
        string syncLabel = "N/D";
        bool desyncPenalty = false;
        if (fclkMHz.HasValue && uclkMHz.HasValue && mclkMHz.HasValue && mclkMHz.Value > 400)
        {
            bool uclkSync = Math.Abs(uclkMHz.Value - mclkMHz.Value) <= 30;
            bool fclkSync = Math.Abs(fclkMHz.Value - mclkMHz.Value) <= 30;

            if (!isDdr5)
            {
                if (uclkSync && fclkSync)
                {
                    syncLabel = $"1:1:1 SYNC ({fclkMHz:F0}:{uclkMHz:F0}:{mclkMHz:F0} MHz)";
                }
                else
                {
                    syncLabel = $"DESYNC ({fclkMHz:F0}:{uclkMHz:F0}:{mclkMHz:F0} MHz)";
                    desyncPenalty = true;
                    estLatencyNs = estLatencyNs > 0 ? Math.Round(estLatencyNs + 9.5, 1) : 0;
                }
            }
            else
            {
                if (uclkSync)
                {
                    syncLabel = $"UCLK=MCLK 1:1 ({uclkMHz:F0} MHz | FCLK {fclkMHz:F0})";
                }
                else
                {
                    syncLabel = $"UCLK=MCLK/2 2:1 ({uclkMHz:F0}:{mclkMHz:F0} | FCLK {fclkMHz:F0})";
                    desyncPenalty = mtps < 7200; // On Zen 4/5, 2:1 hurts gaming below 7200 MT/s
                    if (desyncPenalty && estLatencyNs > 0) estLatencyNs = Math.Round(estLatencyNs + 7.0, 1);
                }
            }
        }
        else if (fclkMHz.HasValue)
        {
            syncLabel = $"FCLK {fclkMHz:F0} MHz";
        }

        // Grade gaming bottleneck & generate actionable BIOS advice
        string grade;
        string colorHex;
        string advice;

        if (!isLive && effFreq <= 400)
        {
            grade = "In attesa lettura IMC";
            colorHex = "#98A2B3";
            advice = "Clicca 'Aggiorna RAM & IMC' con PawnIO attivo per leggere timing primari/secondari e rapporto FCLK:UCLK:MCLK direttamente dal controller di memoria.";
        }
        else if (desyncPenalty)
        {
            grade = "COLLO DI BOTTIGLIA (Desync -5/-10% FPS)";
            colorHex = "#E05D66";
            advice = isDdr5
                ? $"UCLK in modalità 2:1 sotto i 7200 MT/s ({mtps:F0} MT/s): nel BIOS imposta UCLK DIV1 MODE = UCLK==MEMCLK (target ideale DDR5-6000 CL30 con FCLK 2000–2133 MHz) per recuperare +5–8% sui 1% Low FPS."
                : $"FCLK/UCLK non è in 1:1 con MCLK ({syncLabel}): imposta nel BIOS FCLK = {mclkMHz:F0} MHz (es. DDR4-3600 con FCLK 1800 MHz) per tagliare ~9 ns di latenza e recuperare fino al +10% di FPS.";
        }
        else if (mtps > 0 && ((isDdr5 && mtps < 5200) || (!isDdr5 && mtps < 3000)))
        {
            grade = "JEDEC / EXPO SPENTO (-6/-12% FPS)";
            colorHex = "#E5A93C";
            advice = isDdr5
                ? $"RAM rilevata a {mtps:F0} MT/s (velocità base JEDEC). Attiva AMD EXPO / XMP nel BIOS (target sweet-spot Ryzen: 6000 MT/s CL30) per un boost immediato nei giochi CPU-bound."
                : $"RAM rilevata a {mtps:F0} MT/s (probabile XMP/DOCP disattivo). Attiva XMP/DOCP nel BIOS (sweet-spot Zen 2/3: 3200–3600 MT/s CL16 1:1) per eliminare micro-stutter.";
        }
        else if (trfcNs > 310 || (tfaw > 0 && trrds > 0 && tfaw > trrds * 6))
        {
            grade = "Buona (Sub-timing migliorabili)";
            colorHex = "#56C2D6";
            advice = $"Frequenza e sync ottimi ({mtps:F0} MT/s CL{tcl}), ma sub-timing conservativi (tRFC {trfc} / {trfcNs:F0} ns, tFAW {tfaw}). Stringere tRFC e tFAW=4×tRRDS nel BIOS migliora i 1% Low FPS del 3–5%.";
        }
        else
        {
            grade = "Ottimale per Gaming";
            colorHex = "#43C481";
            advice = $"Controller di memoria ben configurato ({memoryType} {mtps:F0} MT/s CL{tcl}, {syncLabel}, latenza stimata ~{estLatencyNs:F1} ns). Nessun collo di bottiglia IMC rilevato.";
        }

        return new MemoryTimingsSnapshot
        {
            IsLiveData = isLive,
            MemoryType = string.IsNullOrWhiteSpace(memoryType) ? (isDdr5 ? "DDR5" : "DDR4") : memoryType,
            TotalCapacityLabel = totalCapacity,
            IsExpoActive = isExpoActive,
            DramFreqMHz = effFreq,
            Tcl = tcl,
            Trcdrd = trcdrd,
            Trcdwr = trcdwr,
            Trp = trp,
            Tras = tras,
            Trc = trc,
            Trfc = trfc,
            TrfcNs = trfcNs,
            Trrds = trrds,
            Trrdl = trrdl,
            Tfaw = tfaw,
            Trefi = trefi,
            GearDownMode = gdm,
            CommandRate = cmdRate,
            FclkMHz = fclkMHz,
            UclkMHz = uclkMHz,
            MclkMHz = mclkMHz ?? (effFreq > 400 ? effFreq : null),
            SyncRatioLabel = syncLabel,
            EstimatedLatencyNs = estLatencyNs,
            GamingBottleneckGrade = grade,
            GamingBottleneckColorHex = colorHex,
            TuningAdvice = advice
        };
    }
}
