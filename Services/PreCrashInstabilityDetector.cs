using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class PreCrashAssessment
{
    public bool InstabilityDetected { get; init; }
    public bool IsThermalTrigger { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// Heuristic Pre-Crash Early-Warning Layer (NOT a guarantee against all sudden BSODs/reboots).
/// Evaluates caller-supplied telemetry and stress signals at high cadence (150ms) during OC/CO steps
/// to catch known instability precursors early when detectable:
///   1. Caller-reported WHEA-19/46/47 or WHEA-18/20 counts
///   2. Caller-reported SIMD / floating-point / integer checksum mismatch
///   3. Caller-reported worker thread stall/hang (> 1200ms missed heartbeat)
///   4. Ryzen Clock Stretching / effective clock collapse (> 12% &amp; > 300 MHz below target under load)
///   5. Severe Vdroop (> 55 mV below target) or rapid thermal spike approaching abort ceiling
/// </summary>
public sealed class PreCrashInstabilityDetector
{
    private int _clockStretchStrikes;
    private int _vdroopStrikes;
    private double? _lastTempC;
    private long _lastTempTickMs;

    public void Reset()
    {
        _clockStretchStrikes = 0;
        _vdroopStrikes = 0;
        _lastTempC = null;
        _lastTempTickMs = 0;
    }

    public PreCrashAssessment EvaluateSample(
        int targetFreqMHz,
        double targetVoltV,
        int safeThermalAbortC,
        double measuredAvgClockMHz,
        double measuredAvgLoadPct,
        LiveHardwareSensors sensors,
        int wheaCount,
        string? firstWheaType,
        bool checksumMismatch,
        bool workerStalled,
        long nowTickMs,
        bool enforceTargetClockCheck)
    {
        // 1. Immediate math bit-flip (highest priority: happens right on the edge before BSOD)
        if (checksumMismatch)
        {
            return new PreCrashAssessment
            {
                InstabilityDetected = true,
                Reason = "Pre-Crash Guard: errore calcolo SIMD/AVX2 rilevato prima del crash"
            };
        }

        // 2. Immediate WHEA (including corrected WHEA-19 which fires BEFORE hard reboot!)
        if (wheaCount > 0)
        {
            return new PreCrashAssessment
            {
                InstabilityDetected = true,
                Reason = $"Pre-Crash Guard: WHEA precoce ({firstWheaType ?? "Hardware Error"}, {wheaCount} eventi)"
            };
        }

        // 3. Worker thread micro-freeze / stall watchdog (> 1200ms without heartbeat)
        if (workerStalled)
        {
            return new PreCrashAssessment
            {
                InstabilityDetected = true,
                Reason = "Pre-Crash Guard: stallo thread/micro-freeze rilevato prima del BSOD"
            };
        }

        // 4. Thermal ceiling & rapid thermal slope early abort (P1-01 & P1-07: ONLY live non-cached SMU samples!)
        bool hasFreshSmu = sensors.IsLiveSmuData && !sensors.IsCachedFallback;
        if (hasFreshSmu && sensors.TctlTempC.HasValue)
        {
            double temp = sensors.TctlTempC.Value;
            if (temp >= safeThermalAbortC)
            {
                return new PreCrashAssessment
                {
                    InstabilityDetected = true,
                    IsThermalTrigger = true,
                    Reason = $"Pre-Crash Guard: soglia termica {temp:F1}°C >= {safeThermalAbortC}°C"
                };
            }

            if (_lastTempC.HasValue && _lastTempTickMs > 0)
            {
                double dtSec = Math.Max(0.1, (nowTickMs - _lastTempTickMs) / 1000.0);
                double slopeCPerSec = (temp - _lastTempC.Value) / dtSec;
                if (temp >= safeThermalAbortC - 2.0 && slopeCPerSec >= 3.5)
                {
                    return new PreCrashAssessment
                    {
                        InstabilityDetected = true,
                        IsThermalTrigger = true,
                        Reason = $"Pre-Crash Guard: picco termico rapido ({temp:F1}°C, +{slopeCPerSec:F1}°C/s)"
                    };
                }
            }

            _lastTempC = temp;
            _lastTempTickMs = nowTickMs;
        }

        // 5. Severe Vdroop collapse detection (ONLY on fresh live SVI2/PM Vcore, NEVER cached or fallback VID!)
        if (enforceTargetClockCheck && hasFreshSmu && sensors.VcoreVolts.HasValue && sensors.VcoreIsActual && targetVoltV > 0.85)
        {
            double droopV = targetVoltV - sensors.VcoreVolts.Value;
            if (measuredAvgLoadPct >= 65.0 && droopV >= 0.065)
            {
                _vdroopStrikes++;
                if (_vdroopStrikes >= 4)
                {
                    return new PreCrashAssessment
                    {
                        InstabilityDetected = true,
                        Reason = $"Pre-Crash Guard: Vdroop eccessivo ({sensors.VcoreVolts.Value:F3}V vs target {targetVoltV:F3}V)"
                    };
                }
            }
            else
            {
                _vdroopStrikes = 0;
            }
        }

        // 6. Ryzen Clock Stretching / effective clock collapse detection (4 consecutive strikes ~600ms)
        if (enforceTargetClockCheck && targetFreqMHz >= 3200 && measuredAvgClockMHz > 500 && measuredAvgLoadPct >= 75.0)
        {
            double dropMHz = targetFreqMHz - measuredAvgClockMHz;
            double dropRatio = dropMHz / targetFreqMHz;
            if (dropMHz >= 325.0 && dropRatio >= 0.12)
            {
                _clockStretchStrikes++;
                if (_clockStretchStrikes >= 4)
                {
                    return new PreCrashAssessment
                    {
                        InstabilityDetected = true,
                        Reason = $"Pre-Crash Guard: Clock Stretching rilevato ({measuredAvgClockMHz:F0} MHz vs target {targetFreqMHz} MHz)"
                    };
                }
            }
            else
            {
                _clockStretchStrikes = 0;
            }
        }

        return new PreCrashAssessment { InstabilityDetected = false };
    }
}
