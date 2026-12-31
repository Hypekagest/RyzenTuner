using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.17 Universal Fleet Watchdog &amp; Black-Box Flight Recorder (ALL Ryzen 3000/4000/5000/7000/8000G/9000):
/// - Detects silent hard-reboots/black-screens via atomic session_blackbox.json even when Windows logs ZERO WHEA!
/// - Correlates Kernel-Power 41, EventLog 6008, BugCheck 1001, recent Minidumps &amp; surviving AMD SMCA banks.
/// - Tracks software crashes, UI latency stutters, SMU rejections, ADLX errors, TDR &amp; WHEA, and automatically
///   streams anonymized digests into the single centralized /watchdog/feed endpoint.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly DiagnosticWatchdogService _watchdog = new();
    private readonly BlackBoxForensicsService _blackBox = new();
    private bool _isUploadingDiagnostic;
    private int _watchdogTickCounter;
    private string _watchdogStatusText = "Watchdog & Scatola Nera attivi: rileva anche riavvii improvvisi senza WHEA e aggiorna automaticamente il feed centrale.";
    private string _watchdogHealthSummary = "✓ 0 errori rilevati  •  Avvio in corso...";

    public bool IsTestBuildChannel => _watchdog.IsTestChannel;
    public string BuildChannelLabel => _watchdog.BuildChannel;

    public bool AutoWatchdogTelemetryEnabled
    {
        get => _watchdog.IsTestChannel || _appSettings.AutoWatchdogTelemetryEnabled;
        set
        {
            if (_watchdog.IsTestChannel && !value)
            {
                // TEST diagnostic build requires anonymous technical telemetry per installer consent.
                OnPropertyChanged();
                return;
            }
            if (_appSettings.AutoWatchdogTelemetryEnabled != value)
            {
                _appSettings.AutoWatchdogTelemetryEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                WatchdogStatusText = value
                    ? "Watchdog & Scatola Nera attivi: invio anonimo automatico al feed centrale."
                    : "Invio automatico disattivato (Scatola Nera e log locale restano sempre attivi).";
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
        _watchdog.Record("BOOT", $"RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} [{_watchdog.BuildChannel}] | CPU={Topology.ProcessorName} ({Safety.Codename}, {Topology.PhysicalCores}C/{Topology.LogicalProcessors}T)");
        string gpuBootInfo = IsNvidiaGpuDetected && !IsRadeonGpuSupported
            ? $"GPU={NvidiaGpu.AdapterName} (NVIDIA NVML={NvidiaGpu.IsNvmlAvailable}, Supported={NvidiaGpu.Safety.IsSupported})"
            : $"GPU={RadeonGpu.AdapterName} ({RadeonGpu.VendorName}, Supported={RadeonGpu.Safety.IsSupported})";
        _watchdog.Record("BOOT", $"{gpuBootInfo} | Admin={_smuBridge.IsRunningAsAdmin} | PawnIO={_smuBridge.PawnIoDriverInstalled} | ZenStates={_smuBridge.ZenStatesCoreLoaded} | SmuLive={_smuBridge.LiveSmuWriteReady}");

        if (_watchdog.ConsumePendingCrash())
        {
            WatchdogStatusText = "⚠ Rilevato crash software della sessione precedente: invio automatico al feed diagnostico...";
            AppendLog("[Watchdog] Rilevato crash software della sessione precedente — invio automatico pronto.");
        }

        // Check Black-Box for silent hard-reboot / BSOD / power-cut in the previous session!
        var hardReboot = _blackBox.CheckPreviousSessionAndCollectForensics(
            readMcaBanks: () => _smuBridge.ReadMcaHardwareErrors(),
            queryWindowsEventLogs: true);

        if (hardReboot != null)
        {
            _watchdog.RecordHardRebootForensics(hardReboot);

            // Auto-heal Profiles Table & active profile to break infinite crash loops!
            bool wasManualCrash = hardReboot.PreviousSession.ActiveMode.Contains("Manual", StringComparison.OrdinalIgnoreCase);
            bool wasIdleCoCrash = hardReboot.WasIdleCrash && hardReboot.PreviousSession.PerCoreCoSummary.Contains('-');
            string healNote = HealProfilesTableAfterCrash(
                isManualFreqCrash: wasManualCrash || hardReboot.PreviousSession.LastClockMHz >= Safety.DefaultAllCoreFreqMHz + 150,
                crashedFreqMHz: Math.Max(hardReboot.PreviousSession.ManualFreqMHz, (int)Math.Round(hardReboot.PreviousSession.LastClockMHz)),
                isIdleCoCrash: wasIdleCoCrash);

            // P1-17: Reset persisted Hybrid OC target & BOTH AMD Radeon and NVIDIA GeForce GPU settings after real system crash!
            ResetHybridTargetSettingsAfterCrash();
            ResetRadeonProfileAfterSystemOrDriverCrash("Crash / riavvio imprevisto di sistema");
            ResetNvidiaProfileAfterSystemOrDriverCrash("Crash / riavvio imprevisto di sistema");

            string banner = $"⚠ SCATOLA NERA: rilevato riavvio imprevisto! {hardReboot.ProbableCause}" +
                            (string.IsNullOrEmpty(healNote) ? string.Empty : $" | Auto-cura: {healNote}") +
                            " | Hybrid OC & GPU riportati a default per sicurezza.";
            WatchdogStatusText = banner;
            LastSmuActionBanner = banner;
            AppendLog($"[Scatola Nera] {hardReboot.CompactSummary}");
            if (!string.IsNullOrEmpty(healNote)) AppendLog($"[Scatola Nera Auto-Cura] {healNote}");
        }

        // Arm Black-Box immediately for this new session (CleanExit=false until graceful close)
        WriteBlackBoxHeartbeatNow(scanMonitors: true);
        WatchdogHealthSummary = _watchdog.GetLiveHealthSummary();
    }

    private void WriteBlackBoxHeartbeatNow(bool scanMonitors)
    {
        string coSummary = string.Join(",", Cores.Select(c => $"C{c.CoreIndex}:{c.CurveOptimizerOffset}"));
        _blackBox.WriteHeartbeat(
            cpuModel: Topology.ProcessorName,
            cpuCodename: Safety.Codename,
            gpuModel: RadeonGpu.AdapterName,
            activeMode: ActiveMode.ToString(),
            activeProfileName: ActiveProfileDisplay,
            perCoreCoSummary: coSummary,
            manualFreqMHz: ActiveManualFreqMHz,
            manualVoltageV: ActiveManualVoltageV,
            loadPct: AverageLoadPercent,
            tempC: LiveTempValue,
            vcoreDisplay: $"{LiveVcoreDisplay} [{LiveVcoreSub}]",
            clockMHz: PeakClockMHz,
            lastSmuCommand: _smuBridge.LastCommandSent,
            smuTimeouts: _smuBridge.TotalSensorTimeouts,
            scanMonitors: scanMonitors);
    }

    public void MarkWatchdogCleanExit()
    {
        _blackBox.MarkCleanExit();
    }

    private void TickDiagnosticWatchdog()
    {
        _watchdogTickCounter++;
        if (_watchdogTickCounter % 5 != 0) return;

        // Refresh Black-Box every 10s (scan co-running monitor processes every 60s)
        if (_watchdogTickCounter % 10 == 0)
        {
            WriteBlackBoxHeartbeatNow(scanMonitors: _watchdogTickCounter % 60 == 0);
        }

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
        OnPropertyChanged(nameof(CanUploadDiagnostic));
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
            radeonLearnedSummary: RadeonLearnedLimitsSummary,
            nvidiaGpu: NvidiaGpu);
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
        WatchdogStatusText = "Raccolta anomalie, prestazioni, Scatola Nera e dump SMU in corso...";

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
