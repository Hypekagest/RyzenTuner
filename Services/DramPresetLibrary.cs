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

    /// <summary>
    /// P2-06: Single authoritative DRAM validation &amp; clamping rules shared across Editor, Catalog, Guide and ML!
    /// Consistently enforces Samsung C-Die (<= 1.35V), DDR4/DDR5 (<= 1.40V), AM4 VSoC (<= 1.15V), AM5 X3D VSoC (<= 1.20V)
    /// and AM5 non-X3D VSoC (<= 1.25V) plus physical timing invariants.
    /// </summary>
    public static DramOcPreset NormalizeAndClampPreset(DramOcPreset p, CpuTopologyInfo? topology = null)
    {
        bool isDdr5 = p.IsDdr5;
        bool isX3d = topology?.SafetyEnvelope.IsX3D == true;
        double maxVdimm = isDdr5
            ? HardSafeDailyDdr5VdimmV
            : (p.DieType == DramDieType.Ddr4SamsungCDie ? HardSafeDailyDdr4CDieVdimmV : HardSafeDailyDdr4VdimmV);
        double maxVsoc = isDdr5
            ? (isX3d ? HardSafeDailyAm5X3dVsocV : HardSafeDailyAm5VsocV)
            : HardSafeDailyAm4VsocV;

        double safeVdimm = Math.Round(Math.Clamp(p.VdimmVolts, 1.10, maxVdimm), 2);
        double safeVddq = Math.Round(Math.Clamp(p.VddqVolts > 0 ? p.VddqVolts : safeVdimm, 1.10, maxVdimm), 2);
        double safeVsoc = Math.Round(Math.Clamp(p.VsocVolts, 0.90, maxVsoc), 2);
        double safeVddio = isDdr5 ? Math.Round(Math.Clamp(p.VddioVolts > 0 ? p.VddioVolts : safeVdimm, 1.10, maxVdimm), 2) : 0.0;

        int safeTcl = Math.Clamp(p.Tcl, 10, 60);
        int safeRcdRd = Math.Clamp(p.Trcdrd, 10, 60);
        int safeRcdWr = Math.Clamp(p.Trcdwr > 0 ? p.Trcdwr : safeRcdRd, 10, 60);
        int safeRp = Math.Clamp(p.Trp, 10, 60);
        int safeRas = Math.Clamp(Math.Max(p.Tras, safeTcl + safeRcdRd), 20, 120);
        int safeRc = Math.Clamp(Math.Max(p.Trc, safeRas + safeRp), 30, 180);
        int safeRrds = Math.Clamp(p.Trrds > 0 ? p.Trrds : 4, 4, 16);
        int safeRrdl = Math.Clamp(p.Trrdl >= safeRrds ? p.Trrdl : safeRrds, 4, 24);
        int safeFaw = Math.Clamp(Math.Max(p.Tfaw, safeRrds * 4), 16, 64);

        return new DramOcPreset
        {
            Id = p.Id,
            Name = p.Name,
            SourceBadge = p.SourceBadge,
            IsDdr5 = isDdr5,
            DieType = p.DieType,
            TierLabel = p.TierLabel,
            TargetSpeedMtps = Math.Clamp(p.TargetSpeedMtps, isDdr5 ? 4800 : 2133, isDdr5 ? 6800 : 4200),
            TargetFclkMHz = Math.Clamp(p.TargetFclkMHz, 1000, isDdr5 ? 2200 : 2000),
            ForceUclk1To1 = p.ForceUclk1To1,
            GearDownMode = p.GearDownMode,
            CommandRate = p.CommandRate,
            Tcl = safeTcl,
            Trcdrd = safeRcdRd,
            Trcdwr = safeRcdWr,
            Trp = safeRp,
            Tras = safeRas,
            Trc = safeRc,
            Trfc = Math.Clamp(p.Trfc, 160, 1200),
            Trefi = Math.Clamp(p.Trefi, 0, 65535),
            Trrds = safeRrds,
            Trrdl = safeRrdl,
            Tfaw = safeFaw,
            Twtrs = p.Twtrs,
            Twtrl = p.Twtrl,
            Twr = p.Twr,
            Trtp = p.Trtp,
            TrdrdScl = p.TrdrdScl,
            TwrwrScl = p.TwrwrScl,
            Tcke = p.Tcke,
            TrdrdSd = p.TrdrdSd,
            TrdrdDd = p.TrdrdDd,
            TwrwrSd = p.TwrwrSd,
            TwrwrDd = p.TwrwrDd,
            BankGroupSwapEnabled = p.BankGroupSwapEnabled,
            BankGroupSwapAltEnabled = p.BankGroupSwapAltEnabled,
            PowerDownModeEnabled = p.PowerDownModeEnabled,
            ProcOdtOhms = p.ProcOdtOhms,
            KeepRiskySubtimingsAuto = p.KeepRiskySubtimingsAuto,
            KeepAuxVoltagesAuto = p.KeepAuxVoltagesAuto,
            VdimmVolts = safeVdimm,
            VddqVolts = safeVddq,
            VsocVolts = safeVsoc,
            VddioVolts = safeVddio,
            Notes = p.Notes
        };
    }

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

    /// <summary>
    /// Returns softcoded DDR4 presets loaded from Config\dram_presets_catalog.json (already strictly clamped
    /// to <= 1.40V daily / <= 1.35V C-Die / <= 1.15V AM4 VSoC), with a minimal safe fallback if JSON is absent.
    /// </summary>
    public static List<DramOcPreset> GetDdr4Presets()
    {
        var loaded = ConfigCatalogService.DramPresets.Ddr4Presets;
        if (loaded.Count > 0) return new List<DramOcPreset>(loaded);

        return new List<DramOcPreset>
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
                Tcl = 18, Trcdrd = 22, Trcdwr = 22, Trp = 22, Tras = 42, Trc = 64,
                Trfc = 576, Trefi = 0, Trrds = 4, Trrdl = 6, Tfaw = 20,
                Twtrs = 4, Twtrl = 12, Twr = 16, Trtp = 10, TrdrdScl = 5, TwrwrScl = 5,
                Tcke = 0, TrdrdSd = 5, TrdrdDd = 5, TwrwrSd = 7, TwrwrDd = 7,
                ProcOdtOhms = "Auto", KeepRiskySubtimingsAuto = true, KeepAuxVoltagesAuto = true,
                GearDownMode = true, CommandRate = "1T (GDM)",
                VdimmVolts = 1.35, VddqVolts = 1.35, VsocVolts = 1.10, VddioVolts = 0,
                Notes = "Fallback sicuro XMP 1.35V (Config\\dram_presets_catalog.json non trovato)."
            }
        };
    }

    /// <summary>
    /// Returns softcoded DDR5 presets loaded from Config\dram_presets_catalog.json (already strictly clamped
    /// to <= 1.40V daily / <= 1.25V AM5 VSoC), with a minimal safe fallback if JSON is absent.
    /// </summary>
    public static List<DramOcPreset> GetDdr5Presets()
    {
        var loaded = ConfigCatalogService.DramPresets.Ddr5Presets;
        if (loaded.Count > 0) return new List<DramOcPreset>(loaded);

        return new List<DramOcPreset>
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
                Notes = "Fallback sicuro EXPO 1.35V (Config\\dram_presets_catalog.json non trovato)."
            }
        };
    }

    private static readonly int[] FallbackStandardSpeedMtps =
    {
        2133, 2400, 2666, 2933, 3000, 3200, 3333, 3400, 3466, 3600, 3733, 3800, 4000,
        4800, 5200, 5600, 6000, 6200, 6400
    };

    private static int SnapStandardSpeedMtps(double effectiveMtps)
    {
        int rounded = (int)Math.Round(effectiveMtps);
        var speeds = ConfigCatalogService.DramPresets.StandardSpeedMtps;
        IEnumerable<int> table = speeds.Count > 0 ? speeds : FallbackStandardSpeedMtps;
        foreach (int std in table)
        {
            if (Math.Abs(rounded - std) <= 25) return std;
        }
        return (int)(Math.Round(effectiveMtps / 20.0) * 20);
    }

    private static int RoundUpEven(double val)
    {
        int n = (int)Math.Ceiling(val);
        return (n % 2 != 0) ? n + 1 : n;
    }

    private static (double safeNs, double balancedNs) GetSafeTrfcFloorNs(bool isDdr5, DramDieType die)
    {
        if (isDdr5)
        {
            return die switch
            {
                DramDieType.Ddr5HynixADie => (165.0, 150.0),
                DramDieType.Ddr5HynixMDie => (185.0, 170.0),
                _ => (230.0, 215.0)
            };
        }

        return die switch
        {
            DramDieType.Ddr4SamsungBDie => (210.0, 185.0),
            DramDieType.Ddr4HynixCjr or DramDieType.Ddr4HynixDjr => (295.0, 275.0),
            DramDieType.Ddr4MicronRevE => (320.0, 305.0),
            _ => (325.0, 310.0) // Samsung C-Die / Universal Unknown — guaranteed POST-safe
        };
    }

    /// <summary>
    /// Builds 2 POST-safe presets anchored directly to the user's LIVE running IMC timings &amp; physical topology
    /// (never guesses CL16 on a CL18 kit, scales tRFC in real nanoseconds from the live value, respects Dual-Rank/32GB/4-DIMM
    /// margins, and keeps ProcODT / Trfc2-4 / tCKE / SD-DD / VDDP-VDDG / PMIC VDD strictly on Auto by default).
    /// </summary>
    public static List<DramOcPreset> BuildLiveAnchoredPresets(
        MemoryTimingsSnapshot? live,
        DramStickIdentity? stick,
        CpuTopologyInfo topology)
    {
        var result = new List<DramOcPreset>();
        if (live == null || !live.IsLiveData || live.Tcl < 10 || live.EffectiveMtps < 1600)
        {
            return result;
        }

        bool isDdr5 = live.IsDdr5;
        int speedMtps = SnapStandardSpeedMtps(live.EffectiveMtps);
        double mclkMhz = speedMtps / 2.0;
        int fclkMHz = live.FclkMHz is > 500
            ? (Math.Abs(live.FclkMHz.Value - mclkMhz) <= 15 ? (int)Math.Round(mclkMhz) : (int)Math.Round(live.FclkMHz.Value))
            : (isDdr5 ? 2000 : (int)Math.Round(mclkMhz));

        DramDieType die = stick != null && stick.IsDetected && stick.DetectedDieType != DramDieType.AutoDetect
            ? stick.DetectedDieType
            : (isDdr5 ? DramDieType.Ddr5HynixMDie : DramDieType.Ddr4UniversalSafe);

        bool isHeavyTopology =
            (stick?.RankLabel?.Contains("Dual", StringComparison.OrdinalIgnoreCase) == true) ||
            (stick?.StickCount ?? 0) >= 4 ||
            (!isDdr5 && (live.TotalCapacityLabel.Contains("32", StringComparison.OrdinalIgnoreCase) ||
                         live.TotalCapacityLabel.Contains("64", StringComparison.OrdinalIgnoreCase)));

        // Anchor primary timings STRICTLY to the kit's live booted values!
        int tcl = live.Tcl;
        int trcdrd = live.Trcdrd >= 10 ? live.Trcdrd : tcl;
        int trcdwr = live.Trcdwr >= 8 ? live.Trcdwr : trcdrd;
        int trp = live.Trp >= 10 ? live.Trp : trcdrd;
        int tras = live.Tras >= 20 ? live.Tras : Math.Max(tcl + trcdrd, isDdr5 ? 60 : 36);
        int minTrc = trp + tras;
        int safeTrc = live.Trc >= minTrc ? Math.Clamp(Math.Min(live.Trc, minTrc + 2), minTrc, live.Trc) : minTrc + 2;
        int balTrc = live.Trc >= minTrc ? Math.Clamp(Math.Min(live.Trc, minTrc), minTrc, live.Trc) : minTrc;

        var (safeTrfcFloorNs, balTrfcFloorNs) = GetSafeTrfcFloorNs(isDdr5, die);
        int safeTrfcFloor = RoundUpEven(safeTrfcFloorNs * mclkMhz / 1000.0);
        int balTrfcFloor = RoundUpEven(balTrfcFloorNs * mclkMhz / 1000.0);

        int safeTrfc = live.Trfc > 100
            ? (live.Trfc <= safeTrfcFloor ? live.Trfc : Math.Max(safeTrfcFloor, RoundUpEven(live.Trfc * 0.92)))
            : safeTrfcFloor;
        int balTrfc = live.Trfc > 100
            ? (live.Trfc <= balTrfcFloor ? live.Trfc : Math.Max(balTrfcFloor, RoundUpEven(live.Trfc * 0.86)))
            : balTrfcFloor;

        bool gdm = live.GearDownMode;
        string cmdRate = string.IsNullOrWhiteSpace(live.CommandRate) ? (gdm ? "1T (GDM)" : "1T") : live.CommandRate;

        // Safe secondary timings (never loosen a timing that is already stably tighter in live IMC)
        int safeTrrds = isDdr5 ? 6 : 4;
        if (live.Trrds >= 4 && live.Trrds < safeTrrds) safeTrrds = live.Trrds;
        int safeTrrdl = isDdr5 ? 8 : 6;
        if (live.Trrdl >= 4 && live.Trrdl < safeTrrdl) safeTrrdl = live.Trrdl;
        int safeTfawTarget = isDdr5 ? 24 : (isHeavyTopology ? 20 : 16);
        int safeTfaw = Math.Max(safeTrrds * 4, live.Tfaw >= safeTrrds * 4 ? Math.Min(live.Tfaw, safeTfawTarget) : safeTfawTarget);

        int balTrrds = isDdr5 ? 4 : 4;
        int balTrrdl = isDdr5 ? 8 : (isHeavyTopology ? 6 : 5);
        int balTfawTarget = isDdr5 ? 20 : (isHeavyTopology && die == DramDieType.Ddr4UniversalSafe ? 20 : 16);
        int balTfaw = Math.Max(balTrrds * 4, live.Tfaw >= balTrrds * 4 ? Math.Min(live.Tfaw, balTfawTarget) : balTfawTarget);

        int safeScl = isDdr5 ? 6 : (isHeavyTopology || die == DramDieType.Ddr4SamsungCDie || die == DramDieType.Ddr4UniversalSafe ? 5 : 4);
        int balScl = isDdr5 ? 5 : 4;
        double safeVsoc = isDdr5 ? (topology.SafetyEnvelope.IsX3D ? 1.18 : 1.20) : 1.10;
        string topoTag = isHeavyTopology ? "32GB+/Dual-Rank o 4-DIMM (margini extra)" : "Single-Rank";

        result.Add(new DramOcPreset
        {
            Id = "live_kit_safe_subtimings",
            Name = $"⭐ Calcolato LIVE sul tuo Kit ({(isDdr5 ? "DDR5" : "DDR4")}-{speedMtps} CL{tcl}) — Sub-Timing Sicuri (Boot Garantito)",
            SourceBadge = "LIVE IMC Safe",
            IsDdr5 = isDdr5,
            DieType = die,
            TierLabel = "Sicuro LIVE (POST Garantito)",
            TargetSpeedMtps = speedMtps,
            TargetFclkMHz = fclkMHz,
            ForceUclk1To1 = true,
            Tcl = tcl,
            Trcdrd = trcdrd,
            Trcdwr = trcdwr,
            Trp = trp,
            Tras = tras,
            Trc = safeTrc,
            Trfc = safeTrfc,
            Trefi = isDdr5 ? (live.Trefi > 0 ? Math.Max(live.Trefi, 32768) : 32768) : 0,
            Trrds = safeTrrds,
            Trrdl = safeTrrdl,
            Tfaw = safeTfaw,
            Twtrs = 4,
            Twtrl = isDdr5 ? 16 : 12,
            Twr = isDdr5 ? 48 : 16,
            Trtp = isDdr5 ? 12 : (isHeavyTopology ? 10 : 8),
            TrdrdScl = safeScl,
            TwrwrScl = safeScl,
            Tcke = 0,
            TrdrdSd = 5,
            TrdrdDd = 5,
            TwrwrSd = 7,
            TwrwrDd = 7,
            BankGroupSwapEnabled = false,
            BankGroupSwapAltEnabled = true,
            PowerDownModeEnabled = isDdr5,
            ProcOdtOhms = "Auto",
            KeepRiskySubtimingsAuto = true,
            KeepAuxVoltagesAuto = true,
            GearDownMode = gdm,
            CommandRate = cmdRate,
            VdimmVolts = 1.35,
            VddqVolts = 1.35,
            VsocVolts = safeVsoc,
            VddioVolts = isDdr5 ? 1.35 : 0,
            Notes = $"Calcolato LIVE dai tuoi timing reali ({speedMtps} CL{tcl}-{trcdrd}-{trp}-{tras}, tRFC live {live.Trfc} → {safeTrfc} [{safeTrfc * 2000.0 / speedMtps:F0} ns] • {topoTag}). Mantiene primari e tensioni XMP invariati e lascia su Auto ProcODT, Trfc2/4, tCKE, SD/DD e VDDP/VDDG per boot garantito."
        });

        result.Add(new DramOcPreset
        {
            Id = "live_kit_balanced_gaming",
            Name = $"⚡ Calcolato LIVE sul tuo Kit ({(isDdr5 ? "DDR5" : "DDR4")}-{speedMtps} CL{tcl}) — Sub-Timing Bilanciati Gaming",
            SourceBadge = "LIVE IMC Gaming",
            IsDdr5 = isDdr5,
            DieType = die,
            TierLabel = "Bilanciato LIVE",
            TargetSpeedMtps = speedMtps,
            TargetFclkMHz = fclkMHz,
            ForceUclk1To1 = true,
            Tcl = tcl,
            Trcdrd = trcdrd,
            Trcdwr = trcdwr,
            Trp = trp,
            Tras = tras,
            Trc = balTrc,
            Trfc = balTrfc,
            Trefi = isDdr5 ? 40960 : 0,
            Trrds = balTrrds,
            Trrdl = balTrrdl,
            Tfaw = balTfaw,
            Twtrs = 4,
            Twtrl = isDdr5 ? 16 : 12,
            Twr = isDdr5 ? 48 : (isHeavyTopology ? 16 : 14),
            Trtp = isDdr5 ? 12 : 8,
            TrdrdScl = balScl,
            TwrwrScl = balScl,
            Tcke = 0,
            TrdrdSd = 5,
            TrdrdDd = 5,
            TwrwrSd = 7,
            TwrwrDd = 7,
            BankGroupSwapEnabled = false,
            BankGroupSwapAltEnabled = true,
            PowerDownModeEnabled = isDdr5,
            ProcOdtOhms = "Auto",
            KeepRiskySubtimingsAuto = true,
            KeepAuxVoltagesAuto = true,
            GearDownMode = gdm,
            CommandRate = cmdRate,
            VdimmVolts = 1.35,
            VddqVolts = 1.35,
            VsocVolts = safeVsoc,
            VddioVolts = isDdr5 ? 1.35 : 0,
            Notes = $"Step 2 dopo aver verificato il profilo Sicuro LIVE: mantiene i tuoi primari CL{tcl}-{trcdrd}-{trp}-{tras} e stringe tRC ({balTrc}), tFAW ({balTfaw}), SCL ({balScl}/{balScl}) e tRFC ({live.Trfc} → {balTrfc} [{balTrfc * 2000.0 / speedMtps:F0} ns]) lasciando su Auto tutti i parametri rischiosi per il POST."
        });

        return result;
    }

    /// <summary>
    /// Generates a ready-to-apply UEFI/BIOS DRAM Tuning Sheet enforcing STRICT conservative daily voltage limits
    /// (DDR4 &lt;= 1.40V, C-Die &lt;= 1.35V, DDR5 &lt;= 1.40V without dedicated fan; AM4 VSoC &lt;= 1.15V, AM5 VSoC &lt;= 1.25V).
    /// </summary>
    public static string GenerateDramBiosSheet(DramOcPreset p, CpuTopologyInfo topology, DramStickIdentity? detectedStick = null, MemoryTimingsSnapshot? live = null)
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
        bool hasLive = live != null && live.IsLiveData && live.Tcl >= 10;
        string LiveDelta(int liveVal, int targetVal) => (hasLive && liveVal > 0)
            ? (liveVal == targetVal ? $"  [Live: {liveVal} — invariato]" : $"  [Live: {liveVal} → {targetVal}]")
            : string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine($"  RYZENTUNER v{AutoUpdateService.GetCurrentAppVersion()} by Hypekagest © 2026 — SCHEDA BIOS DRAM OC & TIMING");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"CPU Rilevata : {topology.ProcessorName} ({topology.SafetyEnvelope.Codename})");
        if (detectedStick != null && detectedStick.IsDetected)
        {
            sb.AppendLine($"RAM Rilevata : {detectedStick.ModuleManufacturer} {detectedStick.PartNumber} ({detectedStick.DetectedDieLabel}, {detectedStick.RankLabel})");
        }
        if (hasLive)
        {
            sb.AppendLine($"Live IMC     : {live!.SpeedDisplay} • CL{live.Tcl}-{live.Trcdrd}-{live.Trp}-{live.Tras} • tRC {live.Trc} • tRFC {live.Trfc} ({live.TrfcNs:F0} ns)");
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
        sb.AppendLine($"  • tCL    = {p.Tcl}{LiveDelta(live?.Tcl ?? 0, p.Tcl)}");
        sb.AppendLine($"  • tRCDRD = {p.Trcdrd}{LiveDelta(live?.Trcdrd ?? 0, p.Trcdrd)}    |  tRCDWR = {p.Trcdwr}{LiveDelta(live?.Trcdwr ?? 0, p.Trcdwr)}");
        sb.AppendLine($"  • tRP    = {p.Trp}{LiveDelta(live?.Trp ?? 0, p.Trp)}");
        sb.AppendLine($"  • tRAS   = {p.Tras}{LiveDelta(live?.Tras ?? 0, p.Tras)}");
        sb.AppendLine($"  • tRC    = {p.Trc}{LiveDelta(live?.Trc ?? 0, p.Trc)}");
        sb.AppendLine();
        sb.AppendLine("[3] TIMING SECONDARI & REFRESH (Impatto massimo sui 1% Low FPS)");
        sb.AppendLine($"  • tRFC (tRFC1) = {p.Trfc} ({p.Trfc * 2000.0 / Math.Max(1600, p.TargetSpeedMtps):F0} ns){LiveDelta(live?.Trfc ?? 0, p.Trfc)}  (lascia tRFC2 / tRFC4 su Auto!)");
        if (p.Trefi > 0) sb.AppendLine($"  • tREFI        = {p.Trefi}  (se le RAM scaldano >55°C abbassa a 32768)");
        sb.AppendLine($"  • tRRDS = {p.Trrds}{LiveDelta(live?.Trrds ?? 0, p.Trrds)}   |  tRRDL = {p.Trrdl}{LiveDelta(live?.Trrdl ?? 0, p.Trrdl)}   |  tFAW = {p.Tfaw}{LiveDelta(live?.Tfaw ?? 0, p.Tfaw)}");
        sb.AppendLine($"  • tWTRS = {p.Twtrs}   |  tWTRL = {p.Twtrl}");
        sb.AppendLine($"  • tWR   = {p.Twr}   |  tRTP  = {p.Trtp}");
        sb.AppendLine($"  • tRDRDSCL = {p.TrdrdScl}  |  tWRWRSCL = {p.TwrwrScl}");
        sb.AppendLine();
        sb.AppendLine("[3B] SUB-TIMING AVANZATI & TERMINAZIONI (Sicurezza POST)");
        if (p.KeepRiskySubtimingsAuto)
        {
            sb.AppendLine("  • tCKE / tRDRD_SD-DD / tWRWR_SD-DD / ProcODT / RTT = AUTO (consigliato: evita errori di training AGESA su 32GB/Dual-Rank/4-DIMM)");
        }
        else
        {
            sb.AppendLine($"  • tCKE               = {(p.Tcke > 0 ? p.Tcke.ToString() : "Auto")}");
            sb.AppendLine($"  • tRDRD_SD / DD      = {p.TrdrdSd} / {p.TrdrdDd}   |  tWRWR_SD / DD = {p.TwrwrSd} / {p.TwrwrDd}");
            sb.AppendLine($"  • ProcODT            = {(string.IsNullOrWhiteSpace(p.ProcOdtOhms) ? "Auto" : p.ProcOdtOhms)}  |  RTT_NOM/WR/PARK = Auto");
        }
        sb.AppendLine($"  • BankGroupSwap (BGS)= {(p.BankGroupSwapEnabled ? "Enabled" : "Disabled (Consigliato Gaming — solo BIOS)")}");
        sb.AppendLine($"  • BankGroupSwapAlt   = {(p.BankGroupSwapAltEnabled ? "Enabled (Consigliato Gaming — solo BIOS)" : "Disabled")}");
        sb.AppendLine($"  • Power Down Mode    = {(p.PowerDownModeEnabled ? "Enabled (allinea a MCR su AM5 DDR5)" : "Disabled (Consigliato DDR4 — solo BIOS)")}");
        sb.AppendLine();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("[4] TENSIONI SICURE DAILY (Audit Anti-Degrado: DDR4/DDR5 ≤ 1.40V • C-Die ≤ 1.35V)");
        if (p.KeepAuxVoltagesAuto && !isAm5X3d)
        {
            sb.AppendLine("  • DRAM Voltage (VDD)  : Auto (usa XMP/EXPO del BIOS, tipicamente 1.35V — evita il bug 1.342V di Ryzen Master)");
            sb.AppendLine("  • VSoC / VTT / VDDP / VDDG : Auto (gestito in sicurezza dal BIOS AGESA)");
        }
        else
        {
            sb.AppendLine($"  • DRAM Voltage (VDD)  : {(p.KeepAuxVoltagesAuto ? "Auto (usa EXPO del BIOS)" : $"{safeVdimm.ToString("F3", inv)} V  (tetto daily sicuro: {maxSafeVdimm.ToString("F2", inv)} V — imposta dal BIOS UEFI se Ryzen Master limita PMIC VDD a 1.342V)")}");
            if (p.IsDdr5 && !p.KeepAuxVoltagesAuto)
            {
                sb.AppendLine($"  • DRAM VDDQ           : {Math.Clamp(p.VddqVolts, 1.20, maxSafeVdimm).ToString("F3", inv)} V");
                sb.AppendLine($"  • CPU VDDIO / MC      : {Math.Clamp(p.VddioVolts, 1.20, 1.38).ToString("F3", inv)} V");
            }
            sb.AppendLine($"  • CPU VSoC            : {safeVsoc.ToString("F3", inv)} V  (tetto daily sicuro {(isAm5X3d ? "AM5 X3D ≤ 1.200V — protezione 3D V-Cache" : (p.IsDdr5 ? "AM5 ≤ 1.250V" : "AM4 ≤ 1.150V"))})");
            sb.AppendLine("  • VTT / CLDO VDDP / VDDG : Auto (non forzare manualmente salvo instabilità FCLK)");
        }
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

    public sealed class RyzenMasterDramEntry
    {
        public string Section { get; init; } = string.Empty;
        public string RyzenMasterName { get; init; } = string.Empty;
        public string LiveValue { get; init; } = "-";
        public string ValueDisplay { get; init; } = string.Empty;
        public string CopyValue { get; init; } = string.Empty;
        public string Note { get; init; } = string.Empty;
        public bool IsAuto => string.IsNullOrWhiteSpace(CopyValue) ||
                              CopyValue.Equals("Auto", StringComparison.OrdinalIgnoreCase);
        public bool IsCopyable => !IsAuto;
        public bool IsChangedFromLive => !IsAuto &&
                                         !string.IsNullOrWhiteSpace(LiveValue) &&
                                         LiveValue != "-" &&
                                         !LiveValue.Equals(CopyValue, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds the exact 1:1 field-by-field mapping matching AMD Ryzen Master (RAM -> Advanced Mode)
    /// in the exact section and row order shown by Ryzen Master.
    /// Keeps POST-critical parameters (ProcODT, Trfc2/4, TCke, SD/DD/SC, RTT, VTT, CLDO VDDP/VDDG)
    /// strictly on Auto by default so AGESA memory training never fails!
    /// </summary>
    public static List<RyzenMasterDramEntry> BuildRyzenMasterEntries(DramOcPreset p, CpuTopologyInfo topology, MemoryTimingsSnapshot? live = null)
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
        var inv = CultureInfo.InvariantCulture;
        bool hasLive = live != null && live.IsLiveData && live.Tcl >= 10;
        string LiveInt(int v) => (hasLive && v > 0) ? v.ToString(inv) : "-";

        string cmd2t = (p.CommandRate ?? "1T").Contains("2T", StringComparison.OrdinalIgnoreCase) ? "2T" : "1T";
        bool keepRiskyAuto = p.KeepRiskySubtimingsAuto;
        bool keepVoltAuto = p.KeepAuxVoltagesAuto;
        string procOdtVal = (keepRiskyAuto || string.IsNullOrWhiteSpace(p.ProcOdtOhms) || p.ProcOdtOhms.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            ? "Auto"
            : p.ProcOdtOhms;

        return new List<RyzenMasterDramEntry>
        {
            // 1. Clock Control (exact Ryzen Master names)
            new() { Section = "Clock Control", RyzenMasterName = "Coupled Mode", LiveValue = hasLive ? (live!.SyncRatioLabel.Contains("1:1") ? "ON" : "Auto") : "-", ValueDisplay = p.ForceUclk1To1 ? "ON" : "OFF", CopyValue = p.ForceUclk1To1 ? "ON" : "OFF", Note = "Sincronia 1:1 (UCLK = MEMCLK)" },
            new() { Section = "Clock Control", RyzenMasterName = "Memory Clock", LiveValue = hasLive ? SnapStandardSpeedMtps(live!.EffectiveMtps).ToString(inv) : "-", ValueDisplay = $"{p.TargetSpeedMtps} MT/s", CopyValue = p.TargetSpeedMtps.ToString(inv), Note = $"MCLK = {p.TargetSpeedMtps / 2} MHz" },
            new() { Section = "Clock Control", RyzenMasterName = "Fabric Clock", LiveValue = (hasLive && live!.FclkMHz is > 500) ? Math.Round(live.FclkMHz.Value).ToString(inv) : "-", ValueDisplay = p.ForceUclk1To1 ? "Auto" : $"{p.TargetFclkMHz} MHz", CopyValue = p.ForceUclk1To1 ? "Auto" : p.TargetFclkMHz.ToString(inv), Note = p.ForceUclk1To1 ? "Con Coupled Mode ON si allinea da solo" : $"FCLK target {p.TargetFclkMHz} MHz" },

            // 2. Voltage (exact Ryzen Master names — Auto by default to avoid RM 1.342V PMIC VDD cap & training issues)
            new()
            {
                Section = "Voltage",
                RyzenMasterName = "PMIC VDD",
                LiveValue = "XMP/BIOS",
                ValueDisplay = keepVoltAuto ? "Auto" : $"{safeVdimm.ToString("F2", inv)} V",
                CopyValue = keepVoltAuto ? "Auto" : safeVdimm.ToString("F2", inv),
                Note = keepVoltAuto
                    ? "Lascia Auto (usa XMP del BIOS — evita bug 1.342V di Ryzen Master)"
                    : $"⚠ Se Ryzen Master blocca a 1.342V, lascia Auto e imposta {safeVdimm.ToString("F2", inv)}V dal BIOS UEFI!"
            },
            new() { Section = "Voltage", RyzenMasterName = "MEM VTT", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (AGESA imposta automaticamente VDD/2)" },
            new()
            {
                Section = "Voltage",
                RyzenMasterName = "VDDCR SOC",
                LiveValue = "Auto",
                ValueDisplay = keepVoltAuto ? "Auto" : $"{safeVsoc.ToString("F2", inv)} V",
                CopyValue = keepVoltAuto ? "Auto" : safeVsoc.ToString("F2", inv),
                Note = keepVoltAuto ? "Lascia Auto per FCLK stock" : (isAm5X3d ? "Max 1.20V (X3D)" : (p.IsDdr5 ? "Max 1.25V (AM5)" : "Max 1.15V (AM4)"))
            },
            new() { Section = "Voltage", RyzenMasterName = "CLDO VDDP", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (forzarlo può impedire il POST)" },
            new() { Section = "Voltage", RyzenMasterName = "CLDO VDDG CCD", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (gestito da AGESA)" },
            new() { Section = "Voltage", RyzenMasterName = "CLDO VDDG IOD", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (gestito da AGESA)" },

            // 3. DRAM Timing Configuration (EXACT row-by-row order in AMD Ryzen Master!)
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Tcl", LiveValue = LiveInt(live?.Tcl ?? 0), ValueDisplay = p.Tcl.ToString(inv), CopyValue = p.Tcl.ToString(inv), Note = hasLive && live!.Tcl == p.Tcl ? "Invariato rispetto al tuo XMP (boot sicuro)" : "CAS Latency (primario)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trp", LiveValue = LiveInt(live?.Trp ?? 0), ValueDisplay = p.Trp.ToString(inv), CopyValue = p.Trp.ToString(inv), Note = hasLive && live!.Trp == p.Trp ? "Invariato rispetto al tuo XMP" : "RAS Precharge" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Tras", LiveValue = LiveInt(live?.Tras ?? 0), ValueDisplay = p.Tras.ToString(inv), CopyValue = p.Tras.ToString(inv), Note = hasLive && live!.Tras == p.Tras ? "Invariato rispetto al tuo XMP" : "RAS Active Time" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trc", LiveValue = LiveInt(live?.Trc ?? 0), ValueDisplay = p.Trc.ToString(inv), CopyValue = p.Trc.ToString(inv), Note = $"Row Cycle (≥ tRP+tRAS = {p.Trp + p.Tras})" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trcdrd", LiveValue = LiveInt(live?.Trcdrd ?? 0), ValueDisplay = p.Trcdrd.ToString(inv), CopyValue = p.Trcdrd.ToString(inv), Note = hasLive && live!.Trcdrd == p.Trcdrd ? "Invariato rispetto al tuo XMP" : "RAS to CAS Read" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trcdwr", LiveValue = LiveInt(live?.Trcdwr ?? 0), ValueDisplay = p.Trcdwr.ToString(inv), CopyValue = p.Trcdwr.ToString(inv), Note = hasLive && live!.Trcdwr == p.Trcdwr ? "Invariato rispetto al tuo XMP" : "RAS to CAS Write" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Tcwl", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (AGESA allinea a Tcl)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trfc", LiveValue = LiveInt(live?.Trfc ?? 0), ValueDisplay = p.Trfc.ToString(inv), CopyValue = p.Trfc.ToString(inv), Note = $"Refresh Cycle ({p.Trfc * 2000.0 / Math.Max(1600, p.TargetSpeedMtps):F0} ns — alto impatto 1% Low)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trfc2", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (evita errori training AGESA)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trfc4", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (evita errori training AGESA)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Tfaw", LiveValue = LiveInt(live?.Tfaw ?? 0), ValueDisplay = p.Tfaw.ToString(inv), CopyValue = p.Tfaw.ToString(inv), Note = $"Four Activate Window (≥ 4×TrrdS = {p.Trrds * 4})" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrrdS", LiveValue = LiveInt(live?.Trrds ?? 0), ValueDisplay = p.Trrds.ToString(inv), CopyValue = p.Trrds.ToString(inv), Note = "Activate-to-Activate Short" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrrdL", LiveValue = LiveInt(live?.Trrdl ?? 0), ValueDisplay = p.Trrdl.ToString(inv), CopyValue = p.Trrdl.ToString(inv), Note = "Activate-to-Activate Long" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Twr", LiveValue = "-", ValueDisplay = p.Twr.ToString(inv), CopyValue = p.Twr.ToString(inv), Note = "Write Recovery Time" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwtrS", LiveValue = "-", ValueDisplay = p.Twtrs.ToString(inv), CopyValue = p.Twtrs.ToString(inv), Note = "Write-to-Read Short" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwtrL", LiveValue = "-", ValueDisplay = p.Twtrl.ToString(inv), CopyValue = p.Twtrl.ToString(inv), Note = "Write-to-Read Long" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TCke", LiveValue = "Auto", ValueDisplay = (keepRiskyAuto || p.Tcke <= 0) ? "Auto" : p.Tcke.ToString(inv), CopyValue = (keepRiskyAuto || p.Tcke <= 0) ? "Auto" : p.Tcke.ToString(inv), Note = (keepRiskyAuto || p.Tcke <= 0) ? "Lascia Auto (PDM non controllabile da Ryzen Master)" : "Solo con PDM Disabled nel BIOS" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trtp", LiveValue = "-", ValueDisplay = p.Trtp.ToString(inv), CopyValue = p.Trtp.ToString(inv), Note = "Read-to-Precharge" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrdrdSc", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (boot sicuro)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrdrdScL", LiveValue = "-", ValueDisplay = p.TrdrdScl.ToString(inv), CopyValue = p.TrdrdScl.ToString(inv), Note = "Banda Read (4–5 sicuro)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrdrdSd", LiveValue = "Auto", ValueDisplay = keepRiskyAuto ? "Auto" : p.TrdrdSd.ToString(inv), CopyValue = keepRiskyAuto ? "Auto" : p.TrdrdSd.ToString(inv), Note = keepRiskyAuto ? "Lascia Auto (sicuro per 32GB Dual-Rank/4-DIMM)" : "Dual-Rank Read Same DIMM" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trcpage", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TrdrdDd", LiveValue = "Auto", ValueDisplay = keepRiskyAuto ? "Auto" : p.TrdrdDd.ToString(inv), CopyValue = keepRiskyAuto ? "Auto" : p.TrdrdDd.ToString(inv), Note = keepRiskyAuto ? "Lascia Auto (sicuro per 4 banchi)" : "Read Diff DIMM" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwrwrSc", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto (boot sicuro)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwrwrScL", LiveValue = "-", ValueDisplay = p.TwrwrScl.ToString(inv), CopyValue = p.TwrwrScl.ToString(inv), Note = "Banda Write (4–5 sicuro)" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwrwrSd", LiveValue = "Auto", ValueDisplay = keepRiskyAuto ? "Auto" : p.TwrwrSd.ToString(inv), CopyValue = keepRiskyAuto ? "Auto" : p.TwrwrSd.ToString(inv), Note = keepRiskyAuto ? "Lascia Auto (sicuro per 32GB Dual-Rank/4-DIMM)" : "Dual-Rank Write Same DIMM" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "TwrwrDd", LiveValue = "Auto", ValueDisplay = keepRiskyAuto ? "Auto" : p.TwrwrDd.ToString(inv), CopyValue = keepRiskyAuto ? "Auto" : p.TwrwrDd.ToString(inv), Note = keepRiskyAuto ? "Lascia Auto (sicuro per 4 banchi)" : "Write Diff DIMM" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Trdwr", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" },
            new() { Section = "DRAM Timing Configuration", RyzenMasterName = "Twrrd", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" },

            // 4. DRAM Controller Configuration
            new() { Section = "DRAM Controller Configuration", RyzenMasterName = "Cmd2t", LiveValue = hasLive ? (live!.CommandRate ?? "1T") : "-", ValueDisplay = cmd2t, CopyValue = cmd2t, Note = "Command Rate (1T con GDM ON)" },
            new() { Section = "DRAM Controller Configuration", RyzenMasterName = "GearDownEn", LiveValue = hasLive ? (live!.GearDownMode ? "Enabled" : "Disabled") : "-", ValueDisplay = p.GearDownMode ? "Enabled" : "Disabled", CopyValue = p.GearDownMode ? "Enabled" : "Disabled", Note = "Enabled consigliato per stabilità 1T" },
            new() { Section = "DRAM Controller Configuration", RyzenMasterName = "CPU On-Die Termination", LiveValue = "Auto", ValueDisplay = procOdtVal, CopyValue = procOdtVal, Note = procOdtVal == "Auto" ? "Lascia Auto! (forzare Ohm errati blocca il POST)" : "Impostato manualmente dall'utente" },

            // 5. Data Bus Configuration User Controls
            new() { Section = "Data Bus Configuration User Controls", RyzenMasterName = "RttNom", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" },
            new() { Section = "Data Bus Configuration User Controls", RyzenMasterName = "RttWr", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" },
            new() { Section = "Data Bus Configuration User Controls", RyzenMasterName = "RttPark", LiveValue = "Auto", ValueDisplay = "Auto", CopyValue = "Auto", Note = "Lascia Auto" }
        };
    }

    /// <summary>
    /// Generates a 1:1 copyable sheet with the EXACT section titles and parameter names of AMD Ryzen Master (RAM -> Advanced Mode).
    /// </summary>
    public static string GenerateRyzenMasterSheet(DramOcPreset p, CpuTopologyInfo topology, DramStickIdentity? detectedStick = null, MemoryTimingsSnapshot? live = null)
    {
        var entries = BuildRyzenMasterEntries(p, topology, live);
        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine($"  RYZENTUNER v{AutoUpdateService.GetCurrentAppVersion()} — SCHEDA 1:1 PER AMD RYZEN MASTER (RAM -> Advanced)");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"CPU    : {topology.ProcessorName} ({topology.SafetyEnvelope.Codename})");
        if (detectedStick != null && detectedStick.IsDetected)
        {
            sb.AppendLine($"RAM    : {detectedStick.ModuleManufacturer} {detectedStick.PartNumber} ({detectedStick.DetectedDieLabel}, {detectedStick.RankLabel})");
        }
        if (live != null && live.IsLiveData && live.Tcl >= 10)
        {
            sb.AppendLine($"LIVE   : {live.SpeedDisplay} • CL{live.Tcl}-{live.Trcdrd}-{live.Trp}-{live.Tras} • tRC {live.Trc} • tRFC {live.Trfc} ({live.TrfcNs:F0} ns)");
        }
        sb.AppendLine($"Preset : {p.Name}");
        sb.AppendLine("GUIDA  : In AMD Ryzen Master vai su Tuning -> RAM -> Advanced Mode.");
        sb.AppendLine("         Inserisci SOLO i campi con un valore numerico e LASCIA SU AUTO tutti gli altri!");

        string currentSection = string.Empty;
        foreach (var e in entries)
        {
            if (!e.Section.Equals(currentSection, StringComparison.Ordinal))
            {
                currentSection = e.Section;
                sb.AppendLine();
                sb.AppendLine($"[ {currentSection} ]");
            }
            string liveTag = (!string.IsNullOrWhiteSpace(e.LiveValue) && e.LiveValue != "-" && e.LiveValue != "Auto")
                ? $" [Live: {e.LiveValue}]"
                : string.Empty;
            sb.AppendLine($"  • {e.RyzenMasterName,-25} = {e.ValueDisplay,-14}{liveTag,-16} ({e.Note})");
        }

        sb.AppendLine();
        sb.AppendLine("[ Solo BIOS UEFI (opzionali, non presenti in Ryzen Master) ]");
        sb.AppendLine($"  • BankGroupSwap (BGS)       = {(p.BankGroupSwapEnabled ? "Enabled" : "Disabled (Consigliato Gaming)")}");
        sb.AppendLine($"  • BankGroupSwapAlt          = {(p.BankGroupSwapAltEnabled ? "Enabled (Consigliato Gaming)" : "Disabled")}");
        sb.AppendLine($"  • Power Down Mode (PDM)     = {(p.PowerDownModeEnabled ? "Enabled" : "Disabled (DDR4 -1.5ns)")}");
        if (p.Trefi > 0) sb.AppendLine($"  • tREFI                     = {p.Trefi}");
        return sb.ToString();
    }
}
