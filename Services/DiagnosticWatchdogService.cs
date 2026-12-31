using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class DiagnosticLogEntry
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Severity { get; set; } = "INFO";
    public string Category { get; set; } = "INFO";
    public string Message { get; set; } = string.Empty;
}

public sealed class WatchdogIssueRecord
{
    public string Severity { get; set; } = "WARN"; // CRITICAL, ERROR, WARN
    public string Category { get; set; } = "GENERAL";
    public string Signature { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string StackPreview { get; set; } = string.Empty;
    public int Count { get; set; } = 1;
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

public sealed class WatchdogPerfMetrics
{
    public int TickCount { get; set; }
    public double AvgTickMs { get; set; }
    public double MaxTickMs { get; set; }
    public int SlowTickCount { get; set; }
    public long WorkingSetMb { get; set; }
    public int SessionDurationSec { get; set; }
}

public sealed class PendingCrashBreadcrumb
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string AppVersion { get; set; } = AutoUpdateService.GetCurrentAppVersion();
    public string Source { get; set; } = "UnhandledException";
    public string ExceptionType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string StackPreview { get; set; } = string.Empty;
    public string ActiveView { get; set; } = string.Empty;
}

public sealed class DiagnosticSnapshotReport
{
    public string TicketId { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public bool IsDeltaBatch { get; set; }
    public string AnonymousClientId { get; set; } = string.Empty;
    public string BuildChannel { get; set; } = "STABLE";
    public string AppVersion { get; set; } = AutoUpdateService.GetCurrentAppVersion();
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string OsVersion { get; set; } = Environment.OSVersion.VersionString;
    public string DotNetVersion { get; set; } = Environment.Version.ToString();
    public string CpuModel { get; set; } = string.Empty;
    public string CpuCodename { get; set; } = string.Empty;
    public int PhysicalCores { get; set; }
    public int LogicalThreads { get; set; }
    public string GpuModel { get; set; } = string.Empty;
    public string GpuVendor { get; set; } = string.Empty;
    public bool GpuSupported { get; set; }
    public bool IsAdmin { get; set; }
    public bool PawnIoInstalled { get; set; }
    public bool ZenStatesLoaded { get; set; }
    public bool SmuLiveReady { get; set; }
    public int SmuTimeouts { get; set; }
    public int SmuPipeRecoveries { get; set; }
    public string SmuStatus { get; set; } = string.Empty;
    public string SmuRawDump { get; set; } = string.Empty;
    public string LastLiveVcore { get; set; } = string.Empty;
    public string LastLiveTemp { get; set; } = string.Empty;
    public string RadeonLearnedSummary { get; set; } = string.Empty;
    public WatchdogPerfMetrics Perf { get; set; } = new();
    public List<WatchdogIssueRecord> Issues { get; set; } = new();
    public List<DiagnosticLogEntry> RecentEvents { get; set; } = new();
}

/// <summary>
/// Advanced Fleet Diagnostic &amp; Performance Watchdog (v5.1.14):
/// - Continuously tracks unhandled crashes (with disk breadcrumb for next-boot auto-report),
///   UI/telemetry tick latency (stutter detection >250ms), SMU IPC timeouts/recoveries/write rejections,
///   SVI2/VID anomalies, ADLX GPU errors, and WHEA/TDR crash-guard events.
/// - Deduplicates issues by normalized fingerprint and automatically ingests strictly anonymized
///   digests into the centralized /watchdog/ingest feed (1 single permanent /watchdog/feed link!).
/// - ZERO PII: strips usernames, hostnames, serials, and private cloud endpoints from all outputs.
/// </summary>
public sealed class DiagnosticWatchdogService
{
    private const int MaxMemoryEvents = 300;
    private const int MaxTrackedIssues = 50;
    private const long MaxLogBytes = 512 * 1024;
    private const double SlowTickThresholdMs = 250.0;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex WorkersDevRegex = new(@"(?:https?://)?[a-z0-9._-]+\.workers\.dev(?::\d+)?(?:/[^\s""')>]*)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LocalSourceRootRegex = new(@"[A-Za-z]:\\[^:\r\n""']*\\RyzenTuner\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly DateTime _sessionStartUtc = DateTime.UtcNow;
    private readonly List<DiagnosticLogEntry> _events = new();
    private readonly Dictionary<string, WatchdogIssueRecord> _issuesBySignature = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastLoggedByKey = new(StringComparer.OrdinalIgnoreCase);

    private int _tickCount;
    private double _tickSumMs;
    private double _tickMaxMs;
    private int _slowTickCount;
    private int _unflushedIssueEvents;
    private int _autoUploadsThisSession;
    private int _batchSequence;
    private int _flushedSlowTickCount;
    private int _flushedSmuTimeouts;
    private readonly Dictionary<string, int> _flushedIssueCountsBySig = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastUploadUtc = DateTime.MinValue;
    private bool _sentHealthyHeartbeat;

    public string LogsDirectory { get; }
    public string LogFilePath { get; }
    public string PendingCrashPath { get; }
    public string AnonymousClientId { get; }
    public string BuildChannel { get; }
    public bool IsTestChannel => string.Equals(BuildChannel, "TEST", StringComparison.OrdinalIgnoreCase);
    public bool HasRecoveredPendingCrash { get; private set; }

    public static string DetectBuildChannel(string? appBaseDir = null)
    {
        try
        {
            string baseDir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
            string markerPath = Path.Combine(baseDir, "build_channel.txt");
            if (File.Exists(markerPath))
            {
                string raw = File.ReadAllText(markerPath).Trim();
                if (raw.Equals("TEST", StringComparison.OrdinalIgnoreCase))
                    return "TEST";
            }
        }
        catch { }
        return "STABLE";
    }

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"RyzenTuner-Watchdog/{AutoUpdateService.GetCurrentAppVersion()}");
        return c;
    }

