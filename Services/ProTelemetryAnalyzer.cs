using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class ProTelemetrySnapshot
{
    // Real SVI2 Vdroop & VRM Load-Line Impedance
    public double CurrentVdroopMv { get; init; }
    public double PeakVdroopMv { get; init; }
    public double? VrmImpedanceMilliohm { get; init; }
    public string VdroopDisplay { get; init; } = "0 mV";
    public string VdroopSubText { get; init; } = "In attesa SMU";
    public string VdroopColorHex { get; init; } = "#98A2B3";
    public string LlcGradeLabel { get; init; } = "N/D";

    // Clock Stretching Index
    public double ClockStretchPercent { get; init; }
    public double PeakClockStretchPercent { get; init; }
    public double ClockStretchDeltaMHz { get; init; }
    public string ClockStretchDisplay { get; init; } = "0.0%";
    public string ClockStretchSubText { get; init; } = "Efficienza 100%";
    public string ClockStretchColorHex { get; init; } = "#43C481";

    // Real-Time Hardware Limiter
    public string ActiveLimiterLabel { get; init; } = "LIBERO (OK)";
    public string ActiveLimiterSubText { get; init; } = "Nessun collo di bottiglia";
    public string ActiveLimiterColorHex { get; init; } = "#43C481";

    // VSoC & Infinity Fabric (FCLK / UCLK / MCLK) + AM5/X3D Live VSoC Guard
    public string VsocFabricDisplay { get; init; } = "N/D";
    public string VsocFabricSubText { get; init; } = "Richiede SMU Live";
    public string VsocColorHex { get; init; } = "#56C2D6";
    public bool IsVsocDanger { get; init; }
    public string VsocGuardMessage { get; init; } = string.Empty;

    // Thermal Headroom & Session Peaks
    public double? ThermalHeadroomC { get; init; }
    public double? PeakTempC { get; init; }
    public string ThermalHeadroomDisplay { get; init; } = "N/D";
    public string ThermalHeadroomSubText { get; init; } = "Picco: -";
    public string ThermalHeadroomColorHex { get; init; } = "#43C481";

    // Efficiency (MHz/W) & Vcore Min/Max
    public double EfficiencyMhzPerWatt { get; init; }
    public double? VcoreMinV { get; init; }
    public double? VcoreMaxV { get; init; }
    public string EfficiencyDisplay { get; init; } = "-";
    public string EfficiencySubText { get; init; } = "Vcore Min/Max: -";
}

/// <summary>
/// Real-time Pro Overclocking Telemetry Analyzer.
/// Computes hardware SVI2 Vdroop (VID - Vcore in mV), VRM Load-Line Impedance (mOhm) & LLC Grade,
/// Ryzen Clock Stretching %, live bottleneck limiter (PPT/TDC/EDC/Thermal/Stretch/Vdroop),
/// VSoC + Infinity Fabric (FCLK/UCLK/MCLK 1:1 sync), Thermal Headroom, and MHz/W efficiency.
/// </summary>
public sealed class ProTelemetryAnalyzer
{
    private double? _idleVcoreBaselineV;
    private double _smoothedVdroopMv;
    private double _peakVdroopMv;
    private double _peakClockStretchPct;
    private double? _peakTempC;
    private double? _vcoreMinV;
    private double? _vcoreMaxV;
    private double _sessionPeakClockMHz;

    public void ResetSessionPeaks()
    {
        _smoothedVdroopMv = 0;
        _peakVdroopMv = 0;
        _peakClockStretchPct = 0;
        _peakTempC = null;
        _vcoreMinV = null;
        _vcoreMaxV = null;
        _sessionPeakClockMHz = 0;
    }

