using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.11 Cross-System Diagnostic Watchdog bindings &amp; commands:
/// - Records SMU state flips, IPC timeouts/recoveries, and voltage/VID anomalies.
/// - Exports a strictly anonymized diagnostic bundle (.zip) containing system_diagnostics.json,
///   smu_raw_dump.txt, and watchdog.log.
/// - Optionally uploads the anonymized snapshot to the private diagnostic endpoint and returns
///   a short Ticket ID (e.g. RT-A3F91C) — never exposing any URL or username.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly DiagnosticWatchdogService _watchdog = new();
    private bool _isUploadingDiagnostic;
    private string _watchdogStatusText = "Watchdog attivo in background (log locale rotante + dump raw SMU/SVI2/PM). Nessun URL o dato personale nei report.";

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

    private void InitializeDiagnosticWatchdog()
    {
        _smuBridge.DiagnosticLogged += (cat, msg) => _watchdog.Record(cat, msg, 15);
        _watchdog.Record("BOOT", $"RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} | CPU={Topology.ProcessorName} ({Safety.Codename}, {Topology.PhysicalCores}C/{Topology.LogicalProcessors}T)");
        _watchdog.Record("BOOT", $"GPU={RadeonGpu.AdapterName} ({RadeonGpu.VendorName}, Supported={RadeonGpu.Safety.IsSupported}) | Admin={_smuBridge.IsRunningAsAdmin} | PawnIO={_smuBridge.PawnIoDriverInstalled} | ZenStates={_smuBridge.ZenStatesCoreLoaded} | SmuLive={_smuBridge.LiveSmuWriteReady}");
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
        string msg = $"✓ Bundle diagnostico esportato ({snapshot.TicketId}): {System.IO.Path.GetFileName(savedPath)}";
        WatchdogStatusText = msg;
        LastSmuActionBanner = msg;
        AppendLog($"[Watchdog] {msg}");
        return (snapshot.TicketId, savedPath);
    }

    public async Task<(bool Success, string TicketId, string Message)> UploadDiagnosticReportAsync()
    {
        if (IsUploadingDiagnostic)
            return (false, string.Empty, "Invio già in corso...");

        IsUploadingDiagnostic = true;
        WatchdogStatusText = "Raccolta dump SMU/SVI2/PM e invio anonimo in corso...";

        try
        {
            var snapshot = await Task.Run(BuildCurrentDiagnosticSnapshot);
            var (success, ticketId, message) = await _watchdog.UploadAnonymousDiagnosticAsync(snapshot);
            WatchdogStatusText = message;
            LastSmuActionBanner = message;
            AppendLog($"[Watchdog] {message}");
            return (success, ticketId, message);
        }
        finally
        {
            IsUploadingDiagnostic = false;
        }
    }
}
