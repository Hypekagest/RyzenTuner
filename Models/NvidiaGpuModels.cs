using System.Text.RegularExpressions;

namespace RyzenTuner.Models;

public enum NvidiaArchitecture
{
    Unsupported,
    Pascal_GTX1000,
    Turing_RTX2000_GTX1600,
    Ampere_RTX3000,
    AdaLovelace_RTX4000,
    Blackwell_RTX5000,
    UnknownFutureSafe
}

public sealed class NvidiaGpuSafetyEnvelope
{
    public NvidiaArchitecture Architecture { get; init; } = NvidiaArchitecture.Unsupported;
    public string ArchitectureLabel { get; init; } = "Non Supportata";
    public bool IsSupported { get; init; }
    public int MinCoreOffsetMHz { get; init; } = -150;
    public int MaxCoreOffsetMHz { get; init; } = 100;
    public int DefaultCoreOffsetMHz { get; init; } = 0;
    public int MinVramOffsetMHz { get; init; } = -200;
    public int MaxVramOffsetMHz { get; init; } = 300;
    public int DefaultVramOffsetMHz { get; init; } = 0;
    public int MinPowerLimitPct { get; init; } = 70;
    public int MaxPowerLimitPct { get; init; } = 105;
    public int DefaultPowerLimitPct { get; init; } = 100;
    public int MaxSafeTempC { get; init; } = 83;
    public int HardAbortTempC { get; init; } = 88;
    public bool SupportsLockedClocks { get; init; }
    public bool SupportsVfOffsets { get; init; }

