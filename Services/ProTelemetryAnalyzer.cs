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

    // VSoC & Infinity Fabric (FCLK / UCLK / MCLK)
    public string VsocFabricDisplay { get; init; } = "N/D";
    public string VsocFabricSubText { get; init; } = "Richiede SMU Live";
    public string VsocColorHex { get; init; } = "#56C2D6";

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
    private double _peakVdroopMv;
    private double _peakClockStretchPct;
    private double? _peakTempC;
    private double? _vcoreMinV;
    private double? _vcoreMaxV;
    private double _sessionPeakClockMHz;

    public void ResetSessionPeaks()
    {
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
        bool smuLiveReady = false)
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
        double vdroopMv = 0;
        bool hasVdroopSensor = false;
        string vdroopSource = "SVI2";

        if (sensors.VcoreIsActual && sensors.VcoreVolts.HasValue && sensors.VcoreVolts.Value > 0.5)
        {
            hasVdroopSensor = true;
            if (sensors.RequestedVidVolts.HasValue && sensors.RequestedVidVolts.Value > 0.6)
            {
                vdroopMv = Math.Round(Math.Max(0, (sensors.RequestedVidVolts.Value - sensors.VcoreVolts.Value) * 1000.0), 1);
                vdroopSource = "VID-Vcore";
            }
            else if (activeMode == OperatingMode.ManualAllCoreOc && targetManualVoltV > 0.8)
            {
                vdroopMv = Math.Round(Math.Max(0, (targetManualVoltV - sensors.VcoreVolts.Value) * 1000.0), 1);
                vdroopSource = "Target-Vcore";
            }
            else if (_idleVcoreBaselineV.HasValue)
            {
                vdroopMv = Math.Round(Math.Max(0, (_idleVcoreBaselineV.Value - sensors.VcoreVolts.Value) * 1000.0), 1);
                vdroopSource = "Idle-Load";
            }
        }

        if (vdroopMv > _peakVdroopMv) _peakVdroopMv = vdroopMv;

        double? vrmImpedanceMohm = null;
        if (hasVdroopSensor && vdroopMv >= 1.0 && sensors.TdcAmps.HasValue && sensors.TdcAmps.Value >= 12.0)
        {
            vrmImpedanceMohm = Math.Round(vdroopMv / sensors.TdcAmps.Value, 2);
        }

        string llcGrade = !hasVdroopSensor ? (smuLiveReady ? "Sensore SVI2 N/D" : "Richiede PawnIO")
            : _peakVdroopMv <= 15.0 ? "LLC Aggressivo"
            : _peakVdroopMv <= 40.0 ? "LLC Ottimale"
            : _peakVdroopMv <= 65.0 ? "Moderato (Alza LLC)"
            : "Vdroop Critico!";

        string vdroopColor = !hasVdroopSensor ? "#98A2B3"
            : vdroopMv <= 40.0 ? "#43C481"
            : vdroopMv <= 65.0 ? "#E5A93C"
            : "#E05D66";

        string impText = vrmImpedanceMohm.HasValue ? $" • {vrmImpedanceMohm.Value:F2} mΩ" : "";
        string vdroopDisplay = hasVdroopSensor ? $"-{vdroopMv:F0} mV" : "N/D";
        string vdroopSub = hasVdroopSensor
            ? $"Picco: -{_peakVdroopMv:F0} mV • {llcGrade}{impText} ({vdroopSource})"
            : (smuLiveReady ? "SMU attivo — in attesa lettura SVI2" : "Attiva PawnIO per Vdroop SVI2");

        // 3. Ryzen Clock Stretching Index (%)
        double stretchPct = 0;
        double stretchMHz = 0;
        double referenceClock = activeMode == OperatingMode.ManualAllCoreOc && targetManualFreqMHz > 2500
            ? targetManualFreqMHz
            : Math.Max(peakClockMHz, _sessionPeakClockMHz * 0.96);

        if (avgLoadPct >= 45.0 && referenceClock > 2500 && avgClockMHz > 500 && avgClockMHz < referenceClock)
        {
            stretchMHz = referenceClock - avgClockMHz;
            stretchPct = Math.Clamp((stretchMHz / referenceClock) * 100.0, 0.0, 50.0);
            if (stretchPct > _peakClockStretchPct) _peakClockStretchPct = stretchPct;
        }

        string stretchColor = stretchPct <= 2.5 ? "#43C481"
            : stretchPct <= 7.0 ? "#E5A93C"
            : "#E05D66";
        string stretchLabel = stretchPct <= 2.5 ? "Nessuno (100% eff.)"
            : stretchPct <= 7.0 ? "Lieve (vicino limite)"
            : "STRETCHING ATTIVO!";
        string stretchDisplay = $"{stretchPct:F1}%";
        string stretchSub = $"Δ {stretchMHz:F0} MHz • Picco {_peakClockStretchPct:F1}% • {stretchLabel}";

        // 4. Thermal Headroom & Session Peak
        double? headroomC = null;
        if (sensors.TctlTempC.HasValue)
        {
            double t = sensors.TctlTempC.Value;
            _peakTempC = _peakTempC.HasValue ? Math.Max(_peakTempC.Value, t) : t;
            headroomC = Math.Round(safeThermalLimitC - t, 1);
        }

        string headroomColor = !headroomC.HasValue ? "#98A2B3"
            : headroomC.Value >= 15.0 ? "#43C481"
            : headroomC.Value >= 6.0 ? "#E5A93C"
            : "#E05D66";
        string headroomDisplay = headroomC.HasValue ? $"{headroomC.Value:+0.0;-0.0;0.0} °C" : "N/D";
        string vrmTempNote = sensors.VrmTempC.HasValue ? $" • VRM {sensors.VrmTempC.Value:F0}°C" : "";
        string headroomSub = _peakTempC.HasValue
            ? $"Picco Tctl: {_peakTempC.Value:F1}°C / {safeThermalLimitC}°C{vrmTempNote}"
            : "Sensori termici in attesa";

        // 5. Real-Time Bottleneck Limiter Detector (PPT / TDC / EDC / Thermal / Clock Stretch / Vdroop)
        double pptPct = sensors.PackagePowerWatts.HasValue && activePptLimitW > 0
            ? (sensors.PackagePowerWatts.Value / activePptLimitW) * 100.0 : 0;
        double tdcPct = sensors.TdcAmps.HasValue && activeTdcLimitA > 0
            ? (sensors.TdcAmps.Value / activeTdcLimitA) * 100.0 : 0;
        double edcPct = sensors.EdcAmps.HasValue && activeEdcLimitA > 0
            ? (sensors.EdcAmps.Value / activeEdcLimitA) * 100.0 : 0;

        string limiterLabel = "LIBERO (OK)";
        string limiterColor = "#43C481";
        string limiterSub = sensors.IsLiveSmuData
            ? $"PPT {pptPct:F0}% • TDC {tdcPct:F0}% • EDC {edcPct:F0}%"
            : "Carico entro i limiti";

        if (headroomC.HasValue && headroomC.Value <= 3.0)
        {
            limiterLabel = "LIMITE TERMICO";
            limiterColor = "#E05D66";
        }
        else if (vdroopMv > 65.0)
        {
            limiterLabel = "VDROOP CRITICO";
            limiterColor = "#E05D66";
        }
        else if (stretchPct > 7.0)
        {
            limiterLabel = "CLOCK STRETCH";
            limiterColor = "#E5A93C";
        }
        else if (edcPct >= 95.0)
        {
            limiterLabel = "LIMITE EDC";
            limiterColor = "#E5A93C";
        }
        else if (tdcPct >= 95.0)
        {
            limiterLabel = "LIMITE TDC";
            limiterColor = "#E5A93C";
        }
        else if (pptPct >= 95.0)
        {
            limiterLabel = "LIMITE PPT";
            limiterColor = "#E5A93C";
        }

        // 6. VSoC & Infinity Fabric (FCLK / UCLK / MCLK 1:1 Sync)
        string vsocDisp = "N/D";
        string vsocSub = smuLiveReady ? "SMU attivo — sensore non esposto" : "Richiede SMU Live";
        string vsocColor = "#56C2D6";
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
                vsocSub = safety.IsX3D ? "Tetto sicuro VSoC X3D ≤ 1.25V" : "Infinity Fabric & IMC";
            }

            if (sensors.VsocVolts.HasValue)
            {
                vsocColor = sensors.VsocVolts.Value > 1.30 ? "#E05D66"
                    : (sensors.VsocVolts.Value > 1.25 && safety.IsX3D ? "#E5A93C" : "#56C2D6");
            }
        }

        // 7. Live Efficiency (MHz / Watt) & Vcore Min/Max
        double effMhzW = sensors.PackagePowerWatts.HasValue && sensors.PackagePowerWatts.Value >= 5.0
            ? avgClockMHz / sensors.PackagePowerWatts.Value
            : 0;
        string effDisp = effMhzW > 0 ? $"{effMhzW:F1} MHz/W" : "-";
        string effSub = (_vcoreMinV.HasValue && _vcoreMaxV.HasValue)
            ? $"Vcore {_vcoreMinV.Value:F3}–{_vcoreMaxV.Value:F3}V"
            : "Vcore Min/Max in attesa";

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
