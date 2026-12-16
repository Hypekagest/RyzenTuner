using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// ZenTimings-style RAM & Infinity Fabric (FCLK:UCLK:MCLK) bottleneck analyzer.
/// Correctly normalizes DDR4 (MHz) vs DDR5 (MT/s) so BaseDramTimings.Frequency
/// (which ZenStates-Core already reports as effective DDR speed on some IMC builds)
/// is NEVER double-multiplied (e.g. DDR4-3600 stays 3600 MHz / MCLK 1800 MHz, never 7200!).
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
        // Authoritative platform DDR type: AM4 Zen 2/3 is always DDR4; AM5 Zen 4/5 is DDR5.
        bool isDdr5 = generation switch
        {
            RyzenGeneration.Zen2Matisse or RyzenGeneration.Zen3Vermeer => false,
            RyzenGeneration.Zen4Raphael or RyzenGeneration.Zen5GraniteRidge => true,
            _ => memoryType.Contains("DDR5", StringComparison.OrdinalIgnoreCase)
        };
        string resolvedMemType = isDdr5 ? "DDR5" : "DDR4";
        string speedUnit = isDdr5 ? "MT/s" : "MHz";

        // Normalize real physical MCLK vs effective DDR speed (avoid 2x double-counting!).
        // ZenStates-Core BaseDramTimings.Frequency frequently reports effective speed (e.g. 3600 for DDR4-3600),
        // while PM Table MCLK reports real clock (1800 MHz).
        double physicalMclk = 0;
        if (mclkMHz.HasValue && mclkMHz.Value >= 400)
        {
            // Sanity: on DDR4 physical MCLK <= 2550 MHz; if mclkMHz was already effective (>2550 on DDR4), halve it
            physicalMclk = (!isDdr5 && mclkMHz.Value > 2550) ? mclkMHz.Value / 2.0 : mclkMHz.Value;
        }
        else if (dramFreqMHz >= 400)
        {
            if (!isDdr5)
            {
                // DDR4 real MCLK is 1066..2300 MHz; values > 2350 are already effective DDR4 MHz (e.g. 2666, 3200, 3600, 4000)
                physicalMclk = dramFreqMHz > 2350 ? dramFreqMHz / 2.0 : dramFreqMHz;
            }
            else
            {
                // DDR5 real MCLK is 2000..4200 MHz; values >= 4400 are already effective DDR5 MT/s (e.g. 4800, 6000, 6400)
                physicalMclk = dramFreqMHz >= 4400 ? dramFreqMHz / 2.0 : dramFreqMHz;
            }
        }

        // Cross-check if dramFreqMHz is known alongside mclkMHz (prefer physical MCLK)
        if (physicalMclk > 0 && dramFreqMHz >= 400)
        {
            double candidateMclk = (!isDdr5 && dramFreqMHz > 2350) || (isDdr5 && dramFreqMHz >= 4400)
                ? dramFreqMHz / 2.0
                : dramFreqMHz;
            if (Math.Abs(candidateMclk - physicalMclk) <= 40)
            {
                physicalMclk = candidateMclk;
            }
        }

        double effectiveSpeed = physicalMclk > 100 ? physicalMclk * 2.0 : 0;
        double? normalizedMclk = physicalMclk > 100 ? physicalMclk : mclkMHz;

        // First-word CAS latency in nanoseconds: (tCL * 2000) / effectiveSpeed
        double casNs = (tcl > 0 && effectiveSpeed > 800) ? (tcl * 2000.0 / effectiveSpeed) : 0;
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
        if (fclkMHz.HasValue && uclkMHz.HasValue && normalizedMclk.HasValue && normalizedMclk.Value > 400)
        {
            bool uclkSync = Math.Abs(uclkMHz.Value - normalizedMclk.Value) <= 30;
            bool fclkSync = Math.Abs(fclkMHz.Value - normalizedMclk.Value) <= 30;

            if (!isDdr5)
            {
                if (uclkSync && fclkSync)
                {
                    syncLabel = $"1:1:1 SYNC ({fclkMHz:F0}:{uclkMHz:F0}:{normalizedMclk:F0} MHz)";
                }
                else
                {
                    syncLabel = $"DESYNC ({fclkMHz:F0}:{uclkMHz:F0}:{normalizedMclk:F0} MHz)";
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
                    syncLabel = $"UCLK=MCLK/2 2:1 ({uclkMHz:F0}:{normalizedMclk:F0} | FCLK {fclkMHz:F0})";
                    desyncPenalty = effectiveSpeed < 7200; // On Zen 4/5 DDR5, 2:1 hurts gaming below 7200 MT/s
                    if (desyncPenalty && estLatencyNs > 0) estLatencyNs = Math.Round(estLatencyNs + 7.0, 1);
                }
            }
        }
        else if (fclkMHz.HasValue)
        {
            syncLabel = $"FCLK {fclkMHz:F0} MHz";
        }

        // Grade gaming bottleneck & generate accurate DDR4 or DDR5 BIOS advice
        string grade;
        string colorHex;
        string advice;

        if (!isLive && physicalMclk <= 400)
        {
            grade = "In attesa lettura IMC";
            colorHex = "#98A2B3";
            advice = "Clicca 'Leggi IMC' con PawnIO attivo per leggere timing primari/secondari e rapporto FCLK:UCLK:MCLK direttamente dal controller di memoria.";
        }
        else if (desyncPenalty)
        {
            grade = "COLLO DI BOTTIGLIA (Desync -5/-10% FPS)";
            colorHex = "#E05D66";
            advice = isDdr5
                ? $"DDR5 con UCLK in modalità 2:1 sotto i 7200 MT/s ({effectiveSpeed:F0} MT/s): nel BIOS imposta UCLK DIV1 MODE = UCLK==MEMCLK (sweet-spot Ryzen AM5: DDR5-6000 CL30 con FCLK 2000–2133 MHz) per recuperare +5–8% sui 1% Low FPS."
                : $"DDR4 non in sincrono 1:1:1 ({syncLabel}): imposta nel BIOS FCLK = {normalizedMclk:F0} MHz e UCLK = MEMCLK (sweet-spot Zen 2/3: DDR4 3200–3600 MHz con FCLK 1600–1800 MHz) per tagliare ~9 ns di latenza e recuperare fino al +10% di FPS.";
        }
        else if (effectiveSpeed > 0 && ((isDdr5 && effectiveSpeed < 5200) || (!isDdr5 && effectiveSpeed < 3000)))
        {
            grade = isDdr5 ? "JEDEC / EXPO SPENTO (-6/-12% FPS)" : "JEDEC / XMP SPENTO (-6/-12% FPS)";
            colorHex = "#E5A93C";
            advice = isDdr5
                ? $"RAM DDR5 rilevata a {effectiveSpeed:F0} MT/s (velocità base JEDEC). Attiva AMD EXPO nel BIOS (sweet-spot AM5: 6000 MT/s CL30) per un boost immediato nei giochi CPU-bound."
                : $"RAM DDR4 rilevata a {effectiveSpeed:F0} MHz (probabile XMP/DOCP disattivo). Attiva XMP/DOCP nel BIOS (sweet-spot AM4: 3200–3600 MHz CL16 in 1:1) per eliminare micro-stutter.";
        }
        else if (trfcNs > 310 || (tfaw > 0 && trrds > 0 && tfaw > trrds * 6))
        {
            grade = "Buona (Sub-timing migliorabili)";
            colorHex = "#56C2D6";
            advice = $"Frequenza e sync ottimi ({resolvedMemType} {effectiveSpeed:F0} {speedUnit} CL{tcl}), ma sub-timing conservativi (tRFC {trfc} / {trfcNs:F0} ns, tFAW {tfaw}). Stringere tRFC e tFAW=4×tRRDS nel BIOS migliora i 1% Low FPS del 3–5%.";
        }
        else
        {
            grade = "Ottimale per Gaming";
            colorHex = "#43C481";
            advice = $"Controller di memoria ben configurato ({resolvedMemType} {effectiveSpeed:F0} {speedUnit} CL{tcl}, {syncLabel}, latenza stimata ~{estLatencyNs:F1} ns). Nessun collo di bottiglia IMC rilevato.";
        }

        return new MemoryTimingsSnapshot
        {
            IsLiveData = isLive,
            MemoryType = resolvedMemType,
            TotalCapacityLabel = totalCapacity,
            IsExpoActive = isExpoActive,
            IsDdr5 = isDdr5,
            DramFreqMHz = physicalMclk,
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
            MclkMHz = normalizedMclk,
            SyncRatioLabel = syncLabel,
            EstimatedLatencyNs = estLatencyNs,
            GamingBottleneckGrade = grade,
            GamingBottleneckColorHex = colorHex,
            TuningAdvice = advice
        };
    }
}