    public static NvidiaGpuSafetyEnvelope ForModel(string adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName) ||
            (!adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
             !adapterName.Contains("GeForce", StringComparison.OrdinalIgnoreCase) &&
             !adapterName.Contains("RTX", StringComparison.OrdinalIgnoreCase) &&
             !adapterName.Contains("GTX", StringComparison.OrdinalIgnoreCase) &&
             !adapterName.Contains("TITAN", StringComparison.OrdinalIgnoreCase)))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Unsupported,
                ArchitectureLabel = "Non NVIDIA",
                IsSupported = false
            };
        }

        string u = adapterName.ToUpperInvariant();

        // RTX 5000 Series — Blackwell (GDDR7, RTX 5050 / 5060 / 5070 / 5080 / 5090)
        if (Regex.IsMatch(u, @"\bRTX\s*50[5-9]0\b") || u.Contains("BLACKWELL"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Blackwell_RTX5000,
                ArchitectureLabel = "NVIDIA Blackwell (RTX 5000 Series • GDDR7)",
                IsSupported = true,
                MinCoreOffsetMHz = -200,
                MaxCoreOffsetMHz = 250,
                DefaultCoreOffsetMHz = 125,
                MinVramOffsetMHz = -200,
                MaxVramOffsetMHz = 1500,
                DefaultVramOffsetMHz = 600,
                MinPowerLimitPct = 60,
                MaxPowerLimitPct = 110,
                DefaultPowerLimitPct = 100,
                MaxSafeTempC = 85,
                HardAbortTempC = 90,
                SupportsLockedClocks = true,
                SupportsVfOffsets = true
            };
        }

        // RTX 4000 Series — Ada Lovelace (RTX 4050 / 4060 / 4070 / 4080 / 4090)
        if (Regex.IsMatch(u, @"\bRTX\s*40[5-9]0\b"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.AdaLovelace_RTX4000,
                ArchitectureLabel = "NVIDIA Ada Lovelace (RTX 4000 Series)",
                IsSupported = true,
                MinCoreOffsetMHz = -200,
                MaxCoreOffsetMHz = 210,
                DefaultCoreOffsetMHz = 105,
                MinVramOffsetMHz = -200,
                MaxVramOffsetMHz = 1200,
                DefaultVramOffsetMHz = 500,
                MinPowerLimitPct = 60,
                MaxPowerLimitPct = 110,
                DefaultPowerLimitPct = 100,
                MaxSafeTempC = 85,
                HardAbortTempC = 90,
                SupportsLockedClocks = true,
                SupportsVfOffsets = true
            };
        }

        // RTX 3000 Series — Ampere (RTX 3050 / 3060 / 3070 / 3080 / 3090)
        if (Regex.IsMatch(u, @"\bRTX\s*30[5-9]0\b"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Ampere_RTX3000,
                ArchitectureLabel = "NVIDIA Ampere (RTX 3000 Series)",
                IsSupported = true,
                MinCoreOffsetMHz = -200,
                MaxCoreOffsetMHz = 165,
                DefaultCoreOffsetMHz = 90,
                MinVramOffsetMHz = -200,
                MaxVramOffsetMHz = 900,
                DefaultVramOffsetMHz = 400,
                MinPowerLimitPct = 60,
                MaxPowerLimitPct = 112,
                DefaultPowerLimitPct = 100,
                MaxSafeTempC = 85,
                HardAbortTempC = 90,
                SupportsLockedClocks = true,
                SupportsVfOffsets = true
            };
        }

        // RTX 2000 & GTX 1600 Series — Turing (RTX 2060–2080 Ti, GTX 1630–1660 Ti)
        if (Regex.IsMatch(u, @"\bRTX\s*20[6-8]0\b") || Regex.IsMatch(u, @"\bGTX\s*16[3-6]0\b") || u.Contains("TITAN RTX"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Turing_RTX2000_GTX1600,
                ArchitectureLabel = "NVIDIA Turing (RTX 2000 / GTX 1600 Series)",
                IsSupported = true,
                MinCoreOffsetMHz = -150,
                MaxCoreOffsetMHz = 150,
                DefaultCoreOffsetMHz = 75,
                MinVramOffsetMHz = -200,
                MaxVramOffsetMHz = 750,
                DefaultVramOffsetMHz = 350,
                MinPowerLimitPct = 60,
                MaxPowerLimitPct = 115,
                DefaultPowerLimitPct = 100,
                MaxSafeTempC = 84,
                HardAbortTempC = 89,
                SupportsLockedClocks = true,
                SupportsVfOffsets = true
            };
        }

        // GTX 1000 Series — Pascal (GTX 1050 / 1060 / 1070 / 1070 Ti / 1080 / 1080 Ti / TITAN Xp / TITAN X Pascal)
        if (Regex.IsMatch(u, @"\bGTX\s*10[5-8]0\b") || u.Contains("TITAN XP") || u.Contains("TITAN X (PASCAL)"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Pascal_GTX1000,
                ArchitectureLabel = "NVIDIA Pascal (GTX 1000 Series • GDDR5/5X)",
                IsSupported = true,
                MinCoreOffsetMHz = -150,
                MaxCoreOffsetMHz = 150,
                DefaultCoreOffsetMHz = 75,
                MinVramOffsetMHz = -200,
                MaxVramOffsetMHz = 450,
                DefaultVramOffsetMHz = 250,
                MinPowerLimitPct = 60,
                MaxPowerLimitPct = 115,
                DefaultPowerLimitPct = 100,
                MaxSafeTempC = 83,
                HardAbortTempC = 88,
                SupportsLockedClocks = false, // Pascal does not support NVML locked clocks; uses Power Limit + VF offset
                SupportsVfOffsets = true
            };
        }

        // Older pre-Pascal GPUs (GTX 900 Maxwell / GTX 700 Kepler / GT 710-1030): telemetry-only / unsupported tuning
        if (Regex.IsMatch(u, @"\bGTX\s*[4-9][0-9]0\b") || Regex.IsMatch(u, @"\bGT\s*[0-9]{3,4}\b"))
        {
            return new NvidiaGpuSafetyEnvelope
            {
                Architecture = NvidiaArchitecture.Unsupported,
                ArchitectureLabel = "NVIDIA Legacy (Pre-GTX 1000 — Solo Monitoraggio)",
                IsSupported = false
            };
        }

        // Future / Workstation RTX (e.g. RTX 6000+ / RTX Pro): fail-closed conservative envelope
        return new NvidiaGpuSafetyEnvelope
        {
            Architecture = NvidiaArchitecture.UnknownFutureSafe,
            ArchitectureLabel = "NVIDIA GeForce / RTX (Profilo Conservativo Sicuro)",
            IsSupported = true,
            MinCoreOffsetMHz = -100,
            MaxCoreOffsetMHz = 100,
            DefaultCoreOffsetMHz = 0,
            MinVramOffsetMHz = -100,
            MaxVramOffsetMHz = 300,
            DefaultVramOffsetMHz = 0,
            MinPowerLimitPct = 70,
            MaxPowerLimitPct = 105,
            DefaultPowerLimitPct = 100,
            MaxSafeTempC = 83,
            HardAbortTempC = 88,
            SupportsLockedClocks = true,
            SupportsVfOffsets = true
        };
    }
}

