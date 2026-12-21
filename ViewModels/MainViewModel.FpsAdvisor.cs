using System.Collections.ObjectModel;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.24 — FPS &amp; Bottleneck Advisor (Radeon Advisor-style + deep CPU/RAM/GPU/CoD watchdog).
/// Classifies live bottlenecks in real time, records full match telemetry sessions, runs a deep
/// Windows/BIOS/RAM/GPU/CoD audit, and executes safe 1-click optimizations.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly FpsBottleneckAdvisorService _fpsAdvisor = new();
    private LiveBottleneckSnapshot _liveBottleneck = new();
    private GameSessionSummary _sessionSummary = new();
    private CodConfigAuditResult _lastCodAudit = new();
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
        ? $"🎮 Fix CoD RendererWorkerCount ({_lastCodAudit.CurrentWorkerCount} → {_lastCodAudit.RecommendedWorkerCount})"
        : "🎮 CoD Config non trovato";

    public string AdvisorGpuHeadroomText =>
        LiveBottleneck.IsGamingActive
            ? $"GPU {LiveBottleneck.GpuLoadPct}% (Margine libero: {LiveBottleneck.GpuHeadroomPct}%) • Clock {LiveBottleneck.GpuClockMHz} / {LiveBottleneck.GpuTargetMaxClockMHz} MHz"
            : (IsRadeonGpuSupported && RadeonTelemetry.IsLiveData
                ? $"GPU {RadeonTelemetry.GpuLoadPercent}% • Clock {RadeonTelemetry.CoreClockMHz} MHz"
                : "GPU in attesa di carico 3D");

    public string AdvisorLiveFpsText =>
        LiveBottleneck.CurrentFps >= 10
            ? $"{LiveBottleneck.CurrentFps:F0} FPS (1% Low {LiveBottleneck.OnePercentLowFps:F0}) • {LiveBottleneck.ActiveGameName}"
            : "In attesa gioco 3D (ETW)";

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
        SessionSummary = _fpsAdvisor.BuildSessionSummary();
    }

    public async Task RunFpsSystemAuditAsync()
    {
        if (IsFpsAuditRunning) return;
        IsFpsAuditRunning = true;
        FpsAdvisorActionBanner = "Scansione hardware/Windows/RAM/GPU/CoD in corso...";
        try
        {
            var plansSnapshot = PowerPlans.ToList();
            CodConfigAuditResult codRes = new();
            var items = await Task.Run(() => _fpsAdvisor.RunSystemAudit(
                Topology, RadeonGpu, RadeonProfile, MemoryTimings, DramStick, plansSnapshot, out codRes));

            _lastCodAudit = codRes;
            SystemAuditItems.Clear();
            foreach (var item in items) SystemAuditItems.Add(item);

            int issues = items.Count(i => i.Severity is AuditSeverity.Critical or AuditSeverity.Warning);
            FpsAdvisorActionBanner = issues > 0
                ? $"Scansione completata: trovati {issues} possibili freni FPS su {items.Count} controlli — guarda i Fix 1-Click qui sotto!"
                : $"Scansione completata: tutti i {items.Count} controlli di sistema risultano ottimali!";
            OnPropertyChanged(nameof(HasCodWorkerFixAvailable));
            OnPropertyChanged(nameof(CodFixButtonText));
            AppendLog($"[FPS Advisor] Audit completato: {issues} aree ottimizzabili su {items.Count} controlli.");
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
                if (!IsRadeonGpuSupported)
                {
                    FpsAdvisorActionBanner = "Fix RDNA Min-Clock disponibile solo su AMD Radeon RX 6000/7000/9000.";
                    return;
                }
                int targetMin = Math.Clamp(RadeonProfile.MaxCoreClockMHz - 100, RadeonGpu.Safety.MinCoreClockMHz, RadeonProfile.MaxCoreClockMHz - 50);
                RadeonProfile.MinCoreClockMHz = targetMin;
                OnPropertyChanged(nameof(RadeonMinClockMHz));
                var gpuRes = ApplyRadeonProfileLive();
                FpsAdvisorActionBanner = (gpuRes.Success && !gpuRes.SimulatedOnly)
                    ? $"Fix applicato: Min Clock GPU fissato a {targetMin} MHz (Max {RadeonProfile.MaxCoreClockMHz} MHz) — anti-downclock attivo!"
                    : $"Profilo aggiornato a Min {targetMin} MHz ({gpuRes.Message}).";
                _ = RunFpsSystemAuditAsync();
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
    /// Called every 1s from TickEnthusiastTelemetry: feeds CPU per-core load, GPU telemetry,
    /// RAM sync and ETW FPS into FpsBottleneckAdvisorService.
    /// </summary>
    private void TickFpsAdvisor(LiveHardwareSensors sensors)
    {
        if (!FpsWatchdogEnabled && !IsFpsAdvisorView) return;

        // If the Micro-HUD fast timer isn't active, sample ETW at 1 Hz while Advisor view or Watchdog is active
        FrametimeSnapshot ft = _lastFrametimeSnapshot;
        if (!GamingOverlayEnabled || !HudSettings.ShowFrametime)
        {
            if (IsFpsAdvisorView || (IsRadeonGpuSupported && RadeonTelemetry.IsLiveData && RadeonTelemetry.GpuLoadPercent >= 25))
            {
                bool hasGpuFps = IsRadeonGpuSupported && RadeonTelemetry.IsLiveData && RadeonTelemetry.CurrentFps >= 5;
                ft = _frametimeMonitor.Sample(hasGpuFps ? RadeonTelemetry.CurrentFps : null);
                _lastFrametimeSnapshot = ft;
            }
        }

        bool hasLiveGpu = IsRadeonGpuSupported && RadeonTelemetry.IsLiveData;
        int gpuTargetMax = hasLiveGpu ? RadeonProfile.MaxCoreClockMHz : 2400;
        double cpuTemp = (sensors.TctlTempC.HasValue && sensors.TctlTempC.Value > 0) ? sensors.TctlTempC.Value : LiveTempValue;

        LiveBottleneck = _fpsAdvisor.AnalyzeLiveTick(
            Cores,
            AverageLoadPercent,
            ProTelemetry,
            RadeonTelemetry,
            hasLiveGpu,
            gpuTargetMax,
            ft,
            MemoryTimings,
            cpuTemp,
            Safety.HardMaxThermalC);

        // Refresh aggregated match session summary every 3 seconds when viewing the Advisor tab or while gaming
        if (IsFpsAdvisorView && (_enthusiastTickCounter % 2 == 0))
        {
            SessionSummary = _fpsAdvisor.BuildSessionSummary();
        }
    }
}
