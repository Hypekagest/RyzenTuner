using System.IO;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class AppSettings
{
    public string LastActiveProfileName { get; set; } = string.Empty;
    public Models.OperatingMode? LastActiveMode { get; set; }
    public bool AutoApplyOnStartup { get; set; }
    public bool StartMinimizedOnStartup { get; set; } = true;
    public bool HybridOcAutoStart { get; set; }
    public bool PendingApplyGuard { get; set; }
    public DateTime? LastAutoApplyUtc { get; set; }
    public bool CloudFleetOptIn { get; set; } = true;
    public string CloudCollectorUrl { get; set; } = string.Empty;
    public bool EnthusiastLabDisclaimerAccepted { get; set; }
    public bool DramLabDisclaimerAccepted { get; set; }
    public bool RadeonLabDisclaimerAccepted { get; set; }
    public bool IpcClockStretchGuardEnabled { get; set; } = true;
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public bool GameCrashGuardEnabled { get; set; } = true;
    public bool AutoWatchdogTelemetryEnabled { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool GlobalHotkeysEnabled { get; set; } = true;
    public bool TrayLowPowerModeEnabled { get; set; } = true;
    public bool DeadManSwitchEnabled { get; set; } = true;
    public bool SleepResumeGuardEnabled { get; set; } = true;
    public bool HypeBoostBridgeEnabled { get; set; } = true;
    public bool EnableHypeBoostIpcServer { get; set; } = false;
    public bool Am5McrEnabled { get; set; } = true;
    public bool Am5PdmEnabled { get; set; } = true;
    public bool IsEasyMode { get; set; } = true;
    public string UiLanguage { get; set; } = "it";

    // Persisted Hybrid OC target settings (scoped by profile name — N07 — so Profile A never contaminates Profile B!)
    public string SavedHybridTargetProfileName { get; set; } = string.Empty;
    public int? SavedHybridP2FreqMHz { get; set; }
    public double? SavedHybridP2VoltageV { get; set; }
    public int? SavedHybridP2EnterLoad { get; set; }
    public int? SavedHybridP1ReturnLoad { get; set; }
    public int? SavedHybridHysteresisSec { get; set; }
    public int? SavedHybridThermalAbortC { get; set; }
    public bool? SavedHybridRevertOnWhea { get; set; }

    // Persisted Radeon GPU Lab settings (clocks, voltage, VRAM, power limit, fan curve/fixed fan; reset ONLY on system/driver crash or manual Stock reset)
    public Models.RadeonTuningProfile? SavedRadeonProfile { get; set; }
    public string SavedRadeonGpuName { get; set; } = string.Empty;
    public DateTime? LastRadeonProfileSavedUtc { get; set; }

    // Persisted NVIDIA GeForce Lab settings (GTX 1000 -> RTX 5000; reset ONLY on system/driver crash or manual Stock reset)
    public Models.NvidiaTuningProfile? SavedNvidiaProfile { get; set; }
    public string SavedNvidiaGpuName { get; set; } = string.Empty;
    public DateTime? LastNvidiaProfileSavedUtc { get; set; }
}

/// <summary>
/// Persists application startup preferences and implements an anti-bootloop crash guard:
/// if Windows restarts unexpectedly while applying SMU settings on startup, PendingApplyGuard
/// stays true on disk and the next boot automatically skips auto-apply safely.
/// </summary>
public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string SettingsFilePath { get; }

    public AppSettingsService(string profilesDirectory, string? customSettingsPath = null)
    {
        SettingsFilePath = customSettingsPath ?? Path.Combine(profilesDirectory, "_settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings != null)
                {
                    if (string.Equals(settings.CloudCollectorUrl?.Trim().TrimEnd('/'), CloudFleetService.DefaultCollectorUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        settings.CloudCollectorUrl = string.Empty;
                    }
                    return settings;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted file
        }

        return new AppSettings();
    }

    public bool Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tmp = SettingsFilePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var sw = new StreamWriter(fs))
            {
                sw.Write(json);
                sw.Flush();
            }
            File.Move(tmp, SettingsFilePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryBeginSafeStartupApply(AppSettings settings)
    {
        if (settings.PendingApplyGuard)
        {
            // Previous startup apply crashed/rebooted before finishing -> skip safely to prevent boot-loop!
            settings.PendingApplyGuard = false;
            Save(settings);
            return false;
        }

        settings.PendingApplyGuard = true;
        settings.LastAutoApplyUtc = DateTime.UtcNow;
        // P1-09 (T25): If persisting the boot-loop guard fails, NEVER proceed with automatic startup apply!
        if (!Save(settings))
        {
            settings.PendingApplyGuard = false;
            return false;
        }
        return true;
    }

    public bool MarkStartupApplySucceeded(AppSettings settings)
    {
        settings.PendingApplyGuard = false;
        if (!Save(settings))
        {
            settings.PendingApplyGuard = true;
            return false;
        }
        return true;
    }
}