public sealed class NvidiaGpuInfo
{
    public string AdapterName { get; init; } = "Nessuna GPU NVIDIA rilevata";
    public string DriverVersion { get; init; } = "-";
    public double VramTotalGB { get; init; }
    public int DefaultPowerLimitW { get; init; }
    public int MinPowerLimitW { get; init; }
    public int MaxPowerLimitW { get; init; }
    public int MaxStockBoostClockMHz { get; init; }
    public int MaxStockMemClockMHz { get; init; }
    public bool IsNvmlAvailable { get; init; }
    public bool IsNvapiTachAvailable { get; init; }
    public NvidiaGpuSafetyEnvelope Safety { get; init; } = new();
    public string CompatibilityNotice { get; init; } = string.Empty;
}

public sealed class NvidiaTuningProfile
{
    public string Name { get; set; } = "GeForce Daily Safe";
    public int CoreClockOffsetMHz { get; set; }
    public int VramClockOffsetMHz { get; set; }
    public int PowerLimitPercent { get; set; } = 100;
    public int MinClockLockMHz { get; set; } // 0 = dynamic boost (unlocked)
    public bool FixedFanEnabled { get; set; }
    public int FixedFanPercent { get; set; } = 55;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class NvidiaGpuLiveTelemetry
{
    public bool IsLiveData { get; init; }
    public int CoreClockMHz { get; init; }
    public int MemoryClockMHz { get; init; }
    public double TemperatureC { get; init; }
    public double BoardPowerWatts { get; init; }
    public double PowerLimitWatts { get; init; }
    public int FanPercent { get; init; }
    public int FanRpm { get; init; }
    public int GpuLoadPercent { get; init; }
    public int MemoryLoadPercent { get; init; }
    public int VramUsedMB { get; init; }
    public int VramTotalMB { get; init; }
    public string PStateLabel { get; init; } = "P0";
    public string ThrottleStatus { get; init; } = "OK";
    public string SourceLabel { get; init; } = "NVML";

    public string FanDisplay => FanRpm > 0
        ? $"{FanRpm} RPM ({FanPercent}%)"
        : (FanPercent > 0 ? $"{FanPercent}%" : "0 RPM (Zero-RPM)");

    public string PowerDisplay => PowerLimitWatts > 0
        ? $"{BoardPowerWatts:F0} / {PowerLimitWatts:F0} W"
        : $"{BoardPowerWatts:F0} W";

    /// <summary>
    /// Converts NVIDIA live telemetry into the shared GPU telemetry shape used by
    /// FPS &amp; Bottleneck Advisor, Micro-HUD Overlay, and EZ Mode without duplicating logic.
    /// </summary>
    public RadeonGpuLiveTelemetry ToUnifiedGpuTelemetry()
    {
        return new RadeonGpuLiveTelemetry
        {
            IsLiveData = IsLiveData,
            CoreClockMHz = CoreClockMHz,
            MemoryClockMHz = MemoryClockMHz,
            CoreVoltageMv = 0,
            EdgeTempC = TemperatureC,
            HotspotTempC = TemperatureC > 10 ? TemperatureC + 10.0 : 0, // Estimated hotspot when NVML reports core die temp
            BoardPowerWatts = BoardPowerWatts,
            FanRpm = FanRpm,
            FanPercent = FanPercent,
            GpuLoadPercent = GpuLoadPercent,
            CurrentFps = 0,
            SourceLabel = SourceLabel
        };
    }
}
