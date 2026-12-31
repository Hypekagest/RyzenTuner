using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class BlackBoxSessionState
{
    public bool CleanExit { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string AppVersion { get; set; } = AutoUpdateService.GetCurrentAppVersion();
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastHeartbeatUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SystemBootUtc { get; set; }
    public string CpuModel { get; set; } = string.Empty;
    public string CpuCodename { get; set; } = string.Empty;
    public string GpuModel { get; set; } = string.Empty;
    public string ActiveMode { get; set; } = string.Empty;
    public string ActiveProfileName { get; set; } = string.Empty;
    public string PerCoreCoSummary { get; set; } = string.Empty;
    public int ManualFreqMHz { get; set; }
    public double ManualVoltageV { get; set; }
    public double LastLoadPct { get; set; }
    public double LastTempC { get; set; }
    public string LastVcoreDisplay { get; set; } = string.Empty;
    public double LastClockMHz { get; set; }
    public string LastSmuCommand { get; set; } = string.Empty;
    public int SmuTimeouts { get; set; }
    public List<string> ConflictingMonitors { get; set; } = new();
}

public sealed class HardRebootForensicReport
{
    public BlackBoxSessionState PreviousSession { get; init; } = new();
    public bool WasIdleCrash => PreviousSession.LastLoadPct < 15.0;
    public bool KernelPower41Found { get; set; }
    public long KernelPower41BugcheckCode { get; set; }
    public long KernelPower41PowerButtonTs { get; set; }
    public DateTime? KernelPower41TimeUtc { get; set; }
    public DateTime? UnexpectedShutdown6008Utc { get; set; }
    public string BugCheck1001Summary { get; set; } = string.Empty;
    public List<string> RecentMinidumps { get; set; } = new();
    public string McaHardwareSummary { get; set; } = string.Empty;
    public string ProbableCause { get; set; } = string.Empty;
    public string CompactSummary { get; set; } = string.Empty;
}

/// <summary>
/// Universal Black-Box Flight Recorder &amp; Hard-Reboot Forensics (v5.1.17 — ALL Ryzen 3000/4000/5000/7000/8000G/9000):
/// - Atomically snapshots active CPU/GPU tuning state, load, temp, Vcore, CO offsets, last SMU command,
///   and co-running hardware monitors into %LOCALAPPDATA%\RyzenTuner\Logs\session_blackbox.json.
/// - Marks CleanExit=true ONLY on graceful app close or Windows clean shutdown (SessionEnding).
/// - On next boot, if CleanExit==false, detects silent hard-reboots EVEN WHEN Windows logs ZERO WHEA events,
///   correlates Kernel-Power 41, EventLog 6008, BugCheck 1001, recent Minidumps &amp; surviving AMD MCA banks,
///   and produces a structured forensic diagnosis for automatic upload to /watchdog/feed.
/// </summary>
public sealed class BlackBoxForensicsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] KnownMonitorProcesses =
    {
        "HWiNFO64", "HWiNFO32", "AMD Ryzen Master", "RyzenMaster",
        "NZXT CAM", "MSIAfterburner", "iCUE", "OCCT", "Core Temp", "AIDA64", "ZenTimings"
    };

    private readonly object _fileLock = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;
    private BlackBoxSessionState? _currentState;

    public string BlackBoxPath { get; }

    public BlackBoxForensicsService(string? customLogsDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(customLogsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner", "Logs")
            : customLogsDirectory;
        try { Directory.CreateDirectory(dir); } catch { }
        BlackBoxPath = Path.Combine(dir, "session_blackbox.json");
    }

    public static DateTime GetCurrentSystemBootUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public HardRebootForensicReport? CheckPreviousSessionAndCollectForensics(
        Func<string>? readMcaBanks = null,
        bool queryWindowsEventLogs = true,
        DateTime? currentBootUtcOverride = null)
    {
        BlackBoxSessionState? prev = null;
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(BlackBoxPath)) return null;
                string json = File.ReadAllText(BlackBoxPath);
                prev = JsonSerializer.Deserialize<BlackBoxSessionState>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        if (prev == null || prev.CleanExit)
        {
            return null;
        }

        // Prevent false-positive hard-reboot alerts when the app was closed via Task Manager, updater, or .NET crash
        // WITHOUT the PC actually rebooting! Compare recorded Windows boot timestamp against current boot timestamp.
        DateTime currentBootUtc = currentBootUtcOverride ?? GetCurrentSystemBootUtc();
        if (prev.SystemBootUtc.HasValue &&
            Math.Abs((currentBootUtc - prev.SystemBootUtc.Value).TotalSeconds) <= 20.0 &&
            queryWindowsEventLogs)
        {
            return null;
        }
        if (currentBootUtcOverride.HasValue && prev.SystemBootUtc.HasValue &&
            Math.Abs((currentBootUtcOverride.Value - prev.SystemBootUtc.Value).TotalSeconds) <= 20.0)
        {
            return null;
        }

        var report = new HardRebootForensicReport { PreviousSession = prev };

        // Read surviving AMD SMCA hardware banks FIRST so a CPU hard-lockup followed by power-button reset is NEVER discarded!
        if (readMcaBanks != null)
        {
            try
            {
                string mca = readMcaBanks();
                if (!string.IsNullOrWhiteSpace(mca) && !mca.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                {
                    report.McaHardwareSummary = DiagnosticWatchdogService.SanitizeText(mca);
                }
            }
            catch { }
        }

        if (queryWindowsEventLogs)
        {
            QueryKernelPowerAndShutdownEvents(prev.LastHeartbeatUtc, report);
            ScanRecentMinidumps(prev.LastHeartbeatUtc, report);

            // If Windows explicitly recorded that the user held the physical power button (PowerButtonTimestamp != 0)
            // and there is no BugCheck/Minidump/MCA hardware fault, treat it as manual shutdown instead of CPU instability.
            bool manualPowerButton = report.KernelPower41Found &&
                                     report.KernelPower41PowerButtonTs != 0 &&
                                     report.KernelPower41BugcheckCode == 0 &&
                                     report.RecentMinidumps.Count == 0 &&
                                     string.IsNullOrEmpty(report.McaHardwareSummary);
            if (manualPowerButton)
            {
                return null;
            }
        }

        report.ProbableCause = DiagnoseProbableCause(report);
        report.CompactSummary = BuildCompactSummary(report);
        return report;
    }

    public void WriteHeartbeat(
        string cpuModel,
        string cpuCodename,
        string gpuModel,
        string activeMode,
        string activeProfileName,
        string perCoreCoSummary,
        int manualFreqMHz,
        double manualVoltageV,
        double loadPct,
        double tempC,
        string vcoreDisplay,
        double clockMHz,
        string lastSmuCommand,
        int smuTimeouts,
        bool scanMonitors = false)
    {
        var monitors = scanMonitors
            ? DetectConflictingMonitors()
            : (_currentState?.ConflictingMonitors ?? new List<string>());

        var state = new BlackBoxSessionState
        {
            CleanExit = false,
            SessionId = _sessionId,
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            StartedAtUtc = _startedAtUtc,
            LastHeartbeatUtc = DateTime.UtcNow,
            SystemBootUtc = GetCurrentSystemBootUtc(),
            CpuModel = cpuModel,
            CpuCodename = cpuCodename,
            GpuModel = gpuModel,
            ActiveMode = activeMode,
            ActiveProfileName = activeProfileName,
            PerCoreCoSummary = perCoreCoSummary,
            ManualFreqMHz = manualFreqMHz,
            ManualVoltageV = manualVoltageV,
            LastLoadPct = Math.Round(loadPct, 1),
            LastTempC = Math.Round(tempC, 1),
            LastVcoreDisplay = vcoreDisplay,
            LastClockMHz = Math.Round(clockMHz, 0),
            LastSmuCommand = DiagnosticWatchdogService.SanitizeText(lastSmuCommand),
            SmuTimeouts = smuTimeouts,
            ConflictingMonitors = monitors
        };

        _currentState = state;
        WriteAtomic(state);
    }

    public void MarkCleanExit()
    {
        if (_currentState == null)
        {
            _currentState = new BlackBoxSessionState
            {
                CleanExit = true,
                SessionId = _sessionId,
                StartedAtUtc = _startedAtUtc,
                LastHeartbeatUtc = DateTime.UtcNow
            };
        }
        else
        {
            _currentState.CleanExit = true;
            _currentState.LastHeartbeatUtc = DateTime.UtcNow;
        }

        WriteAtomic(_currentState);
    }

    private void WriteAtomic(BlackBoxSessionState state)
    {
        lock (_fileLock)
        {
            try
            {
                string tmp = BlackBoxPath + ".tmp";
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, BlackBoxPath, overwrite: true);
            }
            catch { }
        }
    }

    public static List<string> DetectConflictingMonitors()
    {
        var found = new List<string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string name = p.ProcessName;
                    foreach (string known in KnownMonitorProcesses)
                    {
                        if (name.Contains(known.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) &&
                            !found.Contains(known, StringComparer.OrdinalIgnoreCase))
                        {
                            found.Add(known);
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return found;
    }

    public static string DecodeBugcheckCode(long code) => code switch
    {
        0 => "0x0 (Instant Silicon/C-State/Power Reset — no BSOD)",
        0x124 => "0x124 (WHEA_UNCORRECTABLE_ERROR — Hardware CPU/Cache/Fabric)",
        0x101 => "0x101 (CLOCK_WATCHDOG_TIMEOUT — Core Hang / Low Vcore)",
        0x9C => "0x9C (MACHINE_CHECK_EXCEPTION — Hardware Fault)",
        0x116 => "0x116 (VIDEO_TDR_FAILURE — GPU Driver Reset)",
        0x133 => "0x133 (DPC_WATCHDOG_VIOLATION)",
        0x1A => "0x1A (MEMORY_MANAGEMENT — RAM/DRAM Instability)",
        0x50 => "0x50 (PAGE_FAULT_IN_NONPAGED_AREA — RAM/Driver)",
        _ => $"0x{code:X}"
    };

    public static string DiagnoseProbableCause(HardRebootForensicReport report)
    {
        var prev = report.PreviousSession;
        bool hasNegativeCo = prev.PerCoreCoSummary.Contains('-');
        bool isManual = prev.ActiveMode.Contains("Manual", StringComparison.OrdinalIgnoreCase);

        if (report.KernelPower41Found && (report.KernelPower41BugcheckCode == 0x124 || report.KernelPower41BugcheckCode == 0x9C))
        {
            return "Errore hardware CPU/Cache/Infinity Fabric (KP41 0x124/0x9C): alleggerisci Curve Optimizer (+5) o aumenta Vcore/riduci clock.";
        }
        if (report.KernelPower41Found && report.KernelPower41BugcheckCode == 0x101)
        {
            return "Core bloccato per Vcore insufficiente (KP41 0x101 CLOCK_WATCHDOG_TIMEOUT): alza il Vcore o riduci il CO negativo.";
        }
        if (report.KernelPower41Found && report.KernelPower41BugcheckCode == 0x1A)
        {
            return "Instabilità memoria RAM/DRAM (KP41 0x1A MEMORY_MANAGEMENT): verifica timing/FCLK/VDIMM.";
        }
        if (!string.IsNullOrWhiteSpace(report.McaHardwareSummary))
        {
            return $"Errore hardware rilevato nei registri AMD MCA sopravvissuti al riavvio ({report.McaHardwareSummary}): instabilità CO/Vcore/Fabric.";
        }
        if (report.WasIdleCrash && isManual)
        {
            return $"Hard-reboot in IDLE in modalità Manual OC ({prev.ManualFreqMHz} MHz @ {prev.ManualVoltageV:F3}V): clock/Vcore fisso instabile o troppo aggressivo ai bassi carichi.";
        }
        if (report.WasIdleCrash && hasNegativeCo)
        {
            string conflictNote = prev.ConflictingMonitors.Count > 0
                ? $" (rilevate anche app monitoraggio concorrenti: {string.Join(", ", prev.ConflictingMonitors)})"
                : string.Empty;
            return $"Hard-reboot silenzioso in IDLE ({prev.LastLoadPct:F0}% carico, {prev.LastTempC:F0}°C) con CO negativo ({prev.PerCoreCoSummary}): tipico drop C-State/idle Ryzen — alleggerisci CO di +5 e imposta 'Power Supply Idle Control = Typical Current Idle' nel BIOS{conflictNote}.";
        }
        if (prev.ConflictingMonitors.Count > 0 || prev.SmuTimeouts > 0)
        {
            return $"Possibile conflitto polling SMU/PawnIO ({prev.SmuTimeouts} timeout; app concorrenti: {string.Join(", ", prev.ConflictingMonitors)}).";
        }
        return $"Riavvio imprevisto rilevato dalla Scatola Nera (Modalità={prev.ActiveMode}, Carico={prev.LastLoadPct:F0}%, Temp={prev.LastTempC:F0}°C, Ultimo SMU={prev.LastSmuCommand}).";
    }

    private static string BuildCompactSummary(HardRebootForensicReport report)
    {
        var prev = report.PreviousSession;
        string stateTag = report.WasIdleCrash ? "IDLE" : "LOAD";
        string kp41 = report.KernelPower41Found
            ? $"KP41={DecodeBugcheckCode(report.KernelPower41BugcheckCode)}"
            : "KP41=N/D";
        string e6008 = report.UnexpectedShutdown6008Utc.HasValue
            ? $"6008={report.UnexpectedShutdown6008Utc:HH:mm:ss}Z"
            : "6008=N/D";
        string dumps = report.RecentMinidumps.Count > 0
            ? $"Dumps={string.Join(",", report.RecentMinidumps)}"
            : "Dumps=0";
        string mca = !string.IsNullOrWhiteSpace(report.McaHardwareSummary)
            ? $" | MCA={report.McaHardwareSummary}"
            : string.Empty;
        string mons = prev.ConflictingMonitors.Count > 0
            ? $" | Monitors={string.Join(",", prev.ConflictingMonitors)}"
            : string.Empty;

        return $"[{stateTag} {prev.LastLoadPct:F0}% @ {prev.LastTempC:F0}°C, {prev.LastClockMHz:F0}MHz, {prev.LastVcoreDisplay}] " +
               $"Mode={prev.ActiveMode} ({prev.ActiveProfileName}) CO=[{prev.PerCoreCoSummary}] Manual={prev.ManualFreqMHz}MHz@{prev.ManualVoltageV:F3}V | " +
               $"LastSMU={prev.LastSmuCommand} | {kp41} | {e6008} | {dumps}{mca}{mons} | Cause: {report.ProbableCause}";
    }

    private static void QueryKernelPowerAndShutdownEvents(DateTime sinceUtc, HardRebootForensicReport report)
    {
        try
        {
            DateTime windowStart = sinceUtc.AddMinutes(-3);
            string startIso = windowStart.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string xpath = $"*[System[(EventID=41 or EventID=6008 or EventID=1001) and TimeCreated[@SystemTime>='{startIso}']]]";
            var query = new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);

            int checkedCount = 0;
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null && checkedCount < 25)
            {
                checkedCount++;
                using (rec)
                {
                    if (rec.Id == 41 && !report.KernelPower41Found &&
                        string.Equals(rec.ProviderName, "Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase))
                    {
                        report.KernelPower41Found = true;
                        report.KernelPower41TimeUtc = rec.TimeCreated?.ToUniversalTime();
                        ParseKernelPower41Xml(rec.ToXml(), report);
                    }
                    else if (rec.Id == 6008 && !report.UnexpectedShutdown6008Utc.HasValue)
                    {
                        report.UnexpectedShutdown6008Utc = rec.TimeCreated?.ToUniversalTime();
                    }
                    else if (rec.Id == 1001 && string.IsNullOrEmpty(report.BugCheck1001Summary) &&
                             (rec.ProviderName?.Contains("BugCheck", StringComparison.OrdinalIgnoreCase) == true ||
                              rec.ProviderName?.Contains("WER", StringComparison.OrdinalIgnoreCase) == true))
                    {
                        string msg = rec.FormatDescription() ?? string.Empty;
                        report.BugCheck1001Summary = DiagnosticWatchdogService.SanitizeText(
                            msg.Replace('\r', ' ').Replace('\n', ' ').Trim());
                        if (report.BugCheck1001Summary.Length > 200)
                            report.BugCheck1001Summary = report.BugCheck1001Summary[..200];
                    }
                }
            }
        }
        catch { }
    }

    public static void ParseKernelPower41Xml(string xml, HardRebootForensicReport report)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var data in doc.Descendants().Where(e => e.Name.LocalName == "Data"))
            {
                string? name = data.Attribute("Name")?.Value;
                string val = data.Value.Trim();
                if (string.Equals(name, "BugcheckCode", StringComparison.OrdinalIgnoreCase) && long.TryParse(val, out long bc))
                    report.KernelPower41BugcheckCode = bc;
                else if (string.Equals(name, "PowerButtonTimestamp", StringComparison.OrdinalIgnoreCase) && long.TryParse(val, out long pb))
                    report.KernelPower41PowerButtonTs = pb;
            }
        }
        catch { }
    }

    private static void ScanRecentMinidumps(DateTime sinceUtc, HardRebootForensicReport report)
    {
        try
        {
            string dumpDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
            if (!Directory.Exists(dumpDir)) return;
            DateTime cutoff = sinceUtc.AddMinutes(-3);
            foreach (string file in Directory.GetFiles(dumpDir, "*.dmp"))
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTimeUtc >= cutoff)
                {
                    report.RecentMinidumps.Add($"{fi.Name}({fi.Length / 1024}KB)");
                    if (report.RecentMinidumps.Count >= 4) break;
                }
            }
        }
        catch { }
    }
}