    public DiagnosticWatchdogService(string? customLogsDirectory = null, string? buildChannelOverride = null)
    {
        BuildChannel = string.IsNullOrWhiteSpace(buildChannelOverride)
            ? DetectBuildChannel()
            : (buildChannelOverride.Trim().Equals("TEST", StringComparison.OrdinalIgnoreCase) ? "TEST" : "STABLE");
        LogsDirectory = string.IsNullOrWhiteSpace(customLogsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner", "Logs")
            : customLogsDirectory;
        LogFilePath = Path.Combine(LogsDirectory, "watchdog.log");
        PendingCrashPath = Path.Combine(LogsDirectory, "pending_crash.json");
        try { Directory.CreateDirectory(LogsDirectory); } catch { }
        AnonymousClientId = LoadOrCreateAnonymousClientId(LogsDirectory);
    }

    private static string LoadOrCreateAnonymousClientId(string logsDir)
    {
        try
        {
            string idPath = Path.Combine(logsDir, "anon_id.txt");
            if (File.Exists(idPath))
            {
                string existing = File.ReadAllText(idPath).Trim();
                if (existing.Length == 8 && existing.All(c => Uri.IsHexDigit(c)))
                    return existing.ToUpperInvariant();
            }

            byte[] randomBytes = RandomNumberGenerator.GetBytes(16);
            byte[] hash = SHA256.HashData(randomBytes);
            string id = Convert.ToHexString(hash)[..8];
            File.WriteAllText(idPath, id);
            return id;
        }
        catch
        {
            return Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        }
    }

    public static string GenerateTicketId()
        => "RT-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    public static string? ResolveDiagUrl(string? collectorUrl = null)
        => ResolveWorkerRoute(collectorUrl, "/diag");

    public static string? ResolveWatchdogIngestUrl(string? collectorUrl = null)
        => ResolveWorkerRoute(collectorUrl, "/watchdog/ingest");

    private static string? ResolveWorkerRoute(string? collectorUrl, string route)
    {
        string baseUrl = string.IsNullOrWhiteSpace(collectorUrl)
            ? CloudFleetService.DefaultCollectorUrl
            : collectorUrl.Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        string authority = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return $"{authority}{route}";
    }

    /// <summary>
    /// Called synchronously from App.xaml.cs global exception handlers (UI, AppDomain, UnobservedTask)
    /// so crashes are persisted safely to disk and auto-uploaded to the centralized feed on next launch.
    /// </summary>
    public static void RecordUnhandledCrash(string source, Exception ex, string? activeView = null, string? customLogsDirectory = null)
    {
        try
        {
            string logsDir = string.IsNullOrWhiteSpace(customLogsDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner", "Logs")
                : customLogsDirectory;
            Directory.CreateDirectory(logsDir);

            var baseEx = ex.GetBaseException();
            var crumb = new PendingCrashBreadcrumb
            {
                TimestampUtc = DateTime.UtcNow,
                AppVersion = AutoUpdateService.GetCurrentAppVersion(),
                Source = string.IsNullOrWhiteSpace(source) ? "UnhandledException" : source,
                ExceptionType = baseEx.GetType().Name,
                Message = SanitizeText(baseEx.Message),
                StackPreview = ExtractSanitizedStackPreview(ex),
                ActiveView = activeView ?? string.Empty
            };

            string pendingPath = Path.Combine(logsDir, "pending_crash.json");
            File.WriteAllText(pendingPath, JsonSerializer.Serialize(crumb, JsonOptions));

            string logPath = Path.Combine(logsDir, "watchdog.log");
            File.AppendAllText(logPath, $"[{crumb.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [CRITICAL] [CRASH] {crumb.Source} | {crumb.ExceptionType}: {crumb.Message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// Consumes any crash breadcrumb left by a previous session and promotes it into a CRITICAL issue
    /// ready for immediate automatic upload.
    /// </summary>
    public bool ConsumePendingCrash()
    {
        try
        {
            if (!File.Exists(PendingCrashPath)) return false;
            string json = File.ReadAllText(PendingCrashPath);
            var crumb = JsonSerializer.Deserialize<PendingCrashBreadcrumb>(json, JsonOptions);
            try { File.Delete(PendingCrashPath); } catch { }
            if (crumb == null) return false;

            string sig = $"CRASH:{crumb.ExceptionType}@{crumb.Source}";
            string msg = $"[v{crumb.AppVersion}] {crumb.Source} ({crumb.ExceptionType}): {crumb.Message}" +
                         (string.IsNullOrWhiteSpace(crumb.ActiveView) ? "" : $" [View={crumb.ActiveView}]");
            RecordIssue("CRITICAL", "CRASH", sig, msg, crumb.StackPreview);
            HasRecoveredPendingCrash = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void RecordHardRebootForensics(HardRebootForensicReport report)
    {
        string stateTag = report.WasIdleCrash ? "IDLE" : "LOAD";
        string sig = report.KernelPower41Found
            ? $"HARD_REBOOT:{stateTag}:KP41_0x{report.KernelPower41BugcheckCode:X}"
            : $"HARD_REBOOT:{stateTag}:SILENT";
        RecordIssue("CRITICAL", "HARD_REBOOT", sig, report.CompactSummary, stackPreview: report.BugCheck1001Summary);
        HasRecoveredPendingCrash = true;
    }

    public void RecordTickPerformance(double elapsedMs)
    {
        if (double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs) || elapsedMs < 0) return;

        bool slow = false;
        lock (_lock)
        {
            _tickCount++;
            _tickSumMs += elapsedMs;
            if (elapsedMs > _tickMaxMs) _tickMaxMs = elapsedMs;
            if (elapsedMs >= SlowTickThresholdMs)
            {
                _slowTickCount++;
                slow = true;
            }
        }

        if (slow)
        {
            RecordIssue(
                severity: elapsedMs >= 1000.0 ? "ERROR" : "WARN",
                category: "PERF_STUTTER",
                signature: elapsedMs >= 1000.0 ? "PERF:UI_FREEZE_1000MS" : "PERF:SLOW_TICK_250MS",
                message: $"SampleTelemetry slow tick: {elapsedMs:F0} ms (max={_tickMaxMs:F0} ms, slowTicks={_slowTickCount})",
                minIntervalSeconds: 60);
        }
    }

    public void Record(string category, string message, int minIntervalSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string cat = string.IsNullOrWhiteSpace(category) ? "INFO" : category.Trim().ToUpperInvariant();
        string sev = InferSeverity(cat, message);

        if (sev != "INFO")
        {
            string sig = BuildFingerprint(cat, message);
            RecordIssue(sev, cat, sig, message, stackPreview: null, minIntervalSeconds: minIntervalSeconds);
            return;
        }

        AppendEventInternal("INFO", cat, SanitizeText(message), minIntervalSeconds);
    }

    public void RecordIssue(
        string severity,
        string category,
        string signature,
        string message,
        string? stackPreview = null,
        int minIntervalSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string sev = string.IsNullOrWhiteSpace(severity) ? "WARN" : severity.Trim().ToUpperInvariant();
        string cat = string.IsNullOrWhiteSpace(category) ? "GENERAL" : category.Trim().ToUpperInvariant();
        string cleanMsg = SanitizeText(message);
        string cleanStack = string.IsNullOrWhiteSpace(stackPreview) ? string.Empty : SanitizeText(stackPreview);
        string sig = string.IsNullOrWhiteSpace(signature) ? BuildFingerprint(cat, cleanMsg) : SanitizeText(signature);

        if (!AppendEventInternal(sev, cat, cleanMsg, minIntervalSeconds))
            return;

        lock (_lock)
        {
            if (_issuesBySignature.TryGetValue(sig, out var existing))
            {
                existing.Count++;
                existing.LastSeenUtc = DateTime.UtcNow;
                existing.Message = cleanMsg;
                if (!string.IsNullOrEmpty(cleanStack)) existing.StackPreview = cleanStack;
                if (SeverityRank(sev) > SeverityRank(existing.Severity)) existing.Severity = sev;
            }
            else if (_issuesBySignature.Count < MaxTrackedIssues)
            {
                _issuesBySignature[sig] = new WatchdogIssueRecord
                {
                    Severity = sev,
                    Category = cat,
                    Signature = sig,
                    Message = cleanMsg,
                    StackPreview = cleanStack,
                    Count = 1,
                    FirstSeenUtc = DateTime.UtcNow,
                    LastSeenUtc = DateTime.UtcNow
                };
            }

            _unflushedIssueEvents++;
        }
    }

    private bool AppendEventInternal(string severity, string category, string cleanMsg, int minIntervalSeconds)
    {
        lock (_lock)
        {
            if (minIntervalSeconds > 0)
            {
                string key = $"{category}:{cleanMsg}";
                if (_lastLoggedByKey.TryGetValue(key, out DateTime prev) &&
                    (DateTime.UtcNow - prev).TotalSeconds < minIntervalSeconds)
                {
                    return false;
                }
                _lastLoggedByKey[key] = DateTime.UtcNow;
            }

            var entry = new DiagnosticLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Severity = severity,
                Category = category,
                Message = cleanMsg
            };

            _events.Add(entry);
            if (_events.Count > MaxMemoryEvents)
            {
                _events.RemoveAt(0);
            }

            try
            {
                if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > MaxLogBytes)
                {
                    string prevPath = LogFilePath + ".old";
                    if (File.Exists(prevPath)) File.Delete(prevPath);
                    File.Move(LogFilePath, prevPath);
                }
                File.AppendAllText(LogFilePath, $"[{entry.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [{severity}] [{category}] {cleanMsg}{Environment.NewLine}");
            }
            catch { }

            return true;
        }
    }

    public bool ShouldAutoFlushNow()
    {
        lock (_lock)
        {
            int maxUploads = IsTestChannel ? 16 : 6;
            if (_autoUploadsThisSession >= maxUploads) return false;
            double secsSinceLast = (DateTime.UtcNow - _lastUploadUtc).TotalSeconds;
            double sessionSecs = (DateTime.UtcNow - _sessionStartUtc).TotalSeconds;

            // 1. Immediate flush for a recovered crash breadcrumb (once app has booted ~5s)
            if (HasRecoveredPendingCrash && _unflushedIssueEvents > 0 && sessionSecs >= 5.0 && secsSinceLast >= 30.0)
                return true;

            // 2. Auto-flush when new issues/errors occurred (TEST build: 20s debounce; STABLE: 180s debounce)
            double issueDebounceSec = IsTestChannel ? 20.0 : 180.0;
            if (_unflushedIssueEvents > 0 && secsSinceLast >= issueDebounceSec)
                return true;

            // 3. One clean healthy heartbeat so we also track working hardware & tick latency (TEST: 15s, STABLE: 45s)
            double heartbeatSec = IsTestChannel ? 15.0 : 45.0;
            int minTicks = IsTestChannel ? 4 : 10;
            if (!_sentHealthyHeartbeat && sessionSecs >= heartbeatSec && _tickCount >= minTicks)
                return true;

            return false;
        }
    }

    public WatchdogPerfMetrics GetPerfSnapshot()
    {
        long memMb = 0;
        try { memMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024); } catch { }

        lock (_lock)
        {
            return new WatchdogPerfMetrics
            {
                TickCount = _tickCount,
                AvgTickMs = _tickCount > 0 ? Math.Round(_tickSumMs / _tickCount, 1) : 0,
                MaxTickMs = Math.Round(_tickMaxMs, 1),
                SlowTickCount = _slowTickCount,
                WorkingSetMb = memMb,
                SessionDurationSec = (int)Math.Max(0, (DateTime.UtcNow - _sessionStartUtc).TotalSeconds)
            };
        }
    }

    public string GetLiveHealthSummary()
    {
        var perf = GetPerfSnapshot();
        int totalIssues;
        int criticalOrErr;
        lock (_lock)
        {
            totalIssues = _issuesBySignature.Count;
            criticalOrErr = _issuesBySignature.Values.Count(i => i.Severity == "CRITICAL" || i.Severity == "ERROR");
        }

        string issuePart = criticalOrErr > 0
            ? $"⚠ {criticalOrErr} errori critici ({totalIssues} anomalie totali)"
            : (totalIssues > 0 ? $"ℹ {totalIssues} avvisi minori" : "✓ 0 errori rilevati");

        return $"{issuePart}  •  Tick UI medio: {perf.AvgTickMs:F1} ms (max {perf.MaxTickMs:F0} ms, lenti: {perf.SlowTickCount})  •  RAM: {perf.WorkingSetMb} MB";
    }

    public List<DiagnosticLogEntry> GetRecentEvents()
    {
        lock (_lock)
        {
            return _events.ToList();
        }
    }

    public List<WatchdogIssueRecord> GetTrackedIssues()
    {
        lock (_lock)
        {
            return _issuesBySignature.Values
                .OrderByDescending(i => SeverityRank(i.Severity))
                .ThenByDescending(i => i.Count)
                .ToList();
        }
    }

    public DiagnosticSnapshotReport BuildSnapshot(
        CpuTopologyInfo topology,
        RyzenSmuBridge smuBridge,
        RadeonGpuInfo gpu,
        string liveVcoreDisplay,
        string liveTempDisplay,
        string radeonLearnedSummary,
        string? ticketId = null,
        NvidiaGpuInfo? nvidiaGpu = null)
    {
        string rawDump = string.Empty;
        try { rawDump = smuBridge.ReadRawSmuDiagnostics(); } catch (Exception ex) { rawDump = "ERR:" + ex.Message; }

        bool useNvidia = !gpu.Safety.IsSupported && nvidiaGpu is { IsNvmlAvailable: true };
        string gpuModel = useNvidia ? nvidiaGpu!.AdapterName : gpu.AdapterName;
        string gpuVendor = useNvidia ? "NVIDIA" : gpu.VendorName;
        bool gpuSupported = useNvidia ? nvidiaGpu!.Safety.IsSupported : gpu.Safety.IsSupported;
        string ver = AutoUpdateService.GetCurrentAppVersion();
        string taggedVer = IsTestChannel ? $"{ver}-TEST" : ver;

        return new DiagnosticSnapshotReport
        {
            TicketId = string.IsNullOrWhiteSpace(ticketId) ? GenerateTicketId() : ticketId,
            AnonymousClientId = AnonymousClientId,
            BuildChannel = BuildChannel,
            AppVersion = taggedVer,
            GeneratedAtUtc = DateTime.UtcNow,
            CpuModel = topology.ProcessorName,
            CpuCodename = topology.SafetyEnvelope.Codename,
            PhysicalCores = topology.PhysicalCores,
            LogicalThreads = topology.LogicalProcessors,
            GpuModel = gpuModel,
            GpuVendor = gpuVendor,
            GpuSupported = gpuSupported,
            IsAdmin = smuBridge.IsRunningAsAdmin,
            PawnIoInstalled = smuBridge.PawnIoDriverInstalled,
            ZenStatesLoaded = smuBridge.ZenStatesCoreLoaded,
            SmuLiveReady = smuBridge.LiveSmuWriteReady,
            SmuTimeouts = smuBridge.TotalSensorTimeouts,
            SmuPipeRecoveries = smuBridge.TotalPipeRecoveries,
            SmuStatus = SanitizeText(smuBridge.StatusSummary),
            SmuRawDump = SanitizeText(rawDump),
            LastLiveVcore = liveVcoreDisplay,
            LastLiveTemp = liveTempDisplay,
            RadeonLearnedSummary = radeonLearnedSummary,
            Perf = GetPerfSnapshot(),
            Issues = GetTrackedIssues(),
            RecentEvents = GetRecentEvents()
        };
    }

    public string ExportDiagnosticBundleZip(string outputZipPath, DiagnosticSnapshotReport snapshot)
    {
        string? parent = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (File.Exists(outputZipPath)) File.Delete(outputZipPath);

        using var fs = File.Create(outputZipPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteTextEntry(zip, "system_diagnostics.json", JsonSerializer.Serialize(snapshot, JsonOptions));

        var rawSb = new StringBuilder();
        rawSb.AppendLine($"App: RyzenTuner v{snapshot.AppVersion} | Client: {snapshot.AnonymousClientId} | OS: {snapshot.OsVersion} | .NET: {snapshot.DotNetVersion}");
        rawSb.AppendLine($"CPU: {snapshot.CpuModel} ({snapshot.CpuCodename}, {snapshot.PhysicalCores}C/{snapshot.LogicalThreads}T)");
        rawSb.AppendLine($"GPU: {snapshot.GpuModel} ({snapshot.GpuVendor}, Supported={snapshot.GpuSupported})");
        rawSb.AppendLine($"Admin={snapshot.IsAdmin} | PawnIO={snapshot.PawnIoInstalled} | ZenStates={snapshot.ZenStatesLoaded} | SmuLive={snapshot.SmuLiveReady}");
        rawSb.AppendLine($"SMU Timeouts={snapshot.SmuTimeouts} | Recoveries={snapshot.SmuPipeRecoveries}");
        rawSb.AppendLine($"Perf: Ticks={snapshot.Perf.TickCount}, Avg={snapshot.Perf.AvgTickMs:F1}ms, Max={snapshot.Perf.MaxTickMs:F1}ms, Slow={snapshot.Perf.SlowTickCount}, RAM={snapshot.Perf.WorkingSetMb}MB");
        rawSb.AppendLine($"LastVcore={snapshot.LastLiveVcore} | LastTemp={snapshot.LastLiveTemp}");
        rawSb.AppendLine($"RadeonAI: {snapshot.RadeonLearnedSummary}");
        if (snapshot.Issues.Count > 0)
        {
            rawSb.AppendLine();
            rawSb.AppendLine("=== TRACKED ISSUES & ANOMALIES ===");
            foreach (var iss in snapshot.Issues)
            {
                rawSb.AppendLine($"[{iss.Severity}] ({iss.Count}x) {iss.Signature}: {iss.Message}");
                if (!string.IsNullOrWhiteSpace(iss.StackPreview))
                    rawSb.AppendLine("  Stack: " + iss.StackPreview.Replace("\n", " | "));
            }
        }
        rawSb.AppendLine();
        rawSb.AppendLine("=== RAW SMU / PM TABLE / SVI2 / VID DUMP ===");
        rawSb.AppendLine(snapshot.SmuRawDump.Replace(";", Environment.NewLine));
        WriteTextEntry(zip, "smu_raw_dump.txt", rawSb.ToString());

        lock (_lock)
        {
            var logSb = new StringBuilder();
            foreach (var e in _events)
            {
                logSb.AppendLine($"[{e.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [{e.Severity}] [{e.Category}] {e.Message}");
            }
            WriteTextEntry(zip, "watchdog.log", logSb.ToString());
        }

        return outputZipPath;
    }

    /// <summary>
    /// P2-05: Converts a cumulative snapshot into an idempotent delta upload batch containing ONLY
    /// newly accrued issue counts, slow ticks, and SMU timeouts since the last acknowledged upload,
    /// stamped with a unique BatchId so Cloudflare Worker retries never double-count metrics.
    /// Returns both the delta payload and the exact unflushed event watermark captured under lock.
    /// </summary>
    public (DiagnosticSnapshotReport DeltaSnapshot, int UnflushedWatermark) PrepareDeltaUploadSnapshot(DiagnosticSnapshotReport fullSnapshot)
    {
        lock (_lock)
        {
            int seq = ++_batchSequence;
            string batchId = $"{AnonymousClientId}-{seq}-{Guid.NewGuid().ToString("N")[..8]}";
            int unflushedWatermark = _unflushedIssueEvents;

            var deltaIssues = new List<WatchdogIssueRecord>();
            foreach (var iss in fullSnapshot.Issues)
            {
                _flushedIssueCountsBySig.TryGetValue(iss.Signature, out int prevFlushed);
                int deltaCount = Math.Max(0, iss.Count - prevFlushed);
                if (deltaCount <= 0) continue;
                deltaIssues.Add(new WatchdogIssueRecord
                {
                    Severity = iss.Severity,
                    Category = iss.Category,
                    Signature = iss.Signature,
                    Message = iss.Message,
                    StackPreview = iss.StackPreview,
                    Count = deltaCount,
                    FirstSeenUtc = iss.FirstSeenUtc,
                    LastSeenUtc = iss.LastSeenUtc
                });
            }

            int deltaSlowTicks = Math.Max(0, fullSnapshot.Perf.SlowTickCount - _flushedSlowTickCount);
            int deltaSmuTimeouts = Math.Max(0, fullSnapshot.SmuTimeouts - _flushedSmuTimeouts);

            var delta = new DiagnosticSnapshotReport
            {
                TicketId = fullSnapshot.TicketId,
                BatchId = batchId,
                IsDeltaBatch = true,
                AnonymousClientId = fullSnapshot.AnonymousClientId,
                BuildChannel = fullSnapshot.BuildChannel,
                AppVersion = fullSnapshot.AppVersion,
                GeneratedAtUtc = fullSnapshot.GeneratedAtUtc,
                OsVersion = fullSnapshot.OsVersion,
                DotNetVersion = fullSnapshot.DotNetVersion,
                CpuModel = fullSnapshot.CpuModel,
                CpuCodename = fullSnapshot.CpuCodename,
                PhysicalCores = fullSnapshot.PhysicalCores,
                LogicalThreads = fullSnapshot.LogicalThreads,
                GpuModel = fullSnapshot.GpuModel,
                GpuVendor = fullSnapshot.GpuVendor,
                GpuSupported = fullSnapshot.GpuSupported,
                IsAdmin = fullSnapshot.IsAdmin,
                PawnIoInstalled = fullSnapshot.PawnIoInstalled,
                ZenStatesLoaded = fullSnapshot.ZenStatesLoaded,
                SmuLiveReady = fullSnapshot.SmuLiveReady,
                SmuTimeouts = deltaSmuTimeouts,
                SmuPipeRecoveries = fullSnapshot.SmuPipeRecoveries,
                SmuStatus = fullSnapshot.SmuStatus,
                SmuRawDump = fullSnapshot.SmuRawDump,
                LastLiveVcore = fullSnapshot.LastLiveVcore,
                LastLiveTemp = fullSnapshot.LastLiveTemp,
                RadeonLearnedSummary = fullSnapshot.RadeonLearnedSummary,
                Perf = new WatchdogPerfMetrics
                {
                    TickCount = fullSnapshot.Perf.TickCount,
                    AvgTickMs = fullSnapshot.Perf.AvgTickMs,
                    MaxTickMs = fullSnapshot.Perf.MaxTickMs,
                    SlowTickCount = deltaSlowTicks,
                    WorkingSetMb = fullSnapshot.Perf.WorkingSetMb,
                    SessionDurationSec = fullSnapshot.Perf.SessionDurationSec
                },
                Issues = deltaIssues,
                RecentEvents = fullSnapshot.RecentEvents
            };

            return (delta, unflushedWatermark);
        }
    }

    /// <summary>
    /// P2-05: Advances flushed delta cursors ONLY after an HTTP 2xx acknowledgement and subtracts
    /// only the events present before upload so concurrent issues raised mid-flight are NEVER dropped.
    /// </summary>
    public void AcknowledgeUploadedBatch(DiagnosticSnapshotReport uploadedDelta, int unflushedWatermark, bool isAutoFlush)
    {
        lock (_lock)
        {
            _lastUploadUtc = DateTime.UtcNow;
            _unflushedIssueEvents = Math.Max(0, _unflushedIssueEvents - Math.Max(0, unflushedWatermark));
            _sentHealthyHeartbeat = true;
            if (_unflushedIssueEvents == 0)
            {
                HasRecoveredPendingCrash = false;
            }
            if (isAutoFlush) _autoUploadsThisSession++;

            _flushedSlowTickCount += Math.Max(0, uploadedDelta.Perf.SlowTickCount);
            _flushedSmuTimeouts += Math.Max(0, uploadedDelta.SmuTimeouts);
            foreach (var iss in uploadedDelta.Issues)
            {
                _flushedIssueCountsBySig.TryGetValue(iss.Signature, out int prev);
                _flushedIssueCountsBySig[iss.Signature] = prev + Math.Max(0, iss.Count);
            }
        }
    }

    public int PendingUnflushedIssueEvents
    {
        get { lock (_lock) { return _unflushedIssueEvents; } }
    }

    /// <summary>
    /// Pushes anonymized error, performance &amp; hardware telemetry to the centralized /watchdog/ingest
    /// aggregator (so ALL PCs feed 1 single permanent /watchdog/feed report without Ticket IDs).
    /// </summary>
    public async Task<(bool Success, string Message)> IngestToCloudFeedAsync(
        DiagnosticSnapshotReport snapshot,
        bool isAutoFlush = false,
        string? customCollectorUrl = null)
    {
        string? url = ResolveWatchdogIngestUrl(customCollectorUrl);
        if (url == null)
        {
            return (false, "Endpoint telemetria non disponibile.");
        }

        var (payload, unflushedWatermark) = snapshot.IsDeltaBatch
            ? (snapshot, PendingUnflushedIssueEvents)
            : PrepareDeltaUploadSnapshot(snapshot);

        try
        {
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                AcknowledgeUploadedBatch(payload, unflushedWatermark, isAutoFlush);

                return (true, isAutoFlush
                    ? $"✓ Watchdog sincronizzato in automatico ({DateTime.Now:HH:mm}) — {payload.Issues.Count} anomalie delta, tick medio {payload.Perf.AvgTickMs:F1} ms."
                    : $"✓ Telemetria Watchdog inviata al feed centrale ({payload.Issues.Count} anomalie delta, tick medio {payload.Perf.AvgTickMs:F1} ms).");
            }

            return (false, $"Feed cloud non ancora aggiornato (HTTP {(int)resp.StatusCode}). Puoi comunque usare 'Esporta Log (.zip)'.");
        }
        catch
        {
            return (false, "Invio cloud rimandato (offline o firewall). I log restano salvati in locale.");
        }
    }

    public async Task<(bool Success, string TicketId, string Message)> UploadAnonymousDiagnosticAsync(
        DiagnosticSnapshotReport snapshot,
        string? customCollectorUrl = null)
    {
        var (ok, msg) = await IngestToCloudFeedAsync(snapshot, isAutoFlush: false, customCollectorUrl: customCollectorUrl).ConfigureAwait(false);
        return (ok, snapshot.TicketId, msg);
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static string InferSeverity(string category, string message)
    {
        string m = message.ToUpperInvariant();
        if (category == "CRASH" || category == "FATAL") return "CRITICAL";
        if (category is "GPU_TDR" or "CPU_WHEA" or "GPU_ADLX" or "SMU_EXIT") return "ERROR";
        if (category == "SMU_WRITE" && (m.Contains("ERR|") || m.Contains("REJECTED") || m.Contains("NULL") || m.Contains("TIMEOUT"))) return "ERROR";
        if (category is "SMU_TIMEOUT" or "SMU_RECOVER" or "SMU_MISS" or "VOLT_ANOMALY" or "VOLT" or "PERF_STUTTER") return "WARN";
        if (m.Contains("ERR|") || m.Contains("EXCEPTION") || m.Contains("FALLIT")) return "ERROR";
        return "INFO";
    }

    public static string BuildFingerprint(string category, string message)
    {
        string normalized = Regex.Replace(message, @"\b\d+(?:[.,]\d+)?\b", "#");
        normalized = Regex.Replace(normalized, @"0x[0-9a-fA-F]+", "0x#");
        normalized = normalized.Trim();
        if (normalized.Length > 84) normalized = normalized[..84];
        return $"{category}:{normalized}";
    }

    private static int SeverityRank(string sev) => sev switch
    {
        "CRITICAL" => 3,
        "ERROR" => 2,
        "WARN" => 1,
        _ => 0
    };

    private static string ExtractSanitizedStackPreview(Exception ex)
    {
        string raw = ex.ToString();
        var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                       .Take(7)
                       .Select(l => SanitizeText(l.Trim()));
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Strips any private worker URL, *.workers.dev host, Windows username, or machine name before saving/uploading.
    /// </summary>
    public static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Replace(CloudFleetService.DefaultCollectorUrl, "[cloud]");
        s = WorkersDevRegex.Replace(s, "[cloud]");
        s = LocalSourceRootRegex.Replace(s, "<src>\\");
        string user = Environment.UserName;
        if (!string.IsNullOrEmpty(user) && user.Length >= 3)
        {
            s = s.Replace($"\\Users\\{user}\\", "\\Users\\<user>\\", StringComparison.OrdinalIgnoreCase);
            s = s.Replace($"/Users/{user}/", "/Users/<user>/", StringComparison.OrdinalIgnoreCase);
            s = Regex.Replace(s, $@"\b{Regex.Escape(user)}\b", "<user>", RegexOptions.IgnoreCase);
        }
        string host = Environment.MachineName;
        if (!string.IsNullOrEmpty(host) && host.Length >= 4)
        {
            s = s.Replace(host, "<pc>", StringComparison.OrdinalIgnoreCase);
        }
        return s;
    }
}
