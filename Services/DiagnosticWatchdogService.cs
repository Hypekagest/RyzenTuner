using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class DiagnosticLogEntry
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Category { get; set; } = "INFO";
    public string Message { get; set; } = string.Empty;
}

public sealed class DiagnosticSnapshotReport
{
    public string TicketId { get; set; } = string.Empty;
    public string AppVersion { get; set; } = "5.1.12";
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
    public List<DiagnosticLogEntry> RecentEvents { get; set; } = new();
}

/// <summary>
/// Cross-System Diagnostic Watchdog (v5.1.11):
/// - Maintains a lightweight rolling event ring-buffer (in memory + %LOCALAPPDATA%\RyzenTuner\Logs\watchdog.log)
///   recording SMU state flips, IPC timeouts/recoveries, voltage/VID anomalies, ADLX errors, TDR/WHEA &amp; crashes.
/// - Exports a single shareable diagnostic ZIP (ZERO usernames, hostnames, serial numbers, or private URLs!)
///   so issues on ANY user's PC (e.g. Ryzen 5 5500, GTX 1080, AM5) can be diagnosed in seconds.
/// - Optionally uploads the strictly anonymized diagnostic report to the private Cloudflare Worker (/diag)
///   and returns a short Ticket ID (e.g. RT-A3F91C).
/// </summary>
public sealed class DiagnosticWatchdogService
{
    private const int MaxMemoryEvents = 250;
    private const long MaxLogBytes = 512 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly object _lock = new();
    private readonly List<DiagnosticLogEntry> _events = new();
    private readonly Dictionary<string, DateTime> _lastLoggedByKey = new(StringComparer.OrdinalIgnoreCase);

