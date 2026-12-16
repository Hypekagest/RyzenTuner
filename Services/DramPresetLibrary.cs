using System.Text;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Curated DDR4 &amp; DDR5 Ryzen overclocking preset library sourced from authoritative
/// community profiles (AMD EXPO, XMP/DOCP, Buildzoid Easy Timings, Samsung B-Die,
/// SK Hynix A-Die / M-Die / CJR / DJR, Micron Rev.E) with strict safe daily voltage envelopes.
/// </summary>
public static class DramPresetLibrary
{
    public static List<DramOcPreset> GetPresetsForPlatform(bool isDdr5)
    {
        return isDdr5 ? GetDdr5Presets() : GetDdr4Presets();
    }

    public static List<DramOcPreset> GetAllPresets()
    {
        var all = new List<DramOcPreset>();
        all.AddRange(GetDdr4Presets());
        all.AddRange(GetDdr5Presets());
        return all;
    }

    public static List<DramOcPreset> GetDdr4Presets() => new()
    {
        new()
        {
            Id = "ddr4_xmp_3600_safe",
            Name = "DDR4 XMP/DOCP 3600 — Ottimizzazione Sub-Timing Sicura",
            SourceBadge = "XMP/DOCP + Safe Sub",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4UniversalSafe,
            TierLabel = "Sicuro (Tutti i kit)",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 19, Trcdwr = 19, Trp = 19, Tras = 38, Trc = 58,
            Trfc = 540, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 20,
            Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Ottimo punto di partenza universale per qualsiasi kit DDR4-3600 su Ryzen 3000/5000. Mantiene FCLK 1800 MHz 1:1 e stringe tFAW/tRRDS/tWR/SCL per +4–6% sui 1% Low FPS."
        },
        new()
        {
            Id = "ddr4_bdie_3600_cl14",
            Name = "DDR4 Samsung B-Die 3600 CL14 — Gaming Tight",
            SourceBadge = "Community B-Die",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4SamsungBDie,
            TierLabel = "Performance",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 14, Trcdrd = 14, Trcdwr = 14, Trp = 14, Tras = 28, Trc = 42,
            Trfc = 260, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 10, Twr = 12, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.45, VddqVolts = 1.45, VsocVolts = 1.125, VddioVolts = 0,
            Notes = "Specifico per Samsung B-Die (kit 3200 CL14 / 3600 CL14-15). tRFC ultra-basso (144 ns) e latenza < 55 ns su Zen 3. Richiede buon airflow sui banchi (< 50°C)."
        },
        new()
        {
            Id = "ddr4_bdie_3800_cl14",
            Name = "DDR4 Samsung B-Die 3800 CL14 — Max FCLK 1900",
            SourceBadge = "Enthusiast B-Die",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4SamsungBDie,
            TierLabel = "Enthusiast",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 14, Trcdrd = 15, Trcdwr = 14, Trp = 14, Tras = 28, Trc = 44,
            Trfc = 288, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 10, Twr = 12, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.48, VddqVolts = 1.48, VsocVolts = 1.15, VddioVolts = 0,
            Notes = "Massima banda e minima latenza su Zen 3 (FCLK 1900 MHz 1:1). Verifica l'assenza di WHEA-19 Bus/Interconnect (se compaiono, torna a 3733/1866 o 3600/1800)."
        },
        new()
        {
            Id = "ddr4_cjr_3600_cl16",
            Name = "DDR4 SK Hynix CJR 3600 CL16 — Bilanciato",
            SourceBadge = "Community Hynix CJR",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4HynixCjr,
            TierLabel = "Daily",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 18, Trcdwr = 18, Trp = 18, Tras = 36, Trc = 54,
            Trfc = 486, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 16,
            Twtrs = 4, Twtrl = 12, Twr = 14, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Ideale per kit Corsair/G.Skill/Kingston con chip SK Hynix CJR. Ottima resa quotidiana a 1.40V con tRFC ~270 ns."
        },
        new()
        {
            Id = "ddr4_djr_3800_cl16",
            Name = "DDR4 SK Hynix DJR 3800 CL16 — Alta Frequenza",
            SourceBadge = "Community Hynix DJR",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4HynixDjr,
            TierLabel = "Performance",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 20, Trcdwr = 20, Trp = 20, Tras = 38, Trc = 58,
            Trfc = 550, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 24,
            Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 10, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.43, VddqVolts = 1.43, VsocVolts = 1.15, VddioVolts = 0,
            Notes = "Tarato per Hynix DJR: tRCD più rilassato (20) per permettere 3800 MHz 1:1 stabili con sub-timing reattivi."
        },
        new()
        {
            Id = "ddr4_revE_3800_cl16",
            Name = "DDR4 Micron Rev.E / Rev.B 3800 CL16 (Ballistix)",
            SourceBadge = "Community Micron Rev.E",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4MicronRevE,
            TierLabel = "Performance",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 19, Trcdwr = 16, Trp = 16, Tras = 36, Trc = 56,
            Trfc = 570, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 12, Twr = 14, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.42, VddqVolts = 1.42, VsocVolts = 1.14, VddioVolts = 0,
            Notes = "Ottimizzato per Crucial Ballistix Micron E-Die/B-Die: rispetta il tRFC più alto tipico di Micron (300 ns) ma stringe tRP/tFAW/tRRDL al massimo."
        }
    };

