using System.Collections.ObjectModel;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.25 — Universal FPS &amp; Bottleneck Advisor (Radeon Advisor-style + live CPU/RAM/GPU watchdog).
/// Uses GPU-Z exact PCIe BAR inspection for SAM/ReBAR, reads real FCLK:UCLK:MCLK 1:1 &amp; tRFC/tFAW live,
/// never gives redundant advice for already-optimal hardware, and offers 1-click RAM timing recalculation.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly FpsBottleneckAdvisorService _fpsAdvisor = new();
    private LiveBottleneckSnapshot _liveBottleneck = new();
    private GameSessionSummary _sessionSummary = new();
    private CodConfigAuditResult _lastCodAudit = new();
    private AdvisorSystemContext? _lastAdvisorContext;
    private FrametimeSnapshot _lastFrametimeSnapshot = new();
    private bool _fpsAdvisorAuditInitialized;
    private bool _isFpsAuditRunning;
    private bool _fpsWatchdogEnabled = true;
    private string _fpsAdvisorActionBanner = "Pronto: esegui la scansione sistema o avvia un gioco per vedere in tempo reale cosa frena CPU e GPU.";

    public ObservableCollection<SystemAuditCheckItem> SystemAuditItems { get; } = new();

    public bool IsFpsAdvisorView => ActiveNavIndex == 13;

    public LiveBottleneckSnapshot LiveBottleneck
    {
        get => _liveBottleneck;
        private set { _liveBottleneck = value; OnPropertyChanged(); OnPropertyChanged(nameof(AdvisorGpuHeadroomText)); OnPropertyChanged(nameof(AdvisorLiveFpsText)); }
    }

    public GameSessionSummary SessionSummary
    {
        get => _sessionSummary;
        private set { _sessionSummary = value; OnPropertyChanged(); OnPropertyChanged(nameof(SessionRecommendationsText)); }
    }

    public bool FpsWatchdogEnabled
    {
        get => _fpsWatchdogEnabled;
        set
        {
            if (_fpsWatchdogEnabled != value)
            {
                _fpsWatchdogEnabled = value;
                _fpsAdvisor.SetSessionRecording(value);
                OnPropertyChanged();
                AppendLog($"[FPS Advisor] Session Watchdog {(value ? "ATTIVATO" : "IN PAUSA")}.");
            }
        }
    }

    public bool IsFpsAuditRunning
    {
        get => _isFpsAuditRunning;
        private set { _isFpsAuditRunning = value; OnPropertyChanged(); }
    }

    public string FpsAdvisorActionBanner
    {
        get => _fpsAdvisorActionBanner;
        private set { _fpsAdvisorActionBanner = value; OnPropertyChanged(); }
    }

    public bool HasCodWorkerFixAvailable => _lastCodAudit.Found && !_lastCodAudit.IsOptimal;
    public string CodFixButtonText => _lastCodAudit.Found
        ? $"🎮 Fix RendererWorkerCount ({_lastCodAudit.CurrentWorkerCount} → {_lastCodAudit.RecommendedWorkerCount})"
        : "🎮 Config gioco non trovata";

    public string AdvisorGpuHeadroomText =>
        LiveBottleneck.IsGamingActive
            ? (Loc.IsEnglish
                ? $"GPU {LiveBottleneck.GpuLoadPct}% (Headroom: {LiveBottleneck.GpuHeadroomPct}%) • Clock {LiveBottleneck.GpuClockMHz} / {LiveBottleneck.GpuTargetMaxClockMHz} MHz"
                : $"GPU {LiveBottleneck.GpuLoadPct}% (Margine libero: {LiveBottleneck.GpuHeadroomPct}%) • Clock {LiveBottleneck.GpuClockMHz} / {LiveBottleneck.GpuTargetMaxClockMHz} MHz")
            : (HasAnyLiveGpuTelemetry
                ? $"GPU {GetUnifiedLiveGpuTelemetry().GpuLoadPercent}% • Clock {GetUnifiedLiveGpuTelemetry().CoreClockMHz} MHz"
                : (Loc.IsEnglish ? "GPU waiting for 3D load" : "GPU in attesa di carico 3D"));

    public string AdvisorLiveFpsText =>
        LiveBottleneck.CurrentFps >= 10
            ? $"{LiveBottleneck.CurrentFps:F0} FPS (1% Low {LiveBottleneck.OnePercentLowFps:F0}) • {LiveBottleneck.ActiveGameName}"
            : (Loc.IsEnglish ? "Waiting for 3D game (ETW)" : "In attesa gioco 3D (ETW)");

    public string SessionRecommendationsText =>
        SessionSummary.TopRecommendations.Count > 0
            ? string.Join(Environment.NewLine + Environment.NewLine, SessionSummary.TopRecommendations)
            : SessionSummary.ExecutiveVerdict;

    public void EnsureFpsAdvisorAuditLoaded()
    {
        if (_fpsAdvisorAuditInitialized || IsFpsAuditRunning) return;
        _fpsAdvisorAuditInitialized = true;
        _ = RunFpsSystemAuditAsync();
    }

    public void RefreshFpsAdvisorSessionNow()
    {
        SessionSummary = _fpsAdvisor.BuildSessionSummary(_lastAdvisorContext);
    }

    public async Task RunFpsSystemAuditAsync()
    {
        if (IsFpsAuditRunning) return;
        IsFpsAuditRunning = true;
        FpsAdvisorActionBanner = "Scansione hardware/Windows/RAM/GPU (incl. PCIe SAM/ReBAR e FCLK 1:1) in corso...";
        try
        {
            // Ensure live RAM timings (FCLK:UCLK:MCLK, tRFC, tFAW) & SPD stick identity are populated before auditing!
            if (MemoryTimings.DramFreqMHz <= 0)
            {
                RefreshMemoryTimings();
            }
            if (!DramStick.IsDetected)
            {
                DetectPhysicalRamStickAndRecommendPreset(autoSelectPreset: false);
            }

            var plansSnapshot = PowerPlans.ToList();
            var ramSnap = MemoryTimings;
            var dramSnap = DramStick;
            CodConfigAuditResult codRes = new();
            AdvisorSystemContext ctxRes = new();

            var items = await Task.Run(() => _fpsAdvisor.RunSystemAudit(
                Topology, RadeonGpu, RadeonProfile, ramSnap, dramSnap, plansSnapshot, out codRes, out ctxRes));

            _lastCodAudit = codRes;
            _lastAdvisorContext = ctxRes;
            void UpdateAuditCollection()
            {
                SystemAuditItems.Clear();
                foreach (var item in items) SystemAuditItems.Add(item);
            }
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.Invoke(UpdateAuditCollection);
            else
                UpdateAuditCollection();

            // Refresh session report immediately with the newly verified hardware context
            SessionSummary = _fpsAdvisor.BuildSessionSummary(_lastAdvisorContext);

            int issues = items.Count(i => i.Severity is AuditSeverity.Critical or AuditSeverity.Warning);
            FpsAdvisorActionBanner = issues > 0
                ? (Loc.IsEnglish
                    ? $"Scan complete: found {issues} real bottleneck(s) across {items.Count} checks — use the 1-Click Fixes below!"
                    : $"Scansione completata: trovati {issues} freni reali su {items.Count} controlli — usa i Fix 1-Click qui sotto!")
                : (Loc.IsEnglish
                    ? $"Scan complete: all {items.Count} checks are already optimal on your PC!"
                    : $"Scansione completata: tutti i {items.Count} controlli risultano già ottimali sul tuo PC!");
            OnPropertyChanged(nameof(HasCodWorkerFixAvailable));
            OnPropertyChanged(nameof(CodFixButtonText));
            RefreshEzModeProperties();
            AppendLog($"[FPS Advisor] Audit completato: {issues} aree ottimizzabili su {items.Count} controlli (ReBAR={ctxRes.IsReBarEnabled}, BAR={ctxRes.ReBarApertureMB}MB, RAM1:1={ctxRes.IsRamSynced1To1}).");
        }
        catch (Exception ex)
        {
            FpsAdvisorActionBanner = $"Errore scansione: {ex.Message}";
        }
        finally
        {
            IsFpsAuditRunning = false;
        }
    }

    public void ResetFpsAdvisorSession()
    {
        _fpsAdvisor.ResetSession();
        SessionSummary = new GameSessionSummary { HasData = false };
        FpsAdvisorActionBanner = "Sessione Watchdog azzerata: pronta per registrare la prossima partita.";
    }

    public void ExecuteFpsAdvisorOneClickFix(string fixKey)
    {
        switch (fixKey)
        {
            case "FIX_RDNA_MINCLOCK":
                if (IsRadeonGpuSupported)
                {
                    if (RadeonDriverReadback.UsesCoreClockOffsetMHz)
                    {
                        FpsAdvisorActionBanner = "Su RDNA 4 (RX 9000) il Min Clock è gestito automaticamente dal firmware PMFW (modalità Offset MHz).";
                    }
                    else
                    {
                        int targetMin = RadeonGpuBridge.SafeClamp(RadeonProfile.MaxCoreClockMHz - 100, RadeonGpu.Safety.MinCoreClockMHz, Math.Max(RadeonGpu.Safety.MinCoreClockMHz, RadeonProfile.MaxCoreClockMHz - 50));
                        RadeonProfile.MinCoreClockMHz = targetMin;
                        OnPropertyChanged(nameof(RadeonMinClockMHz));
                        var gpuRes = ApplyRadeonProfileLive();
                        FpsAdvisorActionBanner = (gpuRes.Success && !gpuRes.SimulatedOnly)
                            ? $"Fix applicato: Min Clock GPU fissato a {targetMin} MHz (Max {RadeonProfile.MaxCoreClockMHz} MHz) — anti-downclock attivo!"
                            : $"Profilo aggiornato a Min {targetMin} MHz ({gpuRes.Message}).";
                    }
                    _ = RunFpsSystemAuditAsync();
                }
                else if (IsNvidiaGpuSupported)
                {
                    if (NvidiaSupportsLockedClocks)
                    {
                        NvidiaMinClockLockMHz = Math.Max(1200, NvidiaMinLockHi - 150);
                    }
                    else
                    {
                        NvidiaPowerLimitPct = Math.Min(NvidiaPowerLimitHi, 108);
                    }
                    var nvRes = ApplyNvidiaProfileLive();
                    FpsAdvisorActionBanner = nvRes.Message;
                    _ = RunFpsSystemAuditAsync();
                }
                else
                {
                    FpsAdvisorActionBanner = "Fix GPU anti-downclock disponibile per AMD Radeon RX 6000–9000 e NVIDIA GTX 1000–RTX 5000.";
                }
                break;

            case "FIX_RECALC_DRAM_TIMINGS":
                RecalculateOptimalDramTimingsFromAdvisor();
                break;

            case "FIX_COD_WORKERS":
                var codFix = FpsBottleneckAdvisorService.ApplyCodRendererWorkerCountFix(_lastCodAudit);
                FpsAdvisorActionBanner = codFix.Message;
                AppendLog($"[FPS Advisor] {codFix.Message}");
                if (codFix.Success) _ = RunFpsSystemAuditAsync();
                break;

            case "FIX_BG_PRIORITY":
                var bgFix = FpsBottleneckAdvisorService.LowerHeavyBackgroundAppPriorities();
                FpsAdvisorActionBanner = bgFix.Summary;
                AppendLog($"[FPS Advisor] {bgFix.Summary}");
                break;

            case "FIX_GAME_PROFILE_PRIORITY":
                var gameRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase));
                if (gameRow != null) ActivateProfileTableRow(gameRow);
                var prio = FpsBottleneckAdvisorService.BoostActiveGamePriority(LiveBottleneck.ActiveGameName);
                FpsAdvisorActionBanner = gameRow != null
                    ? $"Profilo CPU 'ALL (GAME)' attivato • {prio.Message}"
                    : prio.Message;
                AppendLog($"[FPS Advisor] {FpsAdvisorActionBanner}");
                break;
        }
    }

    /// <summary>
    /// Reads live RAM timings + SPD chip identity, recalculates tight safe sub-timings (tRFC, tFAW, tRC)
    /// and 1:1 FCLK:UCLK:MCLK via the DRAM AI engine, loads them into the DRAM OC Lab editor &amp; BIOS sheet,
    /// and navigates to the DRAM OC Lab tab ready to apply via AMD Ryzen Master or UEFI BIOS.
    /// </summary>
    private void RecalculateOptimalDramTimingsFromAdvisor()
    {
        RefreshMemoryTimings();
        DetectPhysicalRamStickAndRecommendPreset(autoSelectPreset: true);

        int oldTrfc = MemoryTimings.Trfc;
        int oldTfaw = MemoryTimings.Tfaw;
        int oldTrc = MemoryTimings.Trc;

        // Run DRAM AI optimal calibration (never stacks AI-on-AI, uses real detected die & live timings)
        SelectAiCalibratedDramPreset();

        // Enforce 1:1 UCLK==MCLK and safe aligned FCLK in the editor
        ManualDramUclk1To1 = true;
        int targetMclk = Math.Max(1200, ManualDramSpeedMtps / 2);
        bool isDdr5 = Capabilities.IsDdr5Platform;
        ManualDramFclkMHz = isDdr5 ? Math.Clamp(2000, 1800, 2200) : Math.Clamp(targetMclk, 1600, 1900);
        RefreshDramMlAndBiosPreview();

        var active = BuildActiveDramConfigPreset();
        string deltaTrfc = oldTrfc > 0 ? $"tRFC {oldTrfc} → {active.Trfc}" : $"tRFC {active.Trfc}";
        string deltaTfaw = oldTfaw > 0 ? $"tFAW {oldTfaw} → {active.Tfaw}" : $"tFAW {active.Tfaw}";
        string deltaTrc = oldTrc > 0 ? $"tRC {oldTrc} → {active.Trc}" : $"tRC {active.Trc}";
        string syncNote = isDdr5 ? $"UCLK 1:1 ({targetMclk} MHz) • FCLK {active.TargetFclkMHz} MHz" : $"FCLK:UCLK:MCLK 1:1 ({active.TargetFclkMHz} MHz)";

        FpsAdvisorActionBanner = $"Timing RAM ricalcolati ({DramStick.DetectedDieLabel}): {active.TargetSpeedMtps} {active.SpeedUnit} CL{active.Tcl} • {deltaTrfc} • {deltaTfaw} • {deltaTrc} • {syncNote}. Aperto DRAM OC Lab con profilo pronto per Ryzen Master / BIOS!";
        LastSmuActionBanner = FpsAdvisorActionBanner;
        AppendLog($"[FPS Advisor → DRAM AI] {FpsAdvisorActionBanner}");

        // Navigate directly to DRAM OC Lab so the user can inspect/test/apply the recalculated timings immediately
        DramDisclaimerChecked = true;
        UnlockDramLab();
        ActiveNavIndex = 10;
    }

    /// <summary>
    /// Called every 1s from TickEnthusiastTelemetry: feeds CPU per-core load, GPU telemetry,
    /// RAM sync, verified audit context and ETW FPS into FpsBottleneckAdvisorService.
    /// </summary>
    private void TickFpsAdvisor(LiveHardwareSensors sensors)
    {
        if (!FpsWatchdogEnabled && !IsFpsAdvisorView) return;

        // If the Micro-HUD fast timer isn't active, sample ETW at 1 Hz while Advisor view or Watchdog is active
        FrametimeSnapshot ft = _lastFrametimeSnapshot;
        var unifiedGpu = GetUnifiedLiveGpuTelemetry();
        bool hasLiveGpu = HasAnyLiveGpuTelemetry;
        if (!GamingOverlayEnabled || !HudSettings.ShowFrametime)
        {
            if (IsFpsAdvisorView || (hasLiveGpu && unifiedGpu.GpuLoadPercent >= 25))
            {
                bool hasGpuFps = hasLiveGpu && unifiedGpu.CurrentFps >= 5;
                ft = _frametimeMonitor.Sample(hasGpuFps ? unifiedGpu.CurrentFps : null);
                _lastFrametimeSnapshot = ft;
            }
        }

        int gpuTargetMax = GetUnifiedGpuTargetMaxClockMHz();
        double cpuTemp = (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value > 0) ? sensors.TctlTempC.Value : LiveTempValue;

        LiveBottleneck = _fpsAdvisor.AnalyzeLiveTick(
            Cores,
            AverageLoadPercent,
            ProTelemetry,
            unifiedGpu,
            hasLiveGpu,
            gpuTargetMax,
            ft,
            MemoryTimings,
            cpuTemp,
            Safety.HardMaxThermalC,
            _lastAdvisorContext);

        if (IsFpsAdvisorView && (_enthusiastTickCounter % 2 == 0))
        {
            SessionSummary = _fpsAdvisor.BuildSessionSummary(_lastAdvisorContext);
        }
    }
}
