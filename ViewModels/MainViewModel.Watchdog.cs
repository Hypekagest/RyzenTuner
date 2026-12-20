using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.14 Advanced Fleet Diagnostic &amp; Performance Watchdog bindings:
/// - Automatically consumes crash breadcrumbs from previous runs, tracks UI/SMU latency,
///   SMU write rejections, ADLX errors, and WHEA/TDR anomalies.
/// - Automatically syncs strictly anonymized digests to the centralized /watchdog/ingest feed
///   so ALL issues across ALL PCs appear in 1 single permanent /watchdog/feed report (no Ticket IDs!).
/// </summary>
public sealed partial class MainViewModel
{
    private readonly DiagnosticWatchdogService _watchdog = new();
    private bool _isUploadingDiagnostic;
    private int _watchdogTickCounter;
    private string _watchdogStatusText = "Watchdog automatico attivo: raccoglie anomalie, crash e latenza in forma anonima e aggiorna il feed centrale.";
    private string _watchdogHealthSummary = "✓ 0 errori rilevati  •  Avvio in corso...";

    public bool AutoWatchdogTelemetryEnabled
    {
        get => _appSettings.AutoWatchdogTelemetryEnabled;
        set
        {
            if (_appSettings.AutoWatchdogTelemetryEnabled != value)
            {
                _appSettings.AutoWatchdogTelemetryEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                WatchdogStatusText = value
                    ? "Watchdog automatico attivo: invio anonimo di crash, anomalie e metriche di stabilità al feed centrale."
                    : "Invio automatico disattivato (log locale sempre attivo; puoi comunque esportare lo .zip o inviare manualmente).";
            }
        }
    }

    public bool IsUploadingDiagnostic
    {
        get => _isUploadingDiagnostic;
        private set { _isUploadingDiagnostic = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanUploadDiagnostic)); }
    }

    public bool CanUploadDiagnostic => !IsUploadingDiagnostic;

    public string WatchdogStatusText
    {
        get => _watchdogStatusText;
        private set { _watchdogStatusText = value; OnPropertyChanged(); }
    }

    public string WatchdogHealthSummary
    {
        get => _watchdogHealthSummary;
        private set { _watchdogHealthSummary = value; OnPropertyChanged(); }
    }

    private void InitializeDiagnosticWatchdog()
    {
        _smuBridge.DiagnosticLogged += (cat, msg) => _watchdog.Record(cat, msg, 15);
        _watchdog.Record("BOOT", $"RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} | CPU={Topology.ProcessorName} ({Safety.Codename}, {Topology.PhysicalCores}C/{Topology.LogicalProcessors}T)");
        _watchdog.Record("BOOT", $"GPU={RadeonGpu.AdapterName} ({RadeonGpu.VendorName}, Supported={RadeonGpu.Safety.IsSupported}) | Admin={_smuBridge.IsRunningAsAdmin} | PawnIO={_smuBridge.PawnIoDriverInstalled} | ZenStates={_smuBridge.ZenStatesCoreLoaded} | SmuLive={_smuBridge.LiveSmuWriteReady}");

        if (_watchdog.ConsumePendingCrash())
        {
            WatchdogStatusText = "⚠ Rilevato crash della sessione precedente: invio automatico anonimo al feed diagnostico...";
            AppendLog("[Watchdog] Rilevato crash della sessione precedente — report pronto per l'invio automatico.");
        }

        WatchdogHealthSummary = _watchdog.GetLiveHealthSummary();
    }

    private void TickDiagnosticWatchdog()
    {
        _watchdogTickCounter++;
        if (_watchdogTickCounter % 5 != 0) return;

        WatchdogHealthSummary = _watchdog.GetLiveHealthSummary();

        if (AutoWatchdogTelemetryEnabled && !_isUploadingDiagnostic && _watchdog.ShouldAutoFlushNow())
        {
            _ = AutoFlushWatchdogAsync();
        }
    }

    private async Task AutoFlushWatchdogAsync()
    {
        if (_isUploadingDiagnostic) return;
        _isUploadingDiagnostic = true;
        try
        {
            var snapshot = await Task.Run(BuildCurrentDiagnosticSnapshot);
            var (success, message) = await _watchdog.IngestToCloudFeedAsync(snapshot, isAutoFlush: true);
            if (success)
            {
                WatchdogStatusText = message;
            }
        }
        catch { }
        finally
        {
            _isUploadingDiagnostic = false;
            OnPropertyChanged(nameof(CanUploadDiagnostic));
        }
    }

    private DiagnosticSnapshotReport BuildCurrentDiagnosticSnapshot()
    {
        return _watchdog.BuildSnapshot(
            topology: Topology,
            smuBridge: _smuBridge,
            gpu: RadeonGpu,
            liveVcoreDisplay: $"{LiveVcoreDisplay} [{LiveVcoreSub}]",
            liveTempDisplay: $"{LiveTempDisplay} [{LiveTempSub}]",
            radeonLearnedSummary: RadeonLearnedLimitsSummary);
    }

    public (string TicketId, string ZipPath) ExportDiagnosticBundleZip(string outputZipPath)
    {
        var snapshot = BuildCurrentDiagnosticSnapshot();
        string savedPath = _watchdog.ExportDiagnosticBundleZip(outputZipPath, snapshot);
        string msg = $"✓ Bundle diagnostico esportato: {System.IO.Path.GetFileName(savedPath)}";
        WatchdogStatusText = msg;
        LastSmuActionBanner = msg;
        AppendLog($"[Watchdog] {msg}");
        return (snapshot.TicketId, savedPath);
    }

    public async Task<(bool Success, string Message)> UploadDiagnosticReportAsync()
    {
        if (IsUploadingDiagnostic)
            return (false, "Invio già in corso...");

        IsUploadingDiagnostic = true;
        WatchdogStatusText = "Raccolta anomalie, prestazioni e dump SMU in corso...";

        try
        {
            var snapshot = await Task.Run(BuildCurrentDiagnosticSnapshot);
            var (success, message) = await _watchdog.IngestToCloudFeedAsync(snapshot, isAutoFlush: false);
            WatchdogStatusText = message;
            WatchdogHealthSummary = _watchdog.GetLiveHealthSummary();
            LastSmuActionBanner = message;
            AppendLog($"[Watchdog] {message}");
            return (success, message);
        }
        finally
        {
            IsUploadingDiagnostic = false;
        }
    }
}