    public static List<DramOcPreset> GetDdr5Presets() => new()
    {
        new()
        {
            Id = "ddr5_expo_6000_cl30",
            Name = "DDR5 AMD EXPO 6000 CL30 — Baseline 1:1 Sicura",
            SourceBadge = "AMD EXPO Official",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixMDie,
            TierLabel = "Sicuro (EXPO)",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2000,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 38, Trcdwr = 38, Trp = 38, Tras = 76, Trc = 114,
            Trfc = 560, Trefi = 32768, Trrds = 6, Trrdl = 8, Tfaw = 32,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 6, TwrwrScl = 6,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.35, VddqVolts = 1.35, VsocVolts = 1.20, VddioVolts = 1.35,
            Notes = "Sweet-spot ufficiale AMD AM5 (Ryzen 7000/9000): forza UCLK=MEMCLK 1:1 con VSoC conservativo (1.20V) e stabilità immediata."
        },
        new()
        {
            Id = "ddr5_buildzoid_adie_6000",
            Name = "DDR5 Buildzoid Easy — SK Hynix A-Die 6000 CL30 (1:1)",
            SourceBadge = "Buildzoid Easy Spec",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixADie,
            TierLabel = "Gaming Consigliato",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2133,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 36, Trcdwr = 36, Trp = 30, Tras = 40, Trc = 72,
            Trfc = 416, Trefi = 50000, Trrds = 4, Trrdl = 8, Tfaw = 20,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.25, VddioVolts = 1.35,
            Notes = "Celebre preset Buildzoid 'Easy Timings' per Hynix A-Die su AM5: tRFC 416 + tREFI 50000 + tFAW 20 + FCLK 2133 MHz. Offre il ~95% del massimo guadagno gaming con stabilità daily."
        },
        new()
        {
            Id = "ddr5_buildzoid_mdie_6000",
            Name = "DDR5 Buildzoid Easy — SK Hynix M-Die 6000 CL30 (1:1)",
            SourceBadge = "Buildzoid Easy Spec",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixMDie,
            TierLabel = "Daily",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2067,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 36, Trcdwr = 36, Trp = 32, Tras = 40, Trc = 72,
            Trfc = 496, Trefi = 50000, Trrds = 4, Trrdl = 8, Tfaw = 24,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 5, TwrwrScl = 5,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.25, VddioVolts = 1.35,
            Notes = "Preset Buildzoid adattato per Hynix 16Gb/24Gb M-Die: tRFC 496 sicuro (evita errori a caldo di M-Die) mantenendo tREFI 50000 e latenza ridottissima."
        },
        new()
        {
            Id = "ddr5_adie_6200_cl28",
            Name = "DDR5 SK Hynix A-Die 6200 CL28 — Competitive Tight (1:1)",
            SourceBadge = "Enthusiast AM5",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixADie,
            TierLabel = "Enthusiast",
            TargetSpeedMtps = 6200,
            TargetFclkMHz = 2167,
            ForceUclk1To1 = true,
            Tcl = 28, Trcdrd = 36, Trcdwr = 36, Trp = 30, Tras = 36, Trc = 68,
            Trfc = 384, Trefi = 65535, Trrds = 4, Trrdl = 6, Tfaw = 20,
            Twtrs = 4, Twtrl = 14, Twr = 48, Trtp = 12, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.43, VddqVolts = 1.40, VsocVolts = 1.27, VddioVolts = 1.38,
            Notes = "Configurazione top per Ryzen 7000/9000 con buon IMC: 6200 MT/s in 1:1 (UCLK 3100 MHz), CL28 e tREFI 65535. Richiede ventola/airflow sui moduli RAM."
        },
        new()
        {
            Id = "ddr5_samsung_6000_cl30",
            Name = "DDR5 Samsung B-Die 6000 CL30 — Daily Stabile",
            SourceBadge = "Community Samsung DDR5",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5SamsungBDie,
            TierLabel = "Daily",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2000,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 36, Trcdwr = 36, Trp = 36, Tras = 76, Trc = 112,
            Trfc = 560, Trefi = 32768, Trrds = 6, Trrdl = 8, Tfaw = 28,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 6, TwrwrScl = 6,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.22, VddioVolts = 1.35,
            Notes = "Tarato per chip Samsung DDR5 (spesso presenti in kit 5600/6000 CL36): tRFC e tREFI prudenti per massima stabilità."
        },
        new()
        {
            Id = "ddr5_micron_5600_safe",
            Name = "DDR5 Micron 5600 CL36 — Safe Tuning",
            SourceBadge = "Community Micron DDR5",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5MicronSafe,
            TierLabel = "Sicuro",
            TargetSpeedMtps = 5600,
            TargetFclkMHz = 2000,
            ForceUclk1To1 = true,
            Tcl = 36, Trcdrd = 38, Trcdwr = 38, Trp = 38, Tras = 76, Trc = 114,
            Trfc = 640, Trefi = 32768, Trrds = 6, Trrdl = 10, Tfaw = 32,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 6, TwrwrScl = 6,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.35, VddqVolts = 1.35, VsocVolts = 1.20, VddioVolts = 1.30,
            Notes = "Specifico per moduli Crucial/Micron DDR5 entry/mainstream: migliora la reattività rispetto al JEDEC senza superare limiti del die."
        }
    };

