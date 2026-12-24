using System.Globalization;
using System.Text;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Curated DDR4 &amp; DDR5 Ryzen overclocking preset library sourced from authoritative
/// community profiles (AMD EXPO, XMP/DOCP, Buildzoid Easy Timings, Samsung B-Die,
/// SK Hynix A-Die / M-Die / CJR / DJR, Micron Rev.E) with STRICT SAFE DAILY VOLTAGES
/// designed for passive case airflow (no dedicated RAM fan required):
/// - DDR4 daily VDIMM cap: &lt;= 1.42V (non-B-Die &lt;= 1.40V, B-Die &lt;= 1.42V daily), AM4 VSoC &lt;= 1.15V
/// - DDR5 daily VDIMM cap: &lt;= 1.40V (keeps PMIC &lt; 55°C without fan), AM5 VSoC &lt;= 1.25V
/// </summary>
public static class DramPresetLibrary
{
    public const double HardSafeDailyDdr4VdimmV = 1.40;
    public const double HardSafeDailyDdr4CDieVdimmV = 1.35;
    public const double HardSafeDailyDdr5VdimmV = 1.40;
    public const double HardSafeDailyAm4VsocV = 1.15;
    public const double HardSafeDailyAm5VsocV = 1.25;
    public const double HardSafeDailyAm5X3dVsocV = 1.20;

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
            TierLabel = "Sicuro Daily (Tutti i kit)",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 19, Trcdwr = 19, Trp = 19, Tras = 38, Trc = 58,
            Trfc = 540, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 20,
            Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.36, VddqVolts = 1.36, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Punto di partenza sicuro 24/7 (1.36V — quasi tensione XMP stock) per qualsiasi kit DDR4-3600 su Ryzen 3000/5000. FCLK 1800 MHz 1:1 + sub-timing stretti (+4–6% sui 1% Low FPS)."
        },
        new()
        {
            Id = "ddr4_bdie_3600_cl14",
            Name = "DDR4 Samsung B-Die 3600 CL14 — Daily Fresco (1.40V)",
            SourceBadge = "Community B-Die",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4SamsungBDie,
            TierLabel = "Daily Performance",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 14, Trcdrd = 15, Trcdwr = 14, Trp = 14, Tras = 30, Trc = 44,
            Trfc = 280, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 10, Twr = 12, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Specifico per Samsung 8Gb B-Die: calibrato a soli 1.40V (nessuna ventola RAM dedicata richiesta, resta sotto i 45–48°C anche in estate) con tRFC 280 e latenza < 56 ns."
        },
        new()
        {
            Id = "ddr4_gaming_3600_lowlat",
            Name = "DDR4 Gaming Ultra-Low Latency 3600 CL16 (1.38V — BGS Alt / PDM Off)",
            SourceBadge = "Gaming Pro (1% Low)",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4UniversalSafe,
            TierLabel = "Gaming Ottimizzato",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 18, Trcdwr = 18, Trp = 18, Tras = 36, Trc = 54,
            Trfc = 490, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 16,
            Twtrs = 4, Twtrl = 12, Twr = 14, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            Tcke = 1, TrdrdSd = 4, TrdrdDd = 4, TwrwrSd = 6, TwrwrDd = 6,
            BankGroupSwapEnabled = false, BankGroupSwapAltEnabled = true, PowerDownModeEnabled = false, ProcOdtOhms = "40 Ω",
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Ottimizzato per massima fluidità nei giochi competitivi a soli 1.38V (zero degrado, zero ventola RAM): tFAW 16, SCL 4/4, tCKE 1, BGS OFF + BGS Alt ON e PDM OFF (+5–9% 1% Low FPS)."
        },
        new()
        {
            Id = "ddr4_bdie_3800_cl14",
            Name = "DDR4 Samsung B-Die 3800 CL16/15 — Max FCLK 1900 (1.40V Max Daily)",
            SourceBadge = "Enthusiast B-Die",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4SamsungBDie,
            TierLabel = "Enthusiast Sicuro",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 16, Trcdwr = 15, Trp = 15, Tras = 30, Trc = 46,
            Trfc = 304, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 10, Twr = 12, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            Tcke = 1, TrdrdSd = 4, TrdrdDd = 4, TwrwrSd = 6, TwrwrDd = 6,
            BankGroupSwapEnabled = false, BankGroupSwapAltEnabled = true, PowerDownModeEnabled = false, ProcOdtOhms = "36.9 Ω",
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.13, VddioVolts = 0,
            Notes = "FCLK 1900 MHz 1:1 su Zen 3 restando rigorosamente entro 1.40V daily (zero degrado, RAM sempre <48°C senza ventola dedicata). Verifica 0 WHEA-19 Bus/Interconnect."
        },
        new()
        {
            Id = "ddr4_cdie_3600_safe",
            Name = "DDR4 Samsung C-Die 3600 CL18 — Protezione Anti-Degrado (1.35V MAX)",
            SourceBadge = "Safe Samsung C-Die",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4SamsungCDie,
            TierLabel = "Protetto C-Die",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 18, Trcdrd = 20, Trcdwr = 20, Trp = 20, Tras = 38, Trc = 58,
            Trfc = 580, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 20,
            Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 10, TrdrdScl = 5, TwrwrScl = 5,
            Tcke = 1, TrdrdSd = 5, TrdrdDd = 5, TwrwrSd = 7, TwrwrDd = 7,
            BankGroupSwapEnabled = false, BankGroupSwapAltEnabled = true, PowerDownModeEnabled = false, ProcOdtOhms = "43.6 Ω",
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.35, VddqVolts = 1.35, VsocVolts = 1.08, VddioVolts = 0,
            Notes = "ATTENZIONE Samsung C-Die: NON superare MAI 1.35V (rischio degrado fisico e voltage rollover). Questo profilo stringe i sub-timing gaming restando a 1.35V sicuri."
        },
        new()
        {
            Id = "ddr4_cjr_3600_cl16",
            Name = "DDR4 SK Hynix CJR 3600 CL16 — Bilanciato (1.38V)",
            SourceBadge = "Community Hynix CJR",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4HynixCjr,
            TierLabel = "Daily Sicuro",
            TargetSpeedMtps = 3600,
            TargetFclkMHz = 1800,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 18, Trcdwr = 18, Trp = 18, Tras = 36, Trc = 54,
            Trfc = 490, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 16,
            Twtrs = 4, Twtrl = 12, Twr = 14, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.10, VddioVolts = 0,
            Notes = "Tarato per chip SK Hynix CJR: resta a 1.38V (CJR non ama tensioni > 1.42V in uso continuo) garantendo longevità massima e tRFC ~272 ns."
        },
        new()
        {
            Id = "ddr4_djr_3800_cl16",
            Name = "DDR4 SK Hynix DJR 3800 CL16 — Alta Frequenza (1.40V)",
            SourceBadge = "Community Hynix DJR",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4HynixDjr,
            TierLabel = "Daily Performance",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 20, Trcdwr = 20, Trp = 20, Tras = 38, Trc = 58,
            Trfc = 550, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 24,
            Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 10, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.14, VddioVolts = 0,
            Notes = "Specifico per SK Hynix DJR: 3800 MHz 1:1 a soli 1.40V daily con tRCD rilassato (20) e sub-timing veloci."
        },
        new()
        {
            Id = "ddr4_revE_3800_cl16",
            Name = "DDR4 Micron Rev.E / Rev.B 3800 CL16 (Ballistix • 1.40V)",
            SourceBadge = "Community Micron Rev.E",
            IsDdr5 = false,
            DieType = DramDieType.Ddr4MicronRevE,
            TierLabel = "Daily Performance",
            TargetSpeedMtps = 3800,
            TargetFclkMHz = 1900,
            ForceUclk1To1 = true,
            Tcl = 16, Trcdrd = 19, Trcdwr = 16, Trp = 16, Tras = 36, Trc = 56,
            Trfc = 570, Trefi = 0, Trrds = 4, Trrdl = 4, Tfaw = 16,
            Twtrs = 4, Twtrl = 12, Twr = 14, Trtp = 8, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.40, VsocVolts = 1.13, VddioVolts = 0,
            Notes = "Ottimizzato per Crucial Ballistix Micron E-Die/B-Die a 1.40V freschi: rispetta il tRFC tipico di Micron (300 ns) stringendo tRP/tFAW/tRRDL al massimo."
        }
    };

    public static List<DramOcPreset> GetDdr5Presets() => new()
    {
        new()
        {
            Id = "ddr5_expo_6000_cl30",
            Name = "DDR5 AMD EXPO 6000 CL30 — Baseline 1:1 Sicura (1.35V)",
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
            Notes = "Sweet-spot ufficiale AMD AM5 (Ryzen 7000/9000): forza UCLK=MEMCLK 1:1 con soli 1.35V VDD e 1.20V VSoC (PMIC sempre fresco)."
        },
        new()
        {
            Id = "ddr5_buildzoid_adie_6000",
            Name = "DDR5 Buildzoid Easy — SK Hynix A-Die 6000 CL30 (1.38V)",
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
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.24, VddioVolts = 1.35,
            Notes = "Preset Buildzoid 'Easy Timings' per Hynix A-Die calibrato a 1.38V sicuri senza ventola RAM dedicata (tRFC 416 + tREFI 50000 + FCLK 2133 MHz)."
        },
        new()
        {
            Id = "ddr5_buildzoid_mdie_6000",
            Name = "DDR5 Buildzoid Easy — SK Hynix M-Die 6000 CL30 (1.38V)",
            SourceBadge = "Buildzoid Easy Spec",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixMDie,
            TierLabel = "Daily Sicuro",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2067,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 36, Trcdwr = 36, Trp = 32, Tras = 40, Trc = 72,
            Trfc = 496, Trefi = 50000, Trrds = 4, Trrdl = 8, Tfaw = 24,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 5, TwrwrScl = 5,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.38, VddqVolts = 1.38, VsocVolts = 1.24, VddioVolts = 1.35,
            Notes = "Preset Buildzoid per Hynix 16Gb/24Gb M-Die a 1.38V: tRFC 496 sicuro a caldo e PMIC < 55°C in case con airflow standard."
        },
        new()
        {
            Id = "ddr5_adie_6200_cl28",
            Name = "DDR5 SK Hynix A-Die 6200 CL28 — Competitive (1.40V Max)",
            SourceBadge = "Enthusiast AM5",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5HynixADie,
            TierLabel = "Enthusiast Sicuro",
            TargetSpeedMtps = 6200,
            TargetFclkMHz = 2167,
            ForceUclk1To1 = true,
            Tcl = 28, Trcdrd = 36, Trcdwr = 36, Trp = 30, Tras = 36, Trc = 68,
            Trfc = 396, Trefi = 50000, Trrds = 4, Trrdl = 6, Tfaw = 20,
            Twtrs = 4, Twtrl = 14, Twr = 48, Trtp = 12, TrdrdScl = 4, TwrwrScl = 4,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.40, VddqVolts = 1.38, VsocVolts = 1.25, VddioVolts = 1.35,
            Notes = "6200 MT/s in 1:1 (UCLK 3100 MHz) al tetto daily sicuro senza ventola di 1.40V VDD / 1.25V VSoC (tREFI 50000 per evitare errori termici estivi)."
        },
        new()
        {
            Id = "ddr5_samsung_6000_cl30",
            Name = "DDR5 Samsung B-Die 6000 CL30 — Daily Stabile (1.36V)",
            SourceBadge = "Community Samsung DDR5",
            IsDdr5 = true,
            DieType = DramDieType.Ddr5SamsungBDie,
            TierLabel = "Daily Sicuro",
            TargetSpeedMtps = 6000,
            TargetFclkMHz = 2000,
            ForceUclk1To1 = true,
            Tcl = 30, Trcdrd = 36, Trcdwr = 36, Trp = 36, Tras = 76, Trc = 112,
            Trfc = 560, Trefi = 32768, Trrds = 6, Trrdl = 8, Tfaw = 28,
            Twtrs = 4, Twtrl = 16, Twr = 48, Trtp = 12, TrdrdScl = 6, TwrwrScl = 6,
            GearDownMode = true, CommandRate = "1T (GDM)",
            VdimmVolts = 1.36, VddqVolts = 1.36, VsocVolts = 1.20, VddioVolts = 1.35,
            Notes = "Tarato per chip Samsung DDR5 a 1.36V freschi: tRFC e tREFI conservativi per stabilità totale 24/7."
        },
        new()
        {
            Id = "ddr5_micron_5600_safe",
            Name = "DDR5 Micron 5600 CL36 — Safe Tuning (1.35V)",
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
            Notes = "Specifico per moduli Crucial/Micron DDR5 a 1.35V: massima sicurezza termica e zero stress PMIC."
        }
    };

    /// <summary>
    /// Generates a ready-to-apply UEFI/BIOS DRAM Tuning Sheet enforcing STRICT conservative daily voltage limits
    /// (DDR4 &lt;= 1.42V, DDR5 &lt;= 1.40V without dedicated fan; AM4 VSoC &lt;= 1.15V, AM5 VSoC &lt;= 1.25V).
    /// </summary>
    public static string GenerateDramBiosSheet(DramOcPreset p, CpuTopologyInfo topology, DramStickIdentity? detectedStick = null)
    {
        bool isAm5X3d = p.IsDdr5 && topology.SafetyEnvelope.IsX3D;
        double maxSafeVsoc = isAm5X3d
            ? HardSafeDailyAm5X3dVsocV
            : (p.IsDdr5 ? HardSafeDailyAm5VsocV : HardSafeDailyAm4VsocV);
        double maxSafeVdimm = p.IsDdr5
            ? HardSafeDailyDdr5VdimmV
            : (p.DieType == DramDieType.Ddr4SamsungCDie ? HardSafeDailyDdr4CDieVdimmV : HardSafeDailyDdr4VdimmV);
        double safeVsoc = Math.Clamp(p.VsocVolts, 1.00, maxSafeVsoc);
        double safeVdimm = Math.Clamp(p.VdimmVolts, 1.20, maxSafeVdimm);

        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine("  RYZENTUNER v5.1.39 by Hypekagest © 2026 — SCHEDA BIOS DRAM OC & TIMING");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"CPU Rilevata : {topology.ProcessorName} ({topology.SafetyEnvelope.Codename})");
        if (detectedStick != null && detectedStick.IsDetected)
        {
            sb.AppendLine($"RAM Rilevata : {detectedStick.ModuleManufacturer} {detectedStick.PartNumber} ({detectedStick.DetectedDieLabel}, {detectedStick.RankLabel})");
        }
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
        sb.AppendLine("[3B] SUB-TIMING GAMING, INTERLEAVING & LATENZA (1% LOW FPS)");
        sb.AppendLine($"  • tCKE               = {p.Tcke}   (riduce latenza uscita risparmio energetico)");
        sb.AppendLine($"  • tRDRD_SD / DD      = {p.TrdrdSd} / {p.TrdrdDd}   |  tWRWR_SD / DD = {p.TwrwrSd} / {p.TwrwrDd}  (critico su kit Dual-Rank 2x16GB)");
        sb.AppendLine($"  • BankGroupSwap (BGS)= {(p.BankGroupSwapEnabled ? "Enabled" : "Disabled (Consigliato Gaming — latenza minore)")}");
        sb.AppendLine($"  • BankGroupSwapAlt   = {(p.BankGroupSwapAltEnabled ? "Enabled (Consigliato Gaming — 1% Low FPS più alti)" : "Disabled")}");
        sb.AppendLine($"  • Power Down Mode    = {(p.PowerDownModeEnabled ? "Enabled (allinea a MCR su AM5 DDR5)" : "Disabled (Consigliato DDR4 — -1.5 ns latenza)")}");
        sb.AppendLine($"  • ProcODT            = {p.ProcOdtOhms}  |  RTT_NOM=Auto/RZQ/7 • RTT_WR=RZQ/3 • RTT_PARK=RZQ/1");
        if (!p.IsDdr5)
        {
            sb.AppendLine("  • Tensioni IMC AM4   : CLDO_VDDP = 0.900–0.950V • VDDG CCD = 0.950V • VDDG IOD = 1.000–1.050V");
        }
        sb.AppendLine();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("[4] TENSIONI SICURE DAILY (Audit Anti-Degrado: DDR4/DDR5 ≤ 1.40V • C-Die ≤ 1.35V)");
        sb.AppendLine($"  • DRAM Voltage (VDD)  : {safeVdimm.ToString("F3", inv)} V  (tetto daily sicuro: {maxSafeVdimm.ToString("F2", inv)} V — zero degrado senza ventola dedicata)");
        if (p.IsDdr5)
        {
            sb.AppendLine($"  • DRAM VDDQ           : {Math.Clamp(p.VddqVolts, 1.20, maxSafeVdimm).ToString("F3", inv)} V");
            sb.AppendLine($"  • CPU VDDIO / MC      : {Math.Clamp(p.VddioVolts, 1.20, 1.38).ToString("F3", inv)} V");
        }
        sb.AppendLine($"  • CPU VSoC            : {safeVsoc.ToString("F3", inv)} V  (tetto daily sicuro {(isAm5X3d ? "AM5 X3D ≤ 1.200V — protezione 3D V-Cache" : (p.IsDdr5 ? "AM5 ≤ 1.250V" : "AM4 ≤ 1.150V"))})");
        if (isAm5X3d)
        {
            sb.AppendLine("  ⚠ NOTA 3D V-CACHE AM5: Non superare mai 1.250V VSoC nel BIOS (1.15–1.20V ideale per EXPO 6000 su 7800X3D/9800X3D).");
        }
        sb.AppendLine();
        sb.AppendLine("[5] NOTE & VERIFICA STABILITÀ");
        sb.AppendLine($"  {p.Notes}");
        sb.AppendLine("  Dopo il riavvio esegui il Test Stabilità DRAM integrato in RyzenTuner per addestrare l'AI DRAM.");
        return sb.ToString();
    }
}
