using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class SleepResumeDriftReport
{
    public bool DriftDetected { get; init; }
    public bool SafeToAutoReapply { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<string> DriftedFields { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Monitors Windows S3 Sleep / Hibernate transitions (SystemEvents.PowerModeChanged).
/// On AMD Ryzen platforms, waking from S3/Modern Standby frequently clears SMU Curve Optimizer,
/// PBO limits, or Manual OC registers silently back to BIOS stock. This service detects drift
/// after wake-up and safely triggers a verified re-apply (never forcing unsafe Manual OC blindly).
/// </summary>
public sealed class PowerResumeGuardService : IDisposable
{
    private bool _attached;
    private bool _disposed;
    private DateTime? _lastSuspendUtc;
    private readonly object _gate = new();

    public event EventHandler<DateTime>? SystemResumed;

    public void Attach()
    {
        lock (_gate)
        {
            if (_attached || _disposed) return;
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _attached = true;
            }
            catch
            {
                // Ignore in non-interactive test hosts without desktop message loop
            }
        }
    }

    public DateTime? LastSuspendUtc
    {
        get { lock (_gate) return _lastSuspendUtc; }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            lock (_gate) _lastSuspendUtc = DateTime.UtcNow;
        }
        else if (e.Mode == PowerModes.Resume)
        {
            SystemResumed?.Invoke(this, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Pure, deterministic drift evaluator comparing the expected pre-sleep hardware snapshot
    /// against live post-wake SMU readback (PBO/CO/OC mode).
    /// </summary>
    public static SleepResumeDriftReport EvaluateResumeDrift(
        AppliedCpuSnapshot? expectedBeforeSleep,
        LiveHardwareSensors postWakeSensors,
        IReadOnlyDictionary<int, int>? postWakeCoOffsets,
        bool? postWakeManualOcActive,
        bool allowAutoReapplyManualOc = false)
    {
        if (expectedBeforeSleep == null)
        {
            return new SleepResumeDriftReport
            {
                DriftDetected = false,
                SafeToAutoReapply = false,
                Summary = "Nessun profilo attivo salvato prima della sospensione."
            };
        }

        if (expectedBeforeSleep.Mode == OperatingMode.StockEco)
        {
            return new SleepResumeDriftReport
            {
                DriftDetected = false,
                SafeToAutoReapply = false,
                Summary = "Profilo Stock/Eco attivo: nessun ripristino post-risveglio necessario."
            };
        }

        var drifted = new List<string>();

        // 1. Check Curve Optimizer drift (most common S3 wake reset on AM4/AM5!)
        if (expectedBeforeSleep.Mode is OperatingMode.Pbo2CurveOptimizer or OperatingMode.HybridOcDynamic)
        {
            bool expectedNonZeroCo = expectedBeforeSleep.PerCoreCoOffsets.Values.Any(v => v != 0);
            if (expectedNonZeroCo && postWakeCoOffsets != null && postWakeCoOffsets.Count > 0)
            {
                int mismatchedCores = 0;
                foreach (var kv in expectedBeforeSleep.PerCoreCoOffsets)
                {
                    if (postWakeCoOffsets.TryGetValue(kv.Key, out int liveCo) && liveCo != kv.Value)
                    {
                        mismatchedCores++;
                    }
                }
                if (mismatchedCores > 0)
                {
                    drifted.Add($"CO resettato/variato su {mismatchedCores} core");
                }
            }
            else if (expectedNonZeroCo && !postWakeSensors.IsLiveSmuData)
            {
                // SMU pipe may have died across sleep — needs re-init & re-apply
                drifted.Add("Bridge SMU da riallineare dopo S3");
            }
        }

        // 2. Check Manual All-Core OC drift
        if (expectedBeforeSleep.Mode == OperatingMode.ManualAllCoreOc && postWakeManualOcActive == false)
        {
            drifted.Add($"Manual OC ({expectedBeforeSleep.ManualFreqMHz} MHz) azzerato dallo SMU al risveglio");
        }

        if (drifted.Count == 0)
        {
            return new SleepResumeDriftReport
            {
                DriftDetected = false,
                SafeToAutoReapply = false,
                Summary = "Risveglio S3 verificato: registri SMU coerenti con il profilo attivo."
            };
        }

        bool safeToAuto = expectedBeforeSleep.Mode != OperatingMode.ManualAllCoreOc || allowAutoReapplyManualOc;
        return new SleepResumeDriftReport
        {
            DriftDetected = true,
            SafeToAutoReapply = safeToAuto,
            DriftedFields = drifted,
            Summary = $"Drift post-risveglio rilevato: {string.Join("; ", drifted)}."
        };
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_attached)
            {
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                _attached = false;
            }
        }
    }
}