    /// <summary>
    /// Generates a ready-to-apply UEFI/BIOS DRAM Tuning Sheet enforcing strict AM4/AM5 safety voltage limits.
    /// </summary>
    public static string GenerateDramBiosSheet(DramOcPreset p, CpuTopologyInfo topology)
    {
        double maxSafeVsoc = p.IsDdr5 ? 1.30 : 1.18;
        double safeVsoc = Math.Clamp(p.VsocVolts, 1.00, maxSafeVsoc);
        double safeVdimm = Math.Clamp(p.VdimmVolts, 1.20, 1.50);

        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine("  RYZENTUNER v5.1.0 by Hypekagest © 2026 — SCHEDA BIOS DRAM OC & TIMING");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"CPU Rilevata : {topology.ProcessorName} ({topology.SafetyEnvelope.Codename})");
        sb.AppendLine($"Preset DRAM  : {p.Name} [{p.SourceBadge}]");
        sb.AppendLine($"Data         : {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine();
        sb.AppendLine("[1] FREQUENZE & SINCRONIZZAZIONE IMC (AMD Overclocking / Extreme Tweaker)");
        sb.AppendLine($"  • Memory Frequency : {(p.IsDdr5 ? "DDR5" : "DDR4")}-{p.TargetSpeedMtps} ({p.TargetSpeedMtps} {p.SpeedUnit}, MCLK = {p.TargetSpeedMtps / 2} MHz)");
        sb.AppendLine($"  • FCLK Frequency   : {p.TargetFclkMHz} MHz");
        sb.AppendLine($"  • UCLK DIV1 MODE   : {(p.ForceUclk1To1 ? "UCLK == MEMCLK (1:1 OBBLIGATORIO per gaming)" : "Auto")}");
        sb.AppendLine($"  • Gear Down Mode   : {(p.GearDownMode ? "Enabled (Consigliato)" : "Disabled")}");
        sb.AppendLine($"  • Command Rate     : {p.CommandRate}");
        sb.AppendLine();
        sb.AppendLine("[2] TIMING PRIMARI");
        sb.AppendLine($"  • tCL    = {p.Tcl}");
        sb.AppendLine($"  • tRCDRD = {p.Trcdrd}    |  tRCDWR = {p.Trcdwr}");
        sb.AppendLine($"  • tRP    = {p.Trp}");
        sb.AppendLine($"  • tRAS   = {p.Tras}");
        sb.AppendLine($"  • tRC    = {p.Trc}");
        sb.AppendLine();
        sb.AppendLine("[3] TIMING SECONDARI & REFRESH (Impatto massimo sui 1% Low FPS)");
        sb.AppendLine($"  • tRFC (tRFC1) = {p.Trfc}   (lascia tRFC2 / tRFCsb su Auto)");
        if (p.Trefi > 0) sb.AppendLine($"  • tREFI        = {p.Trefi}  (se le RAM scaldano >55°C abbassa a 32768)");
        sb.AppendLine($"  • tRRDS = {p.Trrds}   |  tRRDL = {p.Trrdl}   |  tFAW = {p.Tfaw}");
        sb.AppendLine($"  • tWTRS = {p.Twtrs}   |  tWTRL = {p.Twtrl}");
        sb.AppendLine($"  • tWR   = {p.Twr}   |  tRTP  = {p.Trtp}");
        sb.AppendLine($"  • tRDRDSCL = {p.TrdrdScl}  |  tWRWRSCL = {p.TwrwrScl}");
        sb.AppendLine();
        sb.AppendLine("[4] TENSIONI SICURE DAILY (Limiti RyzenSafetyEnvelope)");
        sb.AppendLine($"  • DRAM Voltage (VDD)  : {safeVdimm:F3} V  (tetto sicurezza: 1.500 V)");
        if (p.IsDdr5)
        {
            sb.AppendLine($"  • DRAM VDDQ           : {Math.Clamp(p.VddqVolts, 1.20, 1.45):F3} V");
            sb.AppendLine($"  • CPU VDDIO / MC      : {Math.Clamp(p.VddioVolts, 1.20, 1.40):F3} V");
        }
        sb.AppendLine($"  • CPU VSoC            : {safeVsoc:F3} V  (tetto sicurezza {(p.IsDdr5 ? "AM5 ≤ 1.300V" : "AM4 ≤ 1.180V")})");
        sb.AppendLine();
        sb.AppendLine("[5] NOTE & VERIFICA STABILITÀ");
        sb.AppendLine($"  {p.Notes}");
        sb.AppendLine("  Dopo il riavvio esegui il Test Stabilità DRAM integrato in RyzenTuner per addestrare l'AI DRAM.");
        return sb.ToString();
    }
}
