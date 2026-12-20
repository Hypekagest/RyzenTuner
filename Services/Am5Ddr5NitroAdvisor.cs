using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class Am5Ddr5NitroAdvice
{
    public bool IsAm5Ddr5 { get; init; }
    public string RecommendedNitroPreset { get; init; } = "Auto (2 / 3 / 1)";
    public int RecommendedTrefi { get; init; } = 32768;
    public string McrPdmSafetyWarning { get; init; } = string.Empty;
    public string BiosQuickNotes { get; init; } = string.Empty;
}

/// <summary>
/// AM5 DDR5 Nitro Mode, Memory Context Restore (MCR) + Power Down Mode (PDM) Safety Advisor,
/// and Thermal-Aware tREFI Advisor for Ryzen 7000/8000G/9000 platforms (2025-2026 AGESA best practices).
/// </summary>
public static class Am5Ddr5NitroAdvisor
{
    public static Am5Ddr5NitroAdvice Evaluate(
        RyzenGeneration generation,
        DramDieType dieType,
        int targetSpeedMtps,
        bool fastBootMcrEnabled,
        bool powerDownEnabled,
        double estimatedRamTempC = 44.0)
    {
        bool isAm5 = generation >= RyzenGeneration.Zen4Raphael;
        if (!isAm5)
        {
            return new Am5Ddr5NitroAdvice
            {
                IsAm5Ddr5 = false,
                RecommendedNitroPreset = "N/A (AM4 DDR4)",
                RecommendedTrefi = 0,
                McrPdmSafetyWarning = "AM4 DDR4: MCR/PDM e DDR5 Nitro Mode sono specifici di AM5 (Ryzen 7000/9000).",
                BiosQuickNotes = "AM4 DDR4: mantieni FCLK = MCLK (1:1) fino a 1800-1900 MHz e Geardown Mode ON per stabilità 24/7."
            };
        }

        // DDR5 Nitro Mode (Rx / Tx / Control Line):
        // - 1/2/0: Aggressive (Hynix A-Die / M-Die <= 6200 MT/s) -> lowest gaming latency & best 1% lows
        // - 1/3/1: Balanced (Hynix 6400 MT/s or Samsung B-Die)
        // - 2/3/1: Safe Stock / High-speed 7200+ / Micron
        string nitroPreset = (dieType == DramDieType.Ddr5HynixADie || dieType == DramDieType.Ddr5HynixMDie)
            ? (targetSpeedMtps <= 6200 ? "1 / 2 / 0 (Aggressivo Gaming — min latenza)" : "1 / 3 / 1 (Bilanciato 6400+)")
            : "2 / 3 / 1 (Stabile Stock / Compatibilità)";

        // Thermal-aware tREFI: 65535 only if DIMMs stay cool (< 50°C), otherwise 32768 or Auto (11677)
        int safeTrefi = estimatedRamTempC < 48.0 && (dieType == DramDieType.Ddr5HynixADie || dieType == DramDieType.Ddr5HynixMDie)
            ? 65535
            : (estimatedRamTempC < 54.0 ? 32768 : 11677);

        // #1 AM5 BSOD pitfall: Memory Context Restore = Enabled WITH Power Down Mode = Disabled!
        string mcrWarning = fastBootMcrEnabled && !powerDownEnabled
            ? "⚠ PERICOLO BSOD AM5: Memory Context Restore (MCR) attivo con Power Down Mode (PDM) DISATTIVO causa schermate blu e mancati riavvii! Attiva SEMPRE PDM = Enabled insieme a MCR."
            : (fastBootMcrEnabled && powerDownEnabled
                ? "✓ Coppia AM5 sicura: MCR = Enabled + Power Down Mode = Enabled (avvio rapido <20s e zero BSOD)."
                : "ℹ Boot completo (MCR = Disabled): massima stabilità per tuning manuale estremo; attiva MCR + PDM insieme una volta stabile.");

        string notes = $"AM5 DDR5 Nitro: {nitroPreset} • tREFI consigliato: {safeTrefi} (con RAM <{(safeTrefi >= 65535 ? 48 : 54)}°C) • UCLK=MEMCLK 1:1 fino a 6000-6200 MT/s.";

        return new Am5Ddr5NitroAdvice
        {
            IsAm5Ddr5 = true,
            RecommendedNitroPreset = nitroPreset,
            RecommendedTrefi = safeTrefi,
            McrPdmSafetyWarning = mcrWarning,
            BiosQuickNotes = notes
        };
    }
}
