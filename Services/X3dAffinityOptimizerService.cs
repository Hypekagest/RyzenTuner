using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class X3dParkingHealthReport
{
    public bool IsDualCcdX3d { get; init; }
    public bool BalancedPowerPlanActive { get; init; }
    public string ActivePowerPlanName { get; init; } = string.Empty;
    public bool GameModeEnabled { get; init; }
    public bool AmdVcacheServiceInstalled { get; init; }
    public bool AmdVcacheServiceRunning { get; init; }
    public int BackgroundAppsMovedToCcd1 { get; set; }
    public List<string> Warnings { get; } = new();
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Dual-CCD X3D Core Parking &amp; Affinity Optimizer (Ryzen 9 7900X3D / 7950X3D / 9900X3D / 9950X3D):
/// - Audits Windows Balanced Power Plan, Game Mode, and AMD 3D V-Cache Performance Optimizer service
///   via zero-dependency Win32 advapi32 SCM P/Invoke.
/// - Moves heavy background apps (Discord, OBS, Chrome, Edge, Firefox, Spotify) onto CCD1 (Frequency)
///   so CCD0 (3D V-Cache) remains 100% dedicated to games (Process Lasso-style, Zero-WinRing0).
/// </summary>
public sealed class X3dAffinityOptimizerService
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunning = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    private static readonly string[] BackgroundAppsForCcd1 =
    {
        "Discord", "obs64", "chrome", "msedge", "firefox", "brave", "opera", "Spotify", "steamwebhelper"
    };

    private static (bool Installed, bool Running) QueryAmdVcacheServiceState()
    {
        IntPtr scm = IntPtr.Zero;
        IntPtr svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero) return (false, false);

            foreach (string name in new[] { "amd3dvcacheSvc", "amd3dvcache" })
            {
                svc = OpenServiceW(scm, name, ServiceQueryStatus);
                if (svc != IntPtr.Zero)
                {
                    bool running = QueryServiceStatus(svc, out var st) && st.dwCurrentState == ServiceRunning;
                    return (true, running);
                }
            }
            return (false, false);
        }
        catch
        {
            return (false, false);
        }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    public static X3dParkingHealthReport AuditHealth(CpuTopologyInfo topology, IEnumerable<WindowsPowerPlan> powerPlans)
    {
        bool isDualX3d = topology.SafetyEnvelope.IsX3D && topology.CcdCount >= 2;
        var activePlan = powerPlans.FirstOrDefault(p => p.IsActive);
        string activePlanName = activePlan?.Name ?? "Sconosciuto";
        bool isBalanced = activePlan != null &&
            (activePlan.SchemeGuid.Equals(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e")) ||
             activePlanName.Contains("Bilanciato", StringComparison.OrdinalIgnoreCase) ||
             activePlanName.Contains("Balanced", StringComparison.OrdinalIgnoreCase));

        bool gameModeOn = true; // Windows 10/11 default is ON when key missing
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            if (key?.GetValue("AutoGameModeEnabled") is int val)
            {
                gameModeOn = val != 0;
            }
        }
        catch { }

        var (svcInstalled, svcRunning) = QueryAmdVcacheServiceState();

        var report = new X3dParkingHealthReport
        {
            IsDualCcdX3d = isDualX3d,
            BalancedPowerPlanActive = isBalanced,
            ActivePowerPlanName = activePlanName,
            GameModeEnabled = gameModeOn,
            AmdVcacheServiceInstalled = svcInstalled,
            AmdVcacheServiceRunning = svcRunning
        };

        if (isDualX3d)
        {
            if (!isBalanced)
                report.Warnings.Add($"Piano '{activePlanName}' attivo: su Dual-CCD X3D usa 'Bilanciato' (Prestazioni Elevate disattiva il Core Parking causando micro-stutter!).");
            if (!gameModeOn)
                report.Warnings.Add("Windows Game Mode disattivato: attivalo per il corretto rilevamento dei giochi su CCD0.");
            if (!svcInstalled)
                report.Warnings.Add("Servizio 'AMD 3D V-Cache Performance Optimizer' non trovato: installa gli ultimi AMD Chipset Drivers.");
            else if (!svcRunning)
                report.Warnings.Add("Servizio 'AMD 3D V-Cache Performance Optimizer' fermo: riavvialo in services.msc.");

            report.Summary = report.Warnings.Count == 0
                ? $"✓ Salute X3D Dual-CCD OTTIMALE ({activePlanName} • Game Mode ON • Servizio AMD 3D V-Cache attivo)."
                : $"⚠ {report.Warnings.Count} avvisi X3D Core Parking: {string.Join(" | ", report.Warnings)}";
        }
        else
        {
            report.Summary = $"CPU {topology.SafetyEnvelope.Codename} ({topology.CcdCount} CCD): Core Parking asimmetrico X3D non necessario.";
        }

        return report;
    }

    public static ulong BuildCcdMask(CpuTopologyInfo topology, int targetCcdIndex)
    {
        ulong mask = 0;
        foreach (var core in topology.CoreMappings.Where(c => c.CcdIndex == targetCcdIndex))
        {
            foreach (int tid in core.LogicalProcessorIndices)
            {
                if (tid >= 0 && tid < 64) mask |= 1UL << tid;
            }
        }
        return mask;
    }

    /// <summary>
    /// Pins running background applications (Discord, OBS, browsers, Spotify) to CCD1 (Frequency CCD)
    /// so CCD0 (3D V-Cache) stays 100% unobstructed for games.
    /// </summary>
    public static int PinBackgroundAppsToCcd1(CpuTopologyInfo topology)
    {
        if (topology.CcdCount < 2) return 0;
        ulong ccd1Mask = BuildCcdMask(topology, 1);
        if (ccd1Mask == 0) return 0;

        int moved = 0;
        foreach (string procName in BackgroundAppsForCcd1)
        {
            Process[]? procs = null;
            try
            {
                procs = Process.GetProcessesByName(procName);
                foreach (var p in procs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.ProcessorAffinity = new IntPtr(unchecked((long)ccd1Mask));
                            moved++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                }
            }
        }
        return moved;
    }
}
