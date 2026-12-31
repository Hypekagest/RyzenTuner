using System.IO;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class HypeBoostLiveStatusSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public string AppVersion { get; init; } = string.Empty;
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public bool Running { get; init; } = true;
    public string CpuName { get; init; } = string.Empty;
    public string Codename { get; init; } = string.Empty;
    public string ActiveProfile { get; init; } = string.Empty;
    public string OperatingMode { get; init; } = string.Empty;
    public string HybridTier { get; init; } = string.Empty;
    public bool SmuLiveReady { get; init; }
    public bool TrayLowPowerMode { get; init; }
    public double CpuTempC { get; init; }
    public double VcoreV { get; init; }
    public double VdroopMv { get; init; }
    public double ClockStretchPercent { get; init; }
    public double PptWatts { get; init; }
    public double PeakClockMHz { get; init; }
    public int RecentWheaCount { get; init; }
    public string GpuName { get; init; } = string.Empty;
    public double GpuEdgeTempC { get; init; }
    public double GpuHotspotTempC { get; init; }
    public double GpuPowerW { get; init; }
}

/// <summary>
/// Cooperative read-only bridge for companion app HypeBoost v4.0.
/// Atomically publishes compact live CPU/GPU silicon telemetry to %LocalAppData%\RyzenTuner\live_status.json
/// so HypeBoost's Micro-HUD can display RyzenTuner's active profile, Vdroop, and thermals without
/// duplicating SMU or ADLX/NVML polling.
/// </summary>
public sealed class HypeBoostBridgeService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _gate = new();
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private string _lastProfileSignature = string.Empty;
    private bool _disposed;

    public string StatusFilePath { get; }
    public bool Enabled { get; set; } = true;
    public int MinPublishIntervalMs { get; set; } = 1000;

    public HypeBoostBridgeService(string? customStatusPath = null)
    {
        StatusFilePath = customStatusPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RyzenTuner",
            "live_status.json");
    }

    public bool TryPublish(HypeBoostLiveStatusSnapshot snapshot, bool force = false)
    {
        if (_disposed || !Enabled) return false;
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_gate)
        {
            if (_disposed) return false;
            string sig = $"{snapshot.ActiveProfile}|{snapshot.OperatingMode}|{snapshot.HybridTier}|{snapshot.Running}";
            bool profileChanged = !string.Equals(sig, _lastProfileSignature, StringComparison.Ordinal);
            var now = DateTime.UtcNow;

            if (!force && !profileChanged && (now - _lastWriteUtc).TotalMilliseconds < MinPublishIntervalMs)
                return false;

            try
            {
                string? dir = Path.GetDirectoryName(StatusFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                string tmpPath = StatusFilePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, StatusFilePath, overwrite: true);

                _lastWriteUtc = now;
                _lastProfileSignature = sig;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void PublishStopped(string appVersion, string cpuName)
    {
        TryPublish(new HypeBoostLiveStatusSnapshot
        {
            AppVersion = appVersion,
            TimestampUtc = DateTime.UtcNow,
            Running = false,
            CpuName = cpuName,
            ActiveProfile = "Stopped",
            OperatingMode = "None"
        }, force: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }
}