    public ProTelemetrySnapshot Analyze(
        LiveHardwareSensors sensors,
        double avgClockMHz,
        double peakClockMHz,
        double avgLoadPct,
        int activePptLimitW,
        int activeTdcLimitA,
        int activeEdcLimitA,
        int safeThermalLimitC,
        int targetManualFreqMHz,
        double targetManualVoltV,
        OperatingMode activeMode,
        RyzenSafetyEnvelope safety,
        bool smuLiveReady = false,
        double? activeCoreClockMHz = null,
        double? activeEffectiveClockMHz = null)
    {
        if (peakClockMHz > _sessionPeakClockMHz) _sessionPeakClockMHz = peakClockMHz;

        // 1. Track real SVI2 Vcore Min/Max and Idle Baseline (ignore fallback requested VID)
        if (sensors.VcoreIsActual && sensors.VcoreVolts.HasValue && sensors.VcoreVolts.Value > 0.5)
        {
            double vc = sensors.VcoreVolts.Value;
            _vcoreMinV = _vcoreMinV.HasValue ? Math.Min(_vcoreMinV.Value, vc) : vc;
            _vcoreMaxV = _vcoreMaxV.HasValue ? Math.Max(_vcoreMaxV.Value, vc) : vc;

            if (avgLoadPct < 22.0)
            {
                _idleVcoreBaselineV = _idleVcoreBaselineV.HasValue
                    ? (_idleVcoreBaselineV.Value * 0.85 + vc * 0.15)
                    : vc;
            }
        }

        // 2. Real SVI2 Vdroop (mV) + VRM Load-Line Impedance (mOhm) + LLC Classification
        // Real VRM Vdroop only occurs under meaningful sustained load! In PBO2+CO idle/light gaming,
        // (RequestedVID - SVI2_Vcore) includes Curve Optimizer offset & C-state power saving, NOT VRM droop.
        var telCfg = ConfigCatalogService.AdvisorTelemetry.ProTelemetry;
        double vdroopMv = 0;
        bool hasVdroopSensor = false;
        string vdroopSource = "SVI2";
        bool underVrmLoad = activeMode == OperatingMode.ManualAllCoreOc
            ? avgLoadPct >= telCfg.VdroopManualMinLoadPct
            : (avgLoadPct >= telCfg.VdroopPboMinLoadPct || (sensors.PackagePowerWatts.HasValue && sensors.PackagePowerWatts.Value >= telCfg.VdroopPboMinPowerW) || (sensors.TdcAmps.HasValue && sensors.TdcAmps.Value >= telCfg.VdroopPboMinTdcA));

        if (sensors.VcoreIsActual && sensors.VcoreVolts.HasValue && sensors.VcoreVolts.Value > 0.5)
        {
            hasVdroopSensor = true;
            double rawDroop = 0;
            if (activeMode == OperatingMode.ManualAllCoreOc && targetManualVoltV > 0.8)
            {
                rawDroop = Math.Max(0, (targetManualVoltV - sensors.VcoreVolts.Value) * 1000.0);
                vdroopSource = "Target-Vcore";
            }
            else if (underVrmLoad && sensors.RequestedVidVolts.HasValue && sensors.RequestedVidVolts.Value > 0.6)
            {
                rawDroop = Math.Max(0, (sensors.RequestedVidVolts.Value - sensors.VcoreVolts.Value) * 1000.0);
                vdroopSource = "VID-Vcore";
            }
            else if (underVrmLoad && _idleVcoreBaselineV.HasValue)
            {
                rawDroop = Math.Max(0, (_idleVcoreBaselineV.Value - sensors.VcoreVolts.Value) * 1000.0);
                vdroopSource = "Idle-Load";
            }
            else
            {
                vdroopSource = "Carico leggero";
            }

            // Light EMA smoothing suppresses single-tick async VID/SVI2 sampling spikes
            _smoothedVdroopMv = underVrmLoad
                ? (_smoothedVdroopMv > 0.1 ? (_smoothedVdroopMv * 0.55 + rawDroop * 0.45) : rawDroop)
                : rawDroop;
            vdroopMv = Math.Round(_smoothedVdroopMv, 1);
        }

        if (underVrmLoad && vdroopMv > _peakVdroopMv) _peakVdroopMv = vdroopMv;

        double? vrmImpedanceMohm = null;
        if (hasVdroopSensor && underVrmLoad && vdroopMv >= 1.0 && sensors.TdcAmps.HasValue && sensors.TdcAmps.Value >= 15.0)
        {
            vrmImpedanceMohm = Math.Round(vdroopMv / sensors.TdcAmps.Value, 2);
        }

        string llcGrade = !hasVdroopSensor ? (smuLiveReady ? "Sensore SVI2 N/D" : "Richiede PawnIO")
            : _peakVdroopMv <= telCfg.VdroopAggressiveMv ? "LLC Aggressivo"
            : _peakVdroopMv <= telCfg.VdroopOptimalMv ? "LLC Ottimale"
            : _peakVdroopMv <= telCfg.VdroopModerateMv ? "Moderato (Alza LLC)"
            : "Vdroop Elevato";

        string vdroopColor = !hasVdroopSensor ? "#98A2B3"
            : (!underVrmLoad || vdroopMv <= telCfg.VdroopOptimalMv) ? "#43C481"
            : vdroopMv <= telCfg.VdroopModerateMv ? "#E5A93C"
            : "#E05D66";

        bool en = LocalizationService.IsEnglishGlobal;
        string impText = vrmImpedanceMohm.HasValue ? $" • {vrmImpedanceMohm.Value:F2} mΩ" : "";
        string vdroopDisplay = hasVdroopSensor ? $"-{vdroopMv:F0} mV" : "N/D";
        string vdroopSub = hasVdroopSensor
            ? (en ? $"Peak: -{_peakVdroopMv:F0} mV • {llcGrade}{impText} ({vdroopSource})" : $"Picco: -{_peakVdroopMv:F0} mV • {llcGrade}{impText} ({vdroopSource})")
            : (smuLiveReady
                ? (en ? "SMU active — waiting for SVI2" : "SMU attivo — in attesa lettura SVI2")
                : (en ? "Enable PawnIO for SVI2 Vdroop" : "Attiva PawnIO per Vdroop SVI2"));

        // 3. True Ryzen Clock Stretching Index (%)
        // NEVER compare all-core average against 1T peak in PBO2 gaming (idle/light cores naturally run lower!).
        // Measure true stretching ONLY from:
        // (a) Real hardware Core Clock vs Effective Clock on heavily loaded cores (>= 75% load), OR
        // (b) Manual All-Core OC target vs measured average clock under heavy all-core load (>= 85% load).
        double stretchPct = 0;
        double stretchMHz = 0;

        if (activeCoreClockMHz.HasValue && activeEffectiveClockMHz.HasValue &&
            activeCoreClockMHz.Value > 2000 && activeEffectiveClockMHz.Value > 500 &&
            activeEffectiveClockMHz.Value < activeCoreClockMHz.Value)
        {
            double delta = activeCoreClockMHz.Value - activeEffectiveClockMHz.Value;
            // Small < jitter MHz delta is normal polling jitter between OS PDH and SMU effective clock
            if (delta > telCfg.ClockStretchJitterMHz)
            {
                stretchMHz = delta;
                stretchPct = Math.Clamp((delta / activeCoreClockMHz.Value) * 100.0, 0.0, 50.0);
                if (stretchPct > _peakClockStretchPct) _peakClockStretchPct = stretchPct;
            }
        }
        else if (activeMode == OperatingMode.ManualAllCoreOc && targetManualFreqMHz > 2500 &&
                 avgLoadPct >= 85.0 && avgClockMHz > 500 && avgClockMHz < targetManualFreqMHz)
        {
            double delta = targetManualFreqMHz - avgClockMHz;
            if (delta > telCfg.ClockStretchJitterMHz)
            {
                stretchMHz = delta;
                stretchPct = Math.Clamp((delta / targetManualFreqMHz) * 100.0, 0.0, 50.0);
                if (stretchPct > _peakClockStretchPct) _peakClockStretchPct = stretchPct;
            }
        }

        string stretchColor = stretchPct <= telCfg.ClockStretchNormalPct ? "#43C481"
            : stretchPct <= telCfg.ClockStretchWarningPct ? "#E5A93C"
            : "#E05D66";
        string stretchLabel = stretchPct <= telCfg.ClockStretchNormalPct ? (en ? "None (100% eff.)" : "Nessuno (100% eff.)")
            : stretchPct <= telCfg.ClockStretchWarningPct ? (en ? "Mild (near limit)" : "Lieve (vicino limite)")
            : (en ? "STRETCHING ACTIVE!" : "STRETCHING ATTIVO!");
        string stretchDisplay = $"{stretchPct:F1}%";
        string stretchSub = en
            ? $"Δ {stretchMHz:F0} MHz • Peak {_peakClockStretchPct:F1}% • {stretchLabel}"
            : $"Δ {stretchMHz:F0} MHz • Picco {_peakClockStretchPct:F1}% • {stretchLabel}";

        // 4. Thermal Headroom & Session Peak
        double? headroomC = null;
        if (sensors.TctlTempC.HasValue)
        {
            double t = sensors.TctlTempC.Value;
            _peakTempC = _peakTempC.HasValue ? Math.Max(_peakTempC.Value, t) : t;
            headroomC = Math.Round(safeThermalLimitC - t, 1);
        }

        string headroomColor = !headroomC.HasValue ? "#98A2B3"
            : headroomC.Value >= telCfg.ThermalHeadroomGreenC ? "#43C481"
            : headroomC.Value >= telCfg.ThermalHeadroomWarnC ? "#E5A93C"
            : "#E05D66";
        string headroomDisplay = headroomC.HasValue ? $"{headroomC.Value:+0.0;-0.0;0.0} °C" : "N/D";
        string vrmTempNote = sensors.VrmTempC.HasValue ? $" • VRM {sensors.VrmTempC.Value:F0}°C" : "";
        string headroomSub = _peakTempC.HasValue
            ? (en ? $"Peak Tctl: {_peakTempC.Value:F1}°C / {safeThermalLimitC}°C{vrmTempNote}" : $"Picco Tctl: {_peakTempC.Value:F1}°C / {safeThermalLimitC}°C{vrmTempNote}")
            : (en ? "Waiting for thermal sensors" : "Sensori termici in attesa");

        // 5. Real-Time Bottleneck Limiter Detector (PPT / TDC / EDC / Thermal / Clock Stretch / Vdroop)
        double pptPct = sensors.PackagePowerWatts.HasValue && activePptLimitW > 0
            ? (sensors.PackagePowerWatts.Value / activePptLimitW) * 100.0 : 0;
        double tdcPct = sensors.TdcAmps.HasValue && activeTdcLimitA > 0
            ? (sensors.TdcAmps.Value / activeTdcLimitA) * 100.0 : 0;
        double edcPct = sensors.EdcAmps.HasValue && activeEdcLimitA > 0
            ? (sensors.EdcAmps.Value / activeEdcLimitA) * 100.0 : 0;

        string limiterLabel = en ? "FREE (OK)" : "LIBERO (OK)";
        string limiterColor = "#43C481";
        string limiterSub = sensors.IsLiveSmuData
            ? $"PPT {pptPct:F0}% • TDC {tdcPct:F0}% • EDC {edcPct:F0}%"
            : (en ? "Load within limits" : "Carico entro i limiti");

        if (headroomC.HasValue && headroomC.Value <= telCfg.ThermalLimiterHeadroomC)
        {
            limiterLabel = "LIMITE TERMICO";
            limiterColor = "#E05D66";
        }
        else if (underVrmLoad && avgLoadPct >= (activeMode == OperatingMode.ManualAllCoreOc ? 60.0 : 75.0) && vdroopMv > telCfg.VdroopCriticalMv)
        {
            limiterLabel = "VDROOP CRITICO";
            limiterColor = "#E05D66";
        }
        else if (stretchPct > telCfg.ClockStretchWarningPct)
        {
            limiterLabel = "CLOCK STRETCH";
            limiterColor = "#E5A93C";
        }
        else if (edcPct >= telCfg.PboLimiterPct)
        {
            limiterLabel = "LIMITE EDC";
            limiterColor = "#E5A93C";
        }
        else if (tdcPct >= telCfg.PboLimiterPct)
        {
            limiterLabel = "LIMITE TDC";
            limiterColor = "#E5A93C";
        }
        else if (pptPct >= telCfg.PboLimiterPct)
        {
            limiterLabel = "LIMITE PPT";
            limiterColor = "#E5A93C";
        }

        // 6. VSoC & Infinity Fabric (FCLK / UCLK / MCLK 1:1 Sync) + AM5/X3D Live VSoC Guard
        string vsocDisp = "N/D";
        string vsocSub = smuLiveReady
            ? (en ? "SMU active — sensor not exposed" : "SMU attivo — sensore non esposto")
            : (en ? "Requires Live SMU" : "Richiede SMU Live");
        string vsocColor = "#56C2D6";
        bool isVsocDanger = false;
        string vsocGuardMsg = string.Empty;
        bool isAm5Platform = safety.Generation is RyzenGeneration.Zen4Raphael or RyzenGeneration.Zen5GraniteRidge;
        double am5WarnLimit = safety.IsX3D ? telCfg.Am5X3dVsocWarnV : telCfg.Am5VsocWarnV;
        double am4WarnLimit = telCfg.Am4VsocWarnV;

        if (sensors.VsocVolts.HasValue || sensors.FclkMHz.HasValue)
        {
            string socStr = sensors.VsocVolts.HasValue ? $"SoC {sensors.VsocVolts.Value:F3}V" : "SoC N/D";
            string fclkStr = sensors.FclkMHz.HasValue && sensors.FclkMHz.Value > 500 ? $"FCLK {sensors.FclkMHz.Value:F0}" : "";
            vsocDisp = string.IsNullOrEmpty(fclkStr) ? socStr : $"{socStr} • {fclkStr}";

            if (sensors.FclkMHz.HasValue && sensors.MclkMHz.HasValue && sensors.MclkMHz.Value > 500)
            {
                bool is1to1 = Math.Abs(sensors.FclkMHz.Value - sensors.MclkMHz.Value) <= 15.0;
                string uclkPart = sensors.UclkMHz.HasValue && sensors.UclkMHz.Value > 500 ? $"UCLK {sensors.UclkMHz.Value:F0} • " : "";
                vsocSub = $"{uclkPart}MCLK {sensors.MclkMHz.Value:F0} • {(is1to1 ? "1:1 SYNC" : "ASYNC")}";
            }
            else
            {
                vsocSub = isAm5Platform && safety.IsX3D
                    ? "Tetto sicuro VSoC AM5 X3D ≤ 1.20V"
                    : (isAm5Platform ? "Tetto sicuro VSoC AM5 ≤ 1.25V" : "Infinity Fabric & IMC");
            }

            if (sensors.VsocVolts.HasValue)
            {
                double vsoc = sensors.VsocVolts.Value;
                if (isAm5Platform && vsoc > am5WarnLimit)
                {
                    isVsocDanger = true;
                    vsocColor = "#E05D66";
                    vsocGuardMsg = safety.IsX3D
                        ? $"⚠ VSoC AM5 X3D alto ({vsoc:F3}V > 1.22V)! Abbassa CPU VSoC nel BIOS a 1.15–1.20V per proteggere la 3D V-Cache."
                        : $"⚠ VSoC AM5 alto ({vsoc:F3}V > 1.25V)! Abbassa CPU VSoC nel BIOS a ≤ 1.25V (1.20V ideale con EXPO).";
                    vsocSub = $"⚠ VSOC ALTO ({vsoc:F3}V) — abbassa nel BIOS!";
                    limiterLabel = $"VSOC ALTO ({vsoc:F2}V)";
                    limiterColor = "#E05D66";
                    limiterSub = vsocGuardMsg;
                }
                else if (!isAm5Platform && vsoc > am4WarnLimit)
                {
                    isVsocDanger = true;
                    vsocColor = "#E5A93C";
                    vsocGuardMsg = $"⚠ VSoC AM4 elevato ({vsoc:F3}V > 1.18V): consiglia ≤ 1.15V nel BIOS.";
                    vsocSub = $"⚠ VSoC AM4 alto ({vsoc:F3}V)";
                }
                else
                {
                    vsocColor = "#56C2D6";
                }
            }
        }

        // 7. Live Efficiency (MHz / Watt) & Vcore Min/Max
        double effMhzW = sensors.PackagePowerWatts.HasValue && sensors.PackagePowerWatts.Value >= 5.0
            ? avgClockMHz / sensors.PackagePowerWatts.Value
            : 0;
        string effDisp = effMhzW > 0 ? $"{effMhzW:F1} MHz/W" : "-";
        string effSub = (_vcoreMinV.HasValue && _vcoreMaxV.HasValue)
            ? $"Vcore {_vcoreMinV.Value:F3}–{_vcoreMaxV.Value:F3}V"
            : (en ? "Waiting for Vcore Min/Max" : "Vcore Min/Max in attesa");

        return new ProTelemetrySnapshot
        {
            CurrentVdroopMv = Math.Round(vdroopMv, 1),
            PeakVdroopMv = Math.Round(_peakVdroopMv, 1),
            VrmImpedanceMilliohm = vrmImpedanceMohm,
            VdroopDisplay = vdroopDisplay,
            VdroopSubText = vdroopSub,
            VdroopColorHex = vdroopColor,
            LlcGradeLabel = llcGrade,

            ClockStretchPercent = Math.Round(stretchPct, 1),
            PeakClockStretchPercent = Math.Round(_peakClockStretchPct, 1),
            ClockStretchDeltaMHz = Math.Round(stretchMHz, 0),
            ClockStretchDisplay = stretchDisplay,
            ClockStretchSubText = stretchSub,
            ClockStretchColorHex = stretchColor,

            ActiveLimiterLabel = limiterLabel,
            ActiveLimiterSubText = limiterSub,
            ActiveLimiterColorHex = limiterColor,

            VsocFabricDisplay = vsocDisp,
            VsocFabricSubText = vsocSub,
            VsocColorHex = vsocColor,
            IsVsocDanger = isVsocDanger,
            VsocGuardMessage = vsocGuardMsg,

            ThermalHeadroomC = headroomC,
            PeakTempC = _peakTempC,
            ThermalHeadroomDisplay = headroomDisplay,
            ThermalHeadroomSubText = headroomSub,
            ThermalHeadroomColorHex = headroomColor,

            EfficiencyMhzPerWatt = Math.Round(effMhzW, 1),
            VcoreMinV = _vcoreMinV,
            VcoreMaxV = _vcoreMaxV,
            EfficiencyDisplay = effDisp,
            EfficiencySubText = effSub
        };
    }
}