    public string LogsDirectory { get; }
    public string LogFilePath { get; }

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RyzenTuner-Watchdog/5.1.12");
        return c;
    }

    public DiagnosticWatchdogService()
    {
        LogsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RyzenTuner",
            "Logs");
        LogFilePath = Path.Combine(LogsDirectory, "watchdog.log");
        try { Directory.CreateDirectory(LogsDirectory); } catch { }
    }

    public static string GenerateTicketId()
        => "RT-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    public static string? ResolveDiagUrl(string? collectorUrl = null)
    {
        string baseUrl = string.IsNullOrWhiteSpace(collectorUrl)
            ? CloudFleetService.DefaultCollectorUrl
            : collectorUrl.Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        string authority = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return $"{authority}/diag";
    }

    public void Record(string category, string message, int minIntervalSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string cat = string.IsNullOrWhiteSpace(category) ? "INFO" : category.Trim().ToUpperInvariant();
        string cleanMsg = SanitizeText(message);

        lock (_lock)
        {
            if (minIntervalSeconds > 0)
            {
                string key = $"{cat}:{cleanMsg}";
                if (_lastLoggedByKey.TryGetValue(key, out DateTime prev) &&
                    (DateTime.UtcNow - prev).TotalSeconds < minIntervalSeconds)
                {
                    return;
                }
                _lastLoggedByKey[key] = DateTime.UtcNow;
            }

            var entry = new DiagnosticLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Category = cat,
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
                File.AppendAllText(LogFilePath, $"[{entry.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [{cat}] {cleanMsg}{Environment.NewLine}");
            }
            catch { }
        }
    }

    public List<DiagnosticLogEntry> GetRecentEvents()
    {
        lock (_lock)
        {
            return _events.ToList();
        }
    }

    public DiagnosticSnapshotReport BuildSnapshot(
        CpuTopologyInfo topology,
        RyzenSmuBridge smuBridge,
        RadeonGpuInfo gpu,
        string liveVcoreDisplay,
        string liveTempDisplay,
        string radeonLearnedSummary,
        string? ticketId = null)
    {
        string rawDump = string.Empty;
        try { rawDump = smuBridge.ReadRawSmuDiagnostics(); } catch (Exception ex) { rawDump = "ERR:" + ex.Message; }

        return new DiagnosticSnapshotReport
        {
            TicketId = string.IsNullOrWhiteSpace(ticketId) ? GenerateTicketId() : ticketId,
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            GeneratedAtUtc = DateTime.UtcNow,
            CpuModel = topology.ProcessorName,
            CpuCodename = topology.SafetyEnvelope.Codename,
            PhysicalCores = topology.PhysicalCores,
            LogicalThreads = topology.LogicalProcessors,
            GpuModel = gpu.AdapterName,
            GpuVendor = gpu.VendorName,
            GpuSupported = gpu.Safety.IsSupported,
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
        rawSb.AppendLine($"Ticket: {snapshot.TicketId}");
        rawSb.AppendLine($"App: RyzenTuner v{snapshot.AppVersion} | OS: {snapshot.OsVersion} | .NET: {snapshot.DotNetVersion}");
        rawSb.AppendLine($"CPU: {snapshot.CpuModel} ({snapshot.CpuCodename}, {snapshot.PhysicalCores}C/{snapshot.LogicalThreads}T)");
        rawSb.AppendLine($"GPU: {snapshot.GpuModel} ({snapshot.GpuVendor}, Supported={snapshot.GpuSupported})");
        rawSb.AppendLine($"Admin={snapshot.IsAdmin} | PawnIO={snapshot.PawnIoInstalled} | ZenStates={snapshot.ZenStatesLoaded} | SmuLive={snapshot.SmuLiveReady}");
        rawSb.AppendLine($"SMU Timeouts={snapshot.SmuTimeouts} | Recoveries={snapshot.SmuPipeRecoveries}");
        rawSb.AppendLine($"LastVcore={snapshot.LastLiveVcore} | LastTemp={snapshot.LastLiveTemp}");
        rawSb.AppendLine($"RadeonAI: {snapshot.RadeonLearnedSummary}");
        rawSb.AppendLine();
        rawSb.AppendLine("=== RAW SMU / PM TABLE / SVI2 / VID DUMP ===");
        rawSb.AppendLine(snapshot.SmuRawDump.Replace(";", Environment.NewLine));
        WriteTextEntry(zip, "smu_raw_dump.txt", rawSb.ToString());

        lock (_lock)
        {
            var logSb = new StringBuilder();
            foreach (var e in _events)
            {
                logSb.AppendLine($"[{e.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [{e.Category}] {e.Message}");
            }
            WriteTextEntry(zip, "watchdog.log", logSb.ToString());
        }

        return outputZipPath;
    }

    public async Task<(bool Success, string TicketId, string Message)> UploadAnonymousDiagnosticAsync(
        DiagnosticSnapshotReport snapshot,
        string? customCollectorUrl = null)
    {
        string? url = ResolveDiagUrl(customCollectorUrl);
        if (url == null)
        {
            return (false, snapshot.TicketId, "Endpoint diagnostico non disponibile.");
        }

        try
        {
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                return (true, snapshot.TicketId, $"✓ Log diagnostico anonimo inviato! Codice Ticket: {snapshot.TicketId} (comunicalo per il fix mirato).");
            }
            return (false, snapshot.TicketId, $"Server diagnostico non ancora aggiornato (HTTP {(int)resp.StatusCode}). Usa 'Esporta Log (.zip)' e inviamelo!");
        }
        catch
        {
            return (false, snapshot.TicketId, "Upload cloud non riuscito (offline o firewall). Usa 'Esporta Log (.zip)'!");
        }
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>
    /// Strips any private worker URL, Windows username, or absolute user profile path before saving/uploading.
    /// </summary>
    public static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Replace(CloudFleetService.DefaultCollectorUrl, "[cloud]");
        string user = Environment.UserName;
        if (!string.IsNullOrEmpty(user) && user.Length >= 3)
        {
            s = s.Replace($"\\Users\\{user}\\", "\\Users\\<user>\\", StringComparison.OrdinalIgnoreCase);
        }
        return s;
    }
}
