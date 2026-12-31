using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.27 — BIOS-style EZ Mode &lt;-&gt; Advanced Mode toggle &amp; beginner-friendly 1-click actions.
/// Shares 100% of live profiles, telemetry, and safety guards with Advanced Mode (zero state duplication).
/// </summary>
public sealed partial class MainViewModel
{
    private string _ezStatusBanner = "Benvenuto in EZ Mode! Scegli un profilo rapido qui sotto oppure passa ad Advanced Mode in alto per tutti i controlli esperti.";

    public event EventHandler<bool>? UiModeChanged;

    public bool IsEasyMode
    {
        get => _appSettings.IsEasyMode;
        set
        {
            if (_appSettings.IsEasyMode != value)
            {
                _appSettings.IsEasyMode = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAdvancedMode));
                OnPropertyChanged(nameof(UiModeSwitchLabel));
                OnPropertyChanged(nameof(UiModeBadgeText));
                UiModeChanged?.Invoke(this, value);
                AppendLog($"[UI] Modalità interfaccia cambiata in {(value ? "EZ Mode (Semplificata)" : "Advanced Mode (Completa)")}.");
            }
        }
    }

    public bool IsAdvancedMode => !IsEasyMode;
    public string UiModeSwitchLabel => IsEasyMode ? "⚙  Advanced Mode" : "✨  EZ Mode";
    public string UiModeBadgeText => IsEasyMode ? "EZ MODE" : "ADVANCED";

    public string EzStatusBanner
    {
        get => _ezStatusBanner;
        private set { _ezStatusBanner = value; OnPropertyChanged(); }
    }

    public bool IsEzEcoSelected => ActiveMode == OperatingMode.StockEco && !HybridOcEnabled;
    public bool IsEzGamingSelected => ActiveMode == OperatingMode.Pbo2CurveOptimizer && !HybridOcEnabled;
    public bool IsEzMaxSelected => HybridOcEnabled || ActiveMode == OperatingMode.HybridOcDynamic || ActiveMode == OperatingMode.ManualAllCoreOc;

    public string EzCpuHealthTitle => $"{PeakClockMHz:F0} MHz • {LiveTempDisplay}";
    public string EzCpuHealthSub => Loc.IsEnglish
        ? (LiveTempValue <= 0
            ? $"Load {AverageLoadPercent:F0}% • {Safety.Codename}"
            : (LiveTempValue >= Safety.HardMaxThermalC - 6
                ? $"High temp ({LiveTempDisplay}) • Load {AverageLoadPercent:F0}%"
                : (LiveTempValue >= 78
                    ? $"Warm temp ({LiveTempDisplay}) • Load {AverageLoadPercent:F0}%"
                    : $"Safe temp • Load {AverageLoadPercent:F0}%")))
        : (LiveTempValue <= 0
            ? $"Carico {AverageLoadPercent:F0}% • {Safety.Codename}"
            : (LiveTempValue >= Safety.HardMaxThermalC - 6
                ? $"Temperatura alta ({LiveTempDisplay}) • Carico {AverageLoadPercent:F0}%"
                : (LiveTempValue >= 78
                    ? $"Temperatura tiepida ({LiveTempDisplay}) • Carico {AverageLoadPercent:F0}%"
                    : $"Temperatura sicura • Carico {AverageLoadPercent:F0}%")));

    public string EzCpuHealthColorHex => LiveTempValue >= Safety.HardMaxThermalC - 6
        ? "#E05D66"
        : (LiveTempValue >= 78 ? "#E5A93C" : "#43C481");

    public string EzGpuHealthTitle => IsRadeonGpuSupported && RadeonTelemetry.IsLiveData
        ? $"{RadeonTelemetry.GpuLoadPercent}% • {RadeonTelemetry.EdgeTempC:F0}°C"
        : (IsNvidiaGpuDetected && NvidiaTelemetry.IsLiveData
            ? $"{NvidiaTelemetry.GpuLoadPercent}% • {NvidiaTelemetry.TemperatureC:F0}°C"
            : (IsRadeonGpuSupported ? (Loc.IsEnglish ? "Ready (ADLX)" : "Pronta (ADLX)")
                : (IsNvidiaGpuDetected ? (Loc.IsEnglish ? "Ready (NVML)" : "Pronta (NVML)")
                    : (Loc.IsEnglish ? "Basic Monitoring" : "Monitoraggio Base"))));

    public string EzGpuHealthSub => IsRadeonGpuSupported && RadeonTelemetry.IsLiveData
        ? $"{RadeonGpu.AdapterName} • {RadeonTelemetry.CoreClockMHz} MHz • {RadeonTelemetry.FanRpmDisplay}"
        : (IsNvidiaGpuDetected && NvidiaTelemetry.IsLiveData
            ? $"{NvidiaGpu.AdapterName} • {NvidiaTelemetry.CoreClockMHz} MHz • {NvidiaTelemetry.FanDisplay}"
            : (IsRadeonGpuSupported ? RadeonGpu.AdapterName : (IsNvidiaGpuDetected ? NvidiaGpu.AdapterName : (Loc.IsEnglish ? "AMD RX 6000–9000 & NVIDIA GTX 1000–RTX 5000 support" : "Supporto AMD RX 6000–9000 & NVIDIA GTX 1000–RTX 5000"))));

    public string EzStabilityTitle => ProTelemetry.IsVsocDanger
        ? ProTelemetry.ActiveLimiterLabel
        : (RecentWheaCount == 0
            ? (Loc.IsEnglish ? "Stable • 0 Errors" : "Stabile • 0 Errori")
            : (Loc.IsEnglish ? $"{RecentWheaCount} WHEA Errors" : $"{RecentWheaCount} Errori WHEA"));
    public string EzStabilitySub => ProTelemetry.IsVsocDanger
        ? ProTelemetry.VsocGuardMessage
        : (_smuBridge.LiveSmuWriteReady
            ? (Loc.IsEnglish ? "PawnIO SMU active • Anti-crash protection ready" : "PawnIO SMU attivo • Protezione anti-crash pronta")
            : (Loc.IsEnglish ? "Safe mode • Install PawnIO for live apply" : "Modalità sicura • Installa PawnIO per applicare live"));
    public string EzStabilityColorHex => ProTelemetry.IsVsocDanger
        ? "#E05D66"
        : (RecentWheaCount == 0 ? "#43C481" : "#E5A93C");

    public string EzAdvisorQuickTitle => $"{SiliconScore}/100 • {SiliconTierLabel}";

    public string EzAdvisorQuickSub => Loc.IsEnglish
        ? $"DRAM {MemoryTimings.SyncRatioLabel} • Pure Silicon Tuning (FPS/HUD/OS in HypeBoost)"
        : $"DRAM {MemoryTimings.SyncRatioLabel} • Tuning Silicio Puro (FPS/HUD/OS in HypeBoost)";

    public string EzAdvisorQuickColorHex => SiliconScore >= 75 ? "#43C481" : (SiliconScore >= 50 ? "#56C2D6" : "#E5A93C");

    public void ToggleUiMode()
    {
        IsEasyMode = !IsEasyMode;
    }

    public void ApplyEzProfilePreset(string presetKey)
    {
        switch (presetKey)
        {
            case "Eco":
                HybridOcEnabled = false;
                ActiveMode = OperatingMode.StockEco;
                ActivePpt = Math.Max(65, Safety.DefaultPptW - 20);
                ActiveTdc = Math.Max(45, Safety.DefaultTdcA - 15);
                ActiveEdc = Math.Max(70, Safety.DefaultEdcA - 20);
                ActiveThermalLimit = Math.Min(75, Safety.DefaultThermalAbortC);
                var ecoRes = ApplyActiveModeToSmu();
                EzStatusBanner = $"🌿 Profilo Silenzioso & Fresco applicato (limite 75°C, consumi ridotti). {ecoRes.Message}";
                break;

            case "Gaming":
                HybridOcEnabled = false;
                var gameRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase));
                if (gameRow != null)
                {
                    ActivateProfileTableRow(gameRow);
                    EzStatusBanner = $"🎮 Profilo Gaming Bilanciato applicato ('ALL (GAME)' — massimo boost e temperature controllate).";
                }
                else
                {
                    ActiveMode = OperatingMode.Pbo2CurveOptimizer;
                    var gameRes = ApplyActiveModeToSmu();
                    EzStatusBanner = $"🎮 Profilo Gaming Bilanciato (PBO2 + CO) applicato. {gameRes.Message}";
                }
                break;

            case "Max":
                if (Safety.SupportsManualAllCoreOc)
                {
                    ActiveMode = OperatingMode.HybridOcDynamic;
                    HybridOcEnabled = true;
                    EzStatusBanner = $"🚀 Modalità Prestazioni Max (Hybrid OC) attiva: Gaming PBO2 + All-Core automatico a {ActiveManualFreqMHz} MHz!";
                }
                else
                {
                    HybridOcEnabled = false;
                    ActiveMode = OperatingMode.Pbo2CurveOptimizer;
                    var x3dRes = ApplyActiveModeToSmu();
                    EzStatusBanner = $"🚀 Profilo Gaming X3D sicuro applicato (protezione 3D V-Cache attiva). {x3dRes.Message}";
                }
                break;
        }

        RefreshEzModeProperties();
        LastSmuActionBanner = EzStatusBanner;
    }

    public async Task RunEzOneClickAutoCalibrateAsync()
    {
        if (!CanStartDiagnostic) return;
        SelectedWorkload = WorkloadMode.GamingSim;
        DiagnosticPasses = 1;
        SecondsPerCore = 25;
        AutoApplyCoBetweenPasses = true;
        EzStatusBanner = "🎯 Auto-Calibrazione sicura in corso: RyzenTuner sta cercando l'undervolt ideale per ogni core (puoi continuare a guardare l'avanzamento qui).";
        await StartDiagnosticAsync(singleCoreOnly: false);
        EzStatusBanner = DiagnosticStatus;
        RefreshEzModeProperties();
    }

    public void ApplyEzRadeonSafeTuning()
    {
        if (IsRadeonGpuSupported)
        {
            var res = ApplyRadeonProfileLive();
            EzStatusBanner = res.Success
                ? $"🎮 Profilo Radeon GPU applicato ({RadeonMinClockMHz}–{RadeonMaxClockMHz} MHz • VRAM {RadeonVramClockMHz} MHz)."
                : res.Message;
            return;
        }
        if (IsNvidiaGpuSupported)
        {
            var res = ApplyNvidiaProfileLive();
            EzStatusBanner = res.Message;
            return;
        }
        EzStatusBanner = "Controllo diretto GPU disponibile per AMD Radeon RX 6000–9000 e NVIDIA GeForce GTX 1000–RTX 5000.";
    }

    /// <summary>
    /// N05 &amp; P0-07: Aggregates per-device reset results honestly — NEVER declares global CPU+GPU success
    /// from CPU alone when any supported GPU reset failed, returned Partial/Unsupported/Unknown, or was not verified.
    /// </summary>
    public static (bool AllDevicesVerified, string Summary) BuildCompositeStockResetSummary(
        SmuApplyResult cpuRes,
        SmuApplyResult? radeonRes,
        SmuApplyResult? nvidiaRes)
    {
        var lines = new List<string>();
        bool cpuOk = cpuRes.IsFullyVerified;
        lines.Add($"CPU: {(cpuOk ? "✓ Verificato" : $"⚠ {cpuRes.Status}")}");

        bool allOk = cpuOk;
        if (radeonRes != null)
        {
            bool radOk = radeonRes.IsFullyVerified || (radeonRes.Success && !radeonRes.SimulatedOnly && radeonRes.Status == HardwareApplyStatus.Verified);
            lines.Add($"Radeon: {(radOk ? "✓ Verificato" : $"⚠ {radeonRes.Status}")}");
            if (!radOk) allOk = false;
        }
        if (nvidiaRes != null)
        {
            bool nvOk = nvidiaRes.IsFullyVerified || (nvidiaRes.Success && !nvidiaRes.SimulatedOnly && nvidiaRes.Status == HardwareApplyStatus.Verified);
            lines.Add($"NVIDIA: {(nvOk ? "✓ Verificato" : $"⚠ {nvidiaRes.Status}")}");
            if (!nvOk) allOk = false;
        }

        bool hasAnyGpu = radeonRes != null || nvidiaRes != null;
        string scopeLabel = hasAnyGpu ? "CPU + GPU" : "CPU";
        string joined = string.Join(" | ", lines);
        string summary = allOk
            ? $"↩ Ripristino Stock verificato ({scopeLabel}): {joined}."
            : $"⚠ Ripristino Stock NON completamente verificato ({joined}).";
        return (allOk, summary);
    }

    public void RestoreEverythingToStockFromEz()
    {
        var cpuRes = RevertToSafeStock();
        SmuApplyResult? radeonRes = IsRadeonGpuSupported ? ResetRadeonToStockLive() : null;
        SmuApplyResult? nvidiaRes = IsNvidiaGpuDetected ? ResetNvidiaToStockLive() : null;

        var (_, summary) = BuildCompositeStockResetSummary(cpuRes, radeonRes, nvidiaRes);
        EzStatusBanner = summary;
        LastSmuActionBanner = summary;
        AppendLog($"[EZ Mode Reset] {summary}");
        RefreshEzModeProperties();
    }

    public void OpenGpuLabFromEz()
    {
        IsEasyMode = false;
        ActiveNavIndex = 11;
    }

    private void RefreshEzModeProperties()
    {
        OnPropertyChanged(nameof(IsEzEcoSelected));
        OnPropertyChanged(nameof(IsEzGamingSelected));
        OnPropertyChanged(nameof(IsEzMaxSelected));
        OnPropertyChanged(nameof(EzCpuHealthTitle));
        OnPropertyChanged(nameof(EzCpuHealthSub));
        OnPropertyChanged(nameof(EzCpuHealthColorHex));
        OnPropertyChanged(nameof(EzGpuHealthTitle));
        OnPropertyChanged(nameof(EzGpuHealthSub));
        OnPropertyChanged(nameof(EzStabilityTitle));
        OnPropertyChanged(nameof(EzStabilitySub));
        OnPropertyChanged(nameof(EzStabilityColorHex));
        OnPropertyChanged(nameof(EzAdvisorQuickTitle));
        OnPropertyChanged(nameof(EzAdvisorQuickSub));
        OnPropertyChanged(nameof(EzAdvisorQuickColorHex));
    }
}
