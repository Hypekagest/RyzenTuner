using System.Diagnostics;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class AppSwitchEvent
{
    public string ActiveAppName { get; init; } = "Desktop / Idle";
    public string TargetProfileRowName { get; init; } = "SILENT_ECO";
    public bool IsGameDetected { get; init; }
    public bool X3dParkingApplied { get; init; }
    public string DetailMessage { get; init; } = string.Empty;
}

/// <summary>
/// App-Aware Auto Profile Switcher + Dual-CCD X3D Smart Parking (Feature #7).
/// Monitors running games/workloads every ~2s:
/// - Desktop/Idle -> Silent/Eco profile (lower PPT/temps)
/// - Detected Game -> Instant SMU switch to ALL (GAME) or 1T-4T + optional CCD0 3D V-Cache affinity pinning
/// - Heavy Productivity/Render -> Instant switch to ALL (AVX2)
/// </summary>
public sealed class AppAwareProfileService
{
    private readonly CpuTopologyInfo _topology;
    private string _lastAppliedKey = string.Empty;
    private readonly HashSet<int> _parkedProcessIds = new();

    public List<AppProfileRule> Rules { get; }

    public AppAwareProfileService(CpuTopologyInfo topology, IEnumerable<AppProfileRule>? customRules = null)
    {
        _topology = topology;
        Rules = BuildDefaultRules();
        if (customRules != null)
        {
            foreach (var r in customRules)
            {
                if (!string.IsNullOrWhiteSpace(r.ProcessName) &&
                    !Rules.Any(x => x.ProcessName.Equals(r.ProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    Rules.Add(r);
                }
            }
        }
    }

    public static List<AppProfileRule> BuildDefaultRules() => new()
    {
        // Popular competitive & AAA games -> ALL (GAME) + X3D CCD0 parking
        new() { ProcessName = "cs2", DisplayName = "Counter-Strike 2", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "VALORANT-Win64-Shipping", DisplayName = "Valorant", TargetProfileRowName = "1T-4T", PinToX3dCcd0 = true },
        new() { ProcessName = "Cyberpunk2077", DisplayName = "Cyberpunk 2077", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "cod", DisplayName = "Call of Duty / Warzone", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "FortniteClient-Win64-Shipping", DisplayName = "Fortnite", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "r5apex", DisplayName = "Apex Legends", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "eldenring", DisplayName = "Elden Ring", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "GTA5", DisplayName = "GTA V", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "RDR2", DisplayName = "Red Dead Redemption 2", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "Starfield", DisplayName = "Starfield", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "bg3_dx11", DisplayName = "Baldur's Gate 3", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        new() { ProcessName = "BF2042", DisplayName = "Battlefield 2042", TargetProfileRowName = "ALL (GAME)", PinToX3dCcd0 = true },
        // Heavy AVX2 / Productivity -> ALL (AVX2)
        new() { ProcessName = "Cinebench", DisplayName = "Cinebench", TargetProfileRowName = "ALL (AVX2)", PinToX3dCcd0 = false },
        new() { ProcessName = "blender", DisplayName = "Blender 3D", TargetProfileRowName = "ALL (AVX2)", PinToX3dCcd0 = false },
        new() { ProcessName = "HandBrake", DisplayName = "HandBrake", TargetProfileRowName = "ALL (AVX2)", PinToX3dCcd0 = false },
        new() { ProcessName = "Adobe Premiere Pro", DisplayName = "Premiere Pro", TargetProfileRowName = "ALL (AVX2)", PinToX3dCcd0 = false }
    };

    public bool IsDualCcdX3d => _topology.SafetyEnvelope.IsX3D && _topology.CcdCount >= 2;

    /// <summary>
    /// Evaluates active processes against rules. Returns an AppSwitchEvent only when the active
    /// workload state transitions (so SMU isn't spammed).
    /// </summary>
    public AppSwitchEvent? PollOnce(bool applyX3dParking, IReadOnlyList<string>? overrideProcessNames = null)
    {
        AppProfileRule? matched = null;
        Process? matchedProcess = null;

        if (overrideProcessNames != null)
        {
            foreach (var rule in Rules.Where(r => r.Enabled))
            {
                if (overrideProcessNames.Any(p => p.Equals(rule.ProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = rule;
                    break;
                }
            }
        }
        else
        {
            Process[] procs = Array.Empty<Process>();
            try { procs = Process.GetProcesses(); } catch { }

            try
            {
                foreach (var rule in Rules.Where(r => r.Enabled))
                {
                    var found = procs.FirstOrDefault(p =>
                    {
                        try { return p.ProcessName.Equals(rule.ProcessName, StringComparison.OrdinalIgnoreCase); }
                        catch { return false; }
                    });
                    if (found != null)
                    {
                        matched = rule;
                        matchedProcess = found;
                        break;
                    }
                }
            }
            finally
            {
                foreach (var p in procs)
                {
                    if (p != matchedProcess)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        string currentKey = matched != null ? $"{matched.ProcessName}|{matched.TargetProfileRowName}" : "DESKTOP_ECO";
        bool parkedNow = false;

        if (matched != null && matchedProcess != null && applyX3dParking && matched.PinToX3dCcd0 && IsDualCcdX3d)
        {
            parkedNow = TryPinProcessToCcd0(matchedProcess);
        }

        if (matchedProcess != null)
        {
            try { matchedProcess.Dispose(); } catch { }
        }

        if (string.Equals(currentKey, _lastAppliedKey, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        _lastAppliedKey = currentKey;

        if (matched != null)
        {
            return new AppSwitchEvent
            {
                ActiveAppName = matched.DisplayName,
                TargetProfileRowName = matched.TargetProfileRowName,
                IsGameDetected = matched.PinToX3dCcd0,
                X3dParkingApplied = parkedNow,
                DetailMessage = $"App-Aware Switcher: rilevato '{matched.DisplayName}' → profilo {matched.TargetProfileRowName}" +
                                (parkedNow ? " + X3D CCD0 3D V-Cache Pinning attivo" : string.Empty)
            };
        }

        return new AppSwitchEvent
        {
            ActiveAppName = "Desktop / Idle",
            TargetProfileRowName = "SILENT_ECO",
            IsGameDetected = false,
            X3dParkingApplied = false,
            DetailMessage = "App-Aware Switcher: nessun gioco attivo → ritorno automatico a modalità silenziosa / PBO Eco."
        };
    }

    public void ResetState()
    {
        _lastAppliedKey = string.Empty;
        _parkedProcessIds.Clear();
    }

    private bool TryPinProcessToCcd0(Process proc)
    {
        try
        {
            if (_parkedProcessIds.Contains(proc.Id)) return true;

            ulong mask = 0;
            foreach (var core in _topology.CoreMappings.Where(c => c.CcdIndex == 0))
            {
                foreach (int lp in core.LogicalProcessorIndices)
                {
                    if (lp >= 0 && lp < 64) mask |= (1UL << lp);
                }
            }

            if (mask == 0) return false;
            proc.ProcessorAffinity = (nint)mask;
            _parkedProcessIds.Add(proc.Id);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
