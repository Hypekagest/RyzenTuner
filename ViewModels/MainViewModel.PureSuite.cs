using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// RyzenTuner Pure Hardware Edition v5.2.0 — Pro Silicon Suite:
/// - Tray Low-Power Mode (4.5s background throttle when minimized without Hybrid OC)
/// - Pre-Apply Hardware Diff Preview + 15s Dead-Man Switch snapshot/rollback
/// - S3 Sleep / Hibernate Resume SMU Drift Guard
/// - Dynamic CCD0/CCD1 Silicon Heatmap
/// - Native DRAM Latency (ns) &amp; Bandwidth (GB/s) Micro-Benchmark
/// - Idle / Light-Load C-State CO Stability Verifier ("Anti-Reboot a Riposo")
/// - Cooperative Read-Only Bridge for HypeBoost v4.0 (%LocalAppData%\RyzenTuner\live_status.json)
/// - Shareable SHA-256 Verified .rtprofile Hardware Export / Import
/// </summary>
public sealed partial class MainViewModel
{
    private readonly PowerResumeGuardService _powerResumeGuard = new();
    private readonly DramMicroBenchmarkService _dramMicroBench = new();
    private readonly IdleCStateVerifierService _idleCStateVerifier = new();
    private readonly HypeBoostBridgeService _hypeBoostBridge = new();
    private HypeBoostBridgeServer? _hypeBoostIpcServer;
    private bool _hypeBoostIpcSessionActive;
    private AppliedCpuSnapshot? _preBridgeCpuSnapshot;
    private RadeonTuningProfile? _preBridgeRadeonSnapshot;
    private NvidiaTuningProfile? _preBridgeNvidiaSnapshot;
    private string _hypeBoostIpcStatusText = "Server IPC disattivato (opt-in — nessuna pipe aperta). Attivalo per sincronizzare CPU/GPU con HypeBoost.";
    private readonly YCruncherIntegrationService _yCruncherService = new();

    private YCruncherPresetOption _selectedYCruncherPreset = YCruncherIntegrationService.Presets[0];
    private string _yCruncherDetectedPath = string.Empty;
    private string _yCruncherStatusText = "Non rilevato: clicca 'Scarica y-cruncher' o 'Importa ZIP' per certificazione CoreCycler-class.";
    private bool _isYCruncherDownloading;

    // X3D Pro Optimizer state
    private IReadOnlyList<X3dThermalBoostPreset> _x3dThermalPresets = Array.Empty<X3dThermalBoostPreset>();
    private X3dThermalBoostPreset? _selectedX3dThermalPreset;
    private X3dVsocFclkAdvice _x3dVsocAdvice = new();
    private X3dPlatformHealthReport _x3dHealthReport = new();
    private int _ccd0BulkCoValue = -20;
    private int _ccd1BulkCoValue = -15;
    private string _x3dActionStatusText = string.Empty;

    private CancellationTokenSource? _dramMicroBenchCts;
    private CancellationTokenSource? _idleCStateCts;

    private bool _isWindowHiddenInTray;
    private AppliedCpuSnapshot? _lastAppliedCpuSnapshot;
    private RadeonTuningProfile? _lastAppliedRadeonSnapshot;

    private string _pendingCpuDiffText = "Nessuna modifica CPU in sospeso.";
    private bool _hasPendingCpuDiff;
    private bool _pendingCpuNeedsDeadMan;

    private string _pendingGpuDiffText = "Nessuna modifica GPU in sospeso.";
    private bool _hasPendingGpuDiff;
    private bool _pendingGpuNeedsDeadMan;

    private string _powerResumeStatusText = "🛡 S3 Sleep/Resume Guard attivo: controlla lo SMU al risveglio dalla sospensione.";

    // DRAM Micro-Benchmark state
    private bool _isDramMicroBenchRunning;
    private double _dramMicroBenchProgress;
    private string _dramMicroBenchStatus = "Pronto: misura latenza DRAM reale (ns) e banda Read/Write/Copy (GB/s) senza AIDA64.";
    private DramMicroBenchResult? _dramMicroBenchBaseline;
    private DramMicroBenchResult? _latestDramMicroBench;
    private string _dramMicroBenchDeltaText = string.Empty;

    // Idle C-State CO Verifier state
    private bool _isIdleCStateRunning;
    private double _idleCStateProgress;
    private int _idleCStateDurationSec = 90;
    private string _idleCStateStatus = "Pronto: testa i transitori rapidi C0↔C6 core-per-core per individuare CO instabili a riposo.";
    private IdleCStateVerificationReport? _lastIdleCStateReport;

    private string _shareableProfileStatusText = "Esporta o importa profili hardware .rtprofile firmati SHA-256 con clamp automatico di sicurezza.";

    public ObservableCollection<CcdHeatmapGroup> CcdHeatmapGroups { get; } = new();

    // =========================================================================
    // 1. TRAY LOW-POWER MODE & SETTINGS TOGGLES
    // =========================================================================
    public bool TrayLowPowerModeEnabled
    {
        get => _appSettings.TrayLowPowerModeEnabled;
        set
        {
            if (_appSettings.TrayLowPowerModeEnabled != value)
            {
                _appSettings.TrayLowPowerModeEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                UpdateTelemetryPollingCadence();
            }
        }
    }

    public bool DeadManSwitchEnabled
    {
        get => _appSettings.DeadManSwitchEnabled;
        set
        {
            if (_appSettings.DeadManSwitchEnabled != value)
            {
                _appSettings.DeadManSwitchEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }

    public bool SleepResumeGuardEnabled
    {
        get => _appSettings.SleepResumeGuardEnabled;
        set
        {
            if (_appSettings.SleepResumeGuardEnabled != value)
            {
                _appSettings.SleepResumeGuardEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                PowerResumeStatusText = value
                    ? "🛡 S3 Sleep/Resume Guard attivo: controlla lo SMU al risveglio dalla sospensione."
                    : "S3 Sleep/Resume Guard disattivato.";
            }
        }
    }

    public bool HypeBoostBridgeEnabled
    {
        get => _appSettings.HypeBoostBridgeEnabled;
        set
        {
            if (_appSettings.HypeBoostBridgeEnabled != value)
            {
                _appSettings.HypeBoostBridgeEnabled = value;
                _hypeBoostBridge.Enabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                OnPropertyChanged(nameof(HypeBoostBridgeStatusText));
            }
        }
    }

    public string HypeBoostBridgeStatusText => HypeBoostBridgeEnabled
        ? $"✓ Telemetria live attiva → {_hypeBoostBridge.StatusFilePath} (Micro-HUD HypeBoost)"
        : "Telemetria live Micro-HUD disattivata.";

    public bool EnableHypeBoostIpcServer
    {
        get => _appSettings.EnableHypeBoostIpcServer;
        set
        {
            if (_appSettings.EnableHypeBoostIpcServer != value)
            {
                _appSettings.EnableHypeBoostIpcServer = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                ApplyHypeBoostIpcServerState(value);
            }
        }
    }

    public string HypeBoostIpcStatusText
    {
        get => _hypeBoostIpcStatusText;
        private set { _hypeBoostIpcStatusText = value; OnPropertyChanged(); }
    }

    public bool IsHypeBoostIpcRunning => _hypeBoostIpcServer?.IsRunning == true;

    /// <summary>
    /// Set to true by MainWindow once the WPF UI Dispatcher pump is active.
    /// Avoids cross-thread DependencyObject access on Application.MainWindow from the IPC pipe thread.
    /// </summary>
    public bool IsUiDispatcherRunning { get; set; }

    private void ApplyHypeBoostIpcServerState(bool enabled)
    {
        if (_hypeBoostIpcServer == null) return;
        if (enabled)
        {
            _hypeBoostIpcServer.Start();
            HypeBoostIpcStatusText = "✓ Server IPC attivo in ascolto locale (HypeBoost_RyzenTuner_IPC_v1 — ACL utente corrente/Admin).";
            AppendLog("[HypeBoost IPC] Server Named Pipe avviato su HypeBoost_RyzenTuner_IPC_v1.");
        }
        else
        {
            _hypeBoostIpcServer.Stop();
            HypeBoostIpcStatusText = "Server IPC disattivato (opt-in — nessuna pipe aperta). Attivalo per sincronizzare CPU/GPU con HypeBoost.";
            AppendLog("[HypeBoost IPC] Server Named Pipe disattivato.");
        }
        OnPropertyChanged(nameof(IsHypeBoostIpcRunning));
    }

    public HypeBoostBridgeResponse HandleHypeBoostIpcRequest(HypeBoostBridgeRequest req)
    {
        string version = AutoUpdateService.GetCurrentAppVersion();
        string action = (req.Action ?? string.Empty).Trim().ToUpperInvariant();

        if (action == "PING")
        {
            return new HypeBoostBridgeResponse
            {
                Success = true,
                ServerApp = "RyzenTuner Pure",
                ServerVersion = version,
                Message = "Bridge IPC attivo e pronto a sincronizzare CPU/GPU."
            };
        }

        if (action == "ENGAGE_GAMING")
        {
            HypeBoostBridgeResponse ExecuteEngage()
            {
                string gameLabel = string.IsNullOrWhiteSpace(req.GameName) ? "HypeBoost Session" : req.GameName.Trim();
                bool cpuApplied = false;
                bool gpuApplied = false;

                if (!_hypeBoostIpcSessionActive)
                {
                    _preBridgeCpuSnapshot = CaptureCurrentCpuSnapshot();
                    _preBridgeRadeonSnapshot = CaptureCurrentRadeonSnapshot();
                    if (IsNvidiaGpuSupported && NvidiaProfile != null)
                    {
                        _preBridgeNvidiaSnapshot = new NvidiaTuningProfile
                        {
                            Name = NvidiaProfile.Name,
                            CoreClockOffsetMHz = NvidiaProfile.CoreClockOffsetMHz,
                            VramClockOffsetMHz = NvidiaProfile.VramClockOffsetMHz,
                            PowerLimitPercent = NvidiaProfile.PowerLimitPercent,
                            MinClockLockMHz = NvidiaProfile.MinClockLockMHz,
                            FixedFanEnabled = NvidiaProfile.FixedFanEnabled,
                            FixedFanPercent = NvidiaProfile.FixedFanPercent
                        };
                    }
                }

                if (req.EnableCpuProfile)
                {
                    var row = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase))
                              ?? ProfilesTable.FirstOrDefault(r => r.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase));
                    if (row != null)
                    {
                        var cpuRes = ApplyProfileTableRowAsSessionOverride(row);
                        cpuApplied = cpuRes.Success || cpuRes.SimulatedOnly;
                    }
                }

                if (req.EnableGpuProfile)
                {
                    if (IsRadeonGpuSupported)
                    {
                        var gamingRadeon = RadeonSavedProfiles.FirstOrDefault(p =>
                            !string.IsNullOrWhiteSpace(p.Name) &&
                            (p.Name.Contains("Gaming", StringComparison.OrdinalIgnoreCase) ||
                             p.Name.Contains("Game", StringComparison.OrdinalIgnoreCase) ||
                             p.Name.Contains("OC", StringComparison.OrdinalIgnoreCase)));
                        if (gamingRadeon != null)
                        {
                            LoadRadeonProfileIntoEditor(gamingRadeon, persistActive: false);
                        }
                        var gpuRes = ApplyRadeonProfileLive();
                        gpuApplied = gpuRes.Success || gpuRes.SimulatedOnly;
                    }
                    else if (IsNvidiaGpuSupported)
                    {
                        var gpuRes = ApplyNvidiaProfileLive();
                        gpuApplied = gpuRes.Success || gpuRes.SimulatedOnly;
                    }
                }

                _hypeBoostIpcSessionActive = true;
                PublishHypeBoostBridgeTick();
                string summary = $"Profilo Gaming sincronizzato per '{gameLabel}' (CPU: {(cpuApplied ? "ON" : "skip")}, GPU: {(gpuApplied ? "ON" : "skip")}).";
                HypeBoostIpcStatusText = $"✓ Connesso · {summary}";
                AppendLog($"[HypeBoost IPC] {summary}");
                return new HypeBoostBridgeResponse
                {
                    Success = true,
                    ServerApp = "RyzenTuner Pure",
                    ServerVersion = version,
                    CpuProfileApplied = cpuApplied,
                    GpuProfileApplied = gpuApplied,
                    Message = summary
                };
            }

            var dispatcher = IsUiDispatcherRunning ? Application.Current?.Dispatcher : null;
            return dispatcher != null && !dispatcher.CheckAccess()
                ? dispatcher.Invoke(ExecuteEngage)
                : ExecuteEngage();
        }

        if (action == "DISENGAGE_GAMING")
        {
            HypeBoostBridgeResponse ExecuteDisengage()
            {
                if (!_hypeBoostIpcSessionActive)
                {
                    return new HypeBoostBridgeResponse
                    {
                        Success = true,
                        ServerApp = "RyzenTuner Pure",
                        ServerVersion = version,
                        Message = "Nessuna sessione Bridge attiva da ripristinare."
                    };
                }

                _hypeBoostIpcSessionActive = false;
                if (_preBridgeCpuSnapshot != null)
                {
                    var snap = _preBridgeCpuSnapshot;
                    _preBridgeCpuSnapshot = null;
                    RollbackCpuToSnapshot(snap, "HypeBoost DISENGAGE_GAMING");
                }
                if (_preBridgeRadeonSnapshot != null && IsRadeonGpuSupported)
                {
                    var gSnap = _preBridgeRadeonSnapshot;
                    _preBridgeRadeonSnapshot = null;
                    RollbackRadeonToSnapshot(gSnap);
                }
                if (_preBridgeNvidiaSnapshot != null && IsNvidiaGpuSupported)
                {
                    NvidiaProfile = _preBridgeNvidiaSnapshot;
                    _preBridgeNvidiaSnapshot = null;
                    ApplyNvidiaProfileLive();
                }

                PublishHypeBoostBridgeTick();
                string msg = "Profili CPU & GPU Desktop ripristinati su comando di HypeBoost.";
                HypeBoostIpcStatusText = $"✓ Server IPC attivo · {msg}";
                AppendLog($"[HypeBoost IPC] {msg}");
                return new HypeBoostBridgeResponse
                {
                    Success = true,
                    ServerApp = "RyzenTuner Pure",
                    ServerVersion = version,
                    Message = msg
                };
            }

            var dispatcher = IsUiDispatcherRunning ? Application.Current?.Dispatcher : null;
            return dispatcher != null && !dispatcher.CheckAccess()
                ? dispatcher.Invoke(ExecuteDisengage)
                : ExecuteDisengage();
        }

        return new HypeBoostBridgeResponse
        {
            Success = false,
            ServerApp = "RyzenTuner Pure",
            ServerVersion = version,
            Message = $"Comando IPC sconosciuto: {action}"
        };
    }

    public bool IsHypeBoostInstalled => HypeBoostBridgeService.FindInstalledHypeBoostExe() != null;

    public string LaunchHypeBoostCompanion()
    {
        HypeBoostBridgeService.TryLaunchHypeBoost(out string msg);
        LastSmuActionBanner = msg;
        AppendLog($"[HypeSuite] {msg}");
        return msg;
    }

    public bool IsWindowHiddenInTray => _isWindowHiddenInTray;

    /// <summary>
    /// True when minimized/hidden in tray, TrayLowPowerMode is enabled, Hybrid OC is OFF, and no active tuner is running.
    /// Throttles telemetry timer from 1.0s to 4.5s and skips non-critical polling for near-zero gaming overhead.
    /// </summary>
    public bool IsTrayLowPowerActive =>
        _isWindowHiddenInTray &&
        TrayLowPowerModeEnabled &&
        !HybridOcEnabled &&
        !IsAnyExclusiveOperationRunning;

    public int CurrentTelemetryIntervalMs => IsTrayLowPowerActive ? 4500 : 1000;

    public void SetWindowHiddenInTray(bool hidden)
    {
        if (_isWindowHiddenInTray != hidden)
        {
            _isWindowHiddenInTray = hidden;
            OnPropertyChanged(nameof(IsWindowHiddenInTray));
            UpdateTelemetryPollingCadence();
        }
    }

    public void UpdateTelemetryPollingCadence()
    {
        OnPropertyChanged(nameof(IsTrayLowPowerActive));
        OnPropertyChanged(nameof(CurrentTelemetryIntervalMs));
        if (_telemetryTimer != null)
        {
            var desired = TimeSpan.FromMilliseconds(CurrentTelemetryIntervalMs);
            if (_telemetryTimer.Interval != desired)
            {
                _telemetryTimer.Interval = desired;
            }
        }
    }

    // =========================================================================
    // 2. PRE-APPLY HARDWARE DIFF PREVIEW & DEAD-MAN SWITCH ROLLBACK
    // =========================================================================
    public string PendingCpuDiffText { get => _pendingCpuDiffText; private set { _pendingCpuDiffText = value; OnPropertyChanged(); } }
    public bool HasPendingCpuDiff { get => _hasPendingCpuDiff; private set { _hasPendingCpuDiff = value; OnPropertyChanged(); } }
    public bool PendingCpuNeedsDeadMan { get => _pendingCpuNeedsDeadMan; private set { _pendingCpuNeedsDeadMan = value; OnPropertyChanged(); } }

    public string PendingGpuDiffText { get => _pendingGpuDiffText; private set { _pendingGpuDiffText = value; OnPropertyChanged(); } }
    public bool HasPendingGpuDiff { get => _hasPendingGpuDiff; private set { _hasPendingGpuDiff = value; OnPropertyChanged(); } }
    public bool PendingGpuNeedsDeadMan { get => _pendingGpuNeedsDeadMan; private set { _pendingGpuNeedsDeadMan = value; OnPropertyChanged(); } }

    public void RefreshPendingHardwareDiffs()
    {
        if (SelectedProfile != null)
        {
            var cpuDiff = HardwareDiffBuilder.BuildCpuDiff(_lastAppliedCpuSnapshot, SelectedProfile, Safety);
            PendingCpuDiffText = cpuDiff.SummaryLine;
            HasPendingCpuDiff = cpuDiff.HasChanges;
            PendingCpuNeedsDeadMan = cpuDiff.RequiresDeadManSwitch;
        }
        else
        {
            PendingCpuDiffText = "Nessun profilo attivo.";
            HasPendingCpuDiff = false;
            PendingCpuNeedsDeadMan = false;
        }

        if (_radeonProfile != null && RadeonGpu?.Safety != null)
        {
            var gpuDiff = HardwareDiffBuilder.BuildRadeonDiff(_lastAppliedRadeonSnapshot, _radeonProfile, RadeonGpu.Safety);
            PendingGpuDiffText = gpuDiff.SummaryLine;
            HasPendingGpuDiff = gpuDiff.HasChanges;
            PendingGpuNeedsDeadMan = gpuDiff.RequiresDeadManSwitch;
        }
        else
        {
            PendingGpuDiffText = "Nessuna modifica GPU in sospeso.";
            HasPendingGpuDiff = false;
            PendingGpuNeedsDeadMan = false;
        }
    }

    public AppliedCpuSnapshot? CaptureCurrentCpuSnapshot() =>
        _lastAppliedCpuSnapshot ?? (SelectedProfile != null ? AppliedCpuSnapshot.FromProfile(SelectedProfile) : null);

    public void RecordVerifiedCpuSnapshot()
    {
        if (SelectedProfile != null)
        {
            _lastAppliedCpuSnapshot = AppliedCpuSnapshot.FromProfile(SelectedProfile);
            RefreshPendingHardwareDiffs();
        }
    }

    public bool ShouldTriggerCpuDeadManSwitch()
    {
        if (!DeadManSwitchEnabled || SelectedProfile == null) return false;
        var diff = HardwareDiffBuilder.BuildCpuDiff(_lastAppliedCpuSnapshot, SelectedProfile, Safety);
        return diff.RequiresDeadManSwitch;
    }

    public SmuApplyResult RollbackCpuToSnapshot(AppliedCpuSnapshot? previousSnapshot, string reason)
    {
        if (previousSnapshot == null || SelectedProfile == null)
        {
            return RevertToSafeStockInternal(reason);
        }

        SelectedProfile.Mode = previousSnapshot.Mode;
        SelectedProfile.PptWatts = previousSnapshot.PptW;
        SelectedProfile.TdcAmps = previousSnapshot.TdcA;
        SelectedProfile.EdcAmps = previousSnapshot.EdcA;
        SelectedProfile.ThermalThrottleLimitC = previousSnapshot.ThermalLimitC;
        SelectedProfile.MaxBoostOverrideMHz = previousSnapshot.BoostOverrideMHz;
        SelectedProfile.ManualAllCoreFreqMHz = previousSnapshot.ManualFreqMHz;
        SelectedProfile.ManualVoltageV = previousSnapshot.ManualVoltageV;
        SelectedProfile.PerCoreCoOffsets = new Dictionary<int, int>(previousSnapshot.PerCoreCoOffsets);
        ApplySelectedProfileToCoreView();
        RaiseProfilePropertyChanges();

        var res = previousSnapshot.Mode == OperatingMode.StockEco
            ? RevertToSafeStockInternal(reason)
            : ApplyActiveModeToSmu(explicitUserResumeAutomations: false);

        if (res.IsFullyVerified)
        {
            _lastAppliedCpuSnapshot = previousSnapshot;
            RefreshPendingHardwareDiffs();
        }

        LastSmuActionBanner = $"↺ Dead-Man Switch Rollback ({reason}): {res.Message}";
        AppendLog(LastSmuActionBanner);
        return res;
    }

    public RadeonTuningProfile? CaptureCurrentRadeonSnapshot()
    {
        var src = _lastAppliedRadeonSnapshot ?? _radeonProfile;
        if (src == null) return null;
        return new RadeonTuningProfile
        {
            Name = src.Name,
            MinCoreClockMHz = src.MinCoreClockMHz,
            MaxCoreClockMHz = src.MaxCoreClockMHz,
            CoreVoltageOrOffsetMv = src.CoreVoltageOrOffsetMv,
            VramClockMHz = src.VramClockMHz,
            VramFastTiming = src.VramFastTiming,
            PowerLimitPercent = src.PowerLimitPercent,
            ZeroRpmEnabled = src.ZeroRpmEnabled,
            FixedFanSpeedEnabled = src.FixedFanSpeedEnabled,
            FixedFanSpeedPercent = src.FixedFanSpeedPercent,
            CustomFanCurveEnabled = src.CustomFanCurveEnabled,
            FanTempsC = (int[])src.FanTempsC.Clone(),
            FanSpeedsPct = (int[])src.FanSpeedsPct.Clone()
        };
    }

    public void RecordVerifiedRadeonSnapshot()
    {
        _lastAppliedRadeonSnapshot = CaptureCurrentRadeonSnapshotFromActive();
        RefreshPendingHardwareDiffs();
    }

    private RadeonTuningProfile? CaptureCurrentRadeonSnapshotFromActive()
    {
        if (_radeonProfile == null) return null;
        return new RadeonTuningProfile
        {
            Name = _radeonProfile.Name,
            MinCoreClockMHz = _radeonProfile.MinCoreClockMHz,
            MaxCoreClockMHz = _radeonProfile.MaxCoreClockMHz,
            CoreVoltageOrOffsetMv = _radeonProfile.CoreVoltageOrOffsetMv,
            VramClockMHz = _radeonProfile.VramClockMHz,
            VramFastTiming = _radeonProfile.VramFastTiming,
            PowerLimitPercent = _radeonProfile.PowerLimitPercent,
            ZeroRpmEnabled = _radeonProfile.ZeroRpmEnabled,
            FixedFanSpeedEnabled = _radeonProfile.FixedFanSpeedEnabled,
            FixedFanSpeedPercent = _radeonProfile.FixedFanSpeedPercent,
            CustomFanCurveEnabled = _radeonProfile.CustomFanCurveEnabled,
            FanTempsC = (int[])_radeonProfile.FanTempsC.Clone(),
            FanSpeedsPct = (int[])_radeonProfile.FanSpeedsPct.Clone()
        };
    }

    public bool ShouldTriggerRadeonDeadManSwitch()
    {
        if (!DeadManSwitchEnabled || _radeonProfile == null || RadeonGpu?.Safety == null) return false;
        var diff = HardwareDiffBuilder.BuildRadeonDiff(_lastAppliedRadeonSnapshot, _radeonProfile, RadeonGpu.Safety);
        return diff.RequiresDeadManSwitch;
    }

    public string RollbackRadeonToSnapshot(RadeonTuningProfile? snapshot)
    {
        if (_radeonBridge == null || !IsRadeonGpuSupported) return "GPU Radeon non attiva.";
        if (snapshot == null)
        {
            ResetRadeonToStockLive();
            return "GPU ripristinata a Stock (Dead-Man Switch).";
        }

        _radeonProfile = snapshot;
        OnPropertyChanged(nameof(RadeonProfile));
        OnPropertyChanged(nameof(RadeonMinClockMHz));
        OnPropertyChanged(nameof(RadeonMaxClockMHz));
        OnPropertyChanged(nameof(RadeonVoltageMv));
        OnPropertyChanged(nameof(RadeonVramClockMHz));
        OnPropertyChanged(nameof(RadeonVramFastTiming));
        OnPropertyChanged(nameof(RadeonPowerLimitPct));
        OnPropertyChanged(nameof(RadeonZeroRpm));
        OnPropertyChanged(nameof(RadeonFixedFanEnabled));
        OnPropertyChanged(nameof(RadeonFixedFanPercent));
        OnPropertyChanged(nameof(RadeonCustomFanCurveEnabled));
        RaiseFanCurvePropsChanged();

        var res = _radeonBridge.ApplyProfileLive(snapshot);
        _lastAppliedRadeonSnapshot = CaptureCurrentRadeonSnapshotFromActive();
        RefreshPendingHardwareDiffs();
        RadeonStatusText = $"↺ Dead-Man Switch Rollback GPU: {res.Message}";
        AppendLog($"[GPU Dead-Man Switch] {RadeonStatusText}");
        return RadeonStatusText;
    }

    // =========================================================================
    // 3. S3 SLEEP / HIBERNATE RESUME SMU GUARD
    // =========================================================================
    public string PowerResumeStatusText
    {
        get => _powerResumeStatusText;
        private set { _powerResumeStatusText = value; OnPropertyChanged(); }
    }

    private void InitializePureSuiteServices()
    {
        _hypeBoostBridge.Enabled = _appSettings.HypeBoostBridgeEnabled;
        _hypeBoostIpcServer = new HypeBoostBridgeServer(HandleHypeBoostIpcRequest);
        ApplyHypeBoostIpcServerState(_appSettings.EnableHypeBoostIpcServer);
        _powerResumeGuard.SystemResumed += OnSystemPowerResumed;
        _powerResumeGuard.Attach();
        RefreshYCruncherDetection();
        InitializeX3dProOptimizer();
        RebuildCcdHeatmapGroups();
        RefreshPendingHardwareDiffs();
    }

    private void DisposePureSuiteServices()
    {
        _dramMicroBenchCts?.Cancel();
        _dramMicroBenchCts?.Dispose();
        _idleCStateCts?.Cancel();
        _idleCStateCts?.Dispose();
        _powerResumeGuard.SystemResumed -= OnSystemPowerResumed;
        _powerResumeGuard.Dispose();
        _hypeBoostIpcServer?.Dispose();
        _hypeBoostIpcServer = null;
        _hypeBoostBridge.PublishStopped(AutoUpdateService.GetCurrentAppVersion(), Topology.ProcessorName);
        _hypeBoostBridge.Dispose();
    }

    private void OnSystemPowerResumed(object? sender, DateTime resumeUtc)
    {
        if (!SleepResumeGuardEnabled) return;
        _ = HandleSystemResumeAsync(resumeUtc);
    }

    public async Task HandleSystemResumeAsync(DateTime resumeUtc)
    {
        try
        {
            // Give Windows ACPI / SMU 2.5s to stabilize after wake from S3/Modern Standby
            await Task.Delay(2500);
            if (_hwCoordinator.IsBusy || !_hwCoordinator.CanRunBackgroundAutomation) return;

            var postSensors = await Task.Run(() => _smuBridge.ReadLiveSensors());
            var postBios = await Task.Run(() => _smuBridge.ReadBiosSmuSync());

            var drift = PowerResumeGuardService.EvaluateResumeDrift(
                _lastAppliedCpuSnapshot,
                postSensors,
                postBios.IsLiveData ? postBios.LivePerCoreCo : null,
                postWakeManualOcActive: postBios.IsLiveData ? postBios.IsManualOcActive : null,
                allowAutoReapplyManualOc: false);

            var disp = Application.Current?.Dispatcher;
            void UpdateUiAndReapply()
            {
                if (!drift.DriftDetected)
                {
                    PowerResumeStatusText = $"✓ Risveglio {resumeUtc.ToLocalTime():HH:mm:ss}: {drift.Summary}";
                    return;
                }

                if (drift.SafeToAutoReapply)
                {
                    if (!postSensors.IsLiveSmuData)
                    {
                        _smuBridge.Initialize();
                    }
                    var reRes = ApplyActiveModeToSmu(explicitUserResumeAutomations: false);
                    PowerResumeStatusText = reRes.IsFullyVerified
                        ? $"✓ Post-S3 Auto-Reapply ({resumeUtc.ToLocalTime():HH:mm:ss}): {drift.Summary} Profilo ripristinato!"
                        : $"⚠ Post-S3 ({resumeUtc.ToLocalTime():HH:mm:ss}): {drift.Summary} Re-apply: {reRes.Message}";
                }
                else
                {
                    PowerResumeStatusText = $"⚠ Post-S3 ({resumeUtc.ToLocalTime():HH:mm:ss}): {drift.Summary} (Manual OC non riapplicato automaticamente per sicurezza).";
                }
                AppendLog($"[S3 Resume Guard] {PowerResumeStatusText}");
            }

            if (disp != null && !disp.CheckAccess())
                await disp.InvokeAsync(UpdateUiAndReapply);
            else
                UpdateUiAndReapply();
        }
        catch (Exception ex)
        {
            AppendLog($"[S3 Resume Guard] Errore controllo post-risveglio: {ex.Message}");
        }
    }

    // =========================================================================
    // 4. DYNAMIC CCD / CORE SILICON HEATMAP
    // =========================================================================
    public void RebuildCcdHeatmapGroups()
    {
        CcdHeatmapGroups.Clear();
        var grouped = Cores
            .GroupBy(c => c.CcdIndex)
            .OrderBy(g => g.Key);

        bool isDualCcdX3d = Safety.IsX3D && Topology.CcdCount >= 2;
        foreach (var grp in grouped)
        {
            var list = grp.OrderBy(c => c.CoreIndex).ToList();
            var gold = list.OrderBy(c => c.CppcRank > 0 ? c.CppcRank : int.MaxValue).FirstOrDefault();
            string goldHint = gold != null && gold.CppcRank > 0 ? $"Gold Core #{gold.CoreIndex}" : $"{list.Count} core fisici";
            string roleBadge = isDualCcdX3d
                ? (grp.Key == 0 ? "3D V-CACHE (96MB)" : "FREQUENCY")
                : (Safety.IsX3D ? "3D V-CACHE" : string.Empty);
            CcdHeatmapGroups.Add(new CcdHeatmapGroup
            {
                CcdIndex = grp.Key,
                RoleBadge = roleBadge,
                Summary = $"{list.Count} Core • {goldHint}",
                Cores = list
            });
        }
        OnPropertyChanged(nameof(CcdHeatmapGroups));
    }

    // =========================================================================
    // 5. NATIVE DRAM LATENCY (ns) & BANDWIDTH (GB/s) MICRO-BENCHMARK
    // =========================================================================
    public bool IsDramMicroBenchRunning
    {
        get => _isDramMicroBenchRunning;
        private set
        {
            if (_isDramMicroBenchRunning != value)
            {
                _isDramMicroBenchRunning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanRunDramMicroBench));
                NotifyAllOperationGuardsChanged();
            }
        }
    }

    public bool CanRunDramMicroBench => !IsDramMicroBenchRunning && !IsAnyExclusiveOperationRunning;
    public double DramMicroBenchProgress { get => _dramMicroBenchProgress; private set { _dramMicroBenchProgress = value; OnPropertyChanged(); } }
    public string DramMicroBenchStatus { get => _dramMicroBenchStatus; private set { _dramMicroBenchStatus = value; OnPropertyChanged(); } }
    public DramMicroBenchResult? LatestDramMicroBench { get => _latestDramMicroBench; private set { _latestDramMicroBench = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasDramMicroBenchResult)); } }
    public bool HasDramMicroBenchResult => _latestDramMicroBench != null;
    public string DramMicroBenchDeltaText { get => _dramMicroBenchDeltaText; private set { _dramMicroBenchDeltaText = value; OnPropertyChanged(); } }

    public async Task RunDramMicroBenchAsync()
    {
        if (!CanRunDramMicroBench) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.Benchmarking, "DRAM Latency/BW Micro-Bench", out var opLease, out string reject))
        {
            DramMicroBenchStatus = reject;
            return;
        }

        IsDramMicroBenchRunning = true;
        DramMicroBenchProgress = 0;
        _dramMicroBenchCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_dramMicroBenchCts);
        using var leaseScope = opLease;

        var progress = new Progress<(string Phase, double Percent)>(p =>
        {
            DramMicroBenchStatus = p.Phase;
            DramMicroBenchProgress = p.Percent;
        });

        try
        {
            var res = await _dramMicroBench.RunAsync(Topology.L3CacheMBTotal, progress, _dramMicroBenchCts.Token);
            LatestDramMicroBench = res;
            _dramMicroBenchBaseline ??= res;
            DramMicroBenchStatus = $"✓ {res.CompactSummary} (Buffer {res.WorkingSetMB} MB in {res.ElapsedSeconds:F1}s)";
            DramMicroBenchDeltaText = DramMicroBenchmarkService.FormatDeltaSummary(_dramMicroBenchBaseline, res);
            AppendLog($"[DRAM Micro-Bench] {res.CompactSummary}");
        }
        catch (OperationCanceledException)
        {
            DramMicroBenchStatus = "Micro-Benchmark DRAM annullato.";
        }
        catch (Exception ex)
        {
            DramMicroBenchStatus = $"Errore Micro-Benchmark DRAM: {ex.Message}";
        }
        finally
        {
            IsDramMicroBenchRunning = false;
            _dramMicroBenchCts?.Dispose();
            _dramMicroBenchCts = null;
        }
    }

    public void CancelDramMicroBench() => _dramMicroBenchCts?.Cancel();

    public void SaveDramMicroBenchBaseline()
    {
        if (_latestDramMicroBench == null) return;
        _dramMicroBenchBaseline = _latestDramMicroBench;
        DramMicroBenchDeltaText = $"Baseline salvata: {_dramMicroBenchBaseline.LatencyNs:F1} ns • Read {_dramMicroBenchBaseline.ReadBandwidthGBs:F1} GB/s";
    }

    // =========================================================================
    // 6. IDLE / LIGHT-LOAD C-STATE CO STABILITY VERIFIER
    // =========================================================================
    public bool IsIdleCStateRunning
    {
        get => _isIdleCStateRunning;
        private set
        {
            if (_isIdleCStateRunning != value)
            {
                _isIdleCStateRunning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanStartIdleCState));
                NotifyAllOperationGuardsChanged();
            }
        }
    }

    public bool CanStartIdleCState => !IsIdleCStateRunning && !IsAnyExclusiveOperationRunning;
    public double IdleCStateProgress { get => _idleCStateProgress; private set { _idleCStateProgress = value; OnPropertyChanged(); } }
    public int IdleCStateDurationSec { get => _idleCStateDurationSec; set { _idleCStateDurationSec = Math.Clamp(value, 30, 300); OnPropertyChanged(); } }
    public string IdleCStateStatus { get => _idleCStateStatus; private set { _idleCStateStatus = value; OnPropertyChanged(); } }
    public bool HasIdleRecommendedBackoff => _lastIdleCStateReport?.CoreResults.Any(r => !r.Passed) == true;

    public async Task StartIdleCStateVerifyAsync()
    {
        if (!CanStartIdleCState) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "Idle C-State CO Verifier", out var opLease, out string reject))
        {
            IdleCStateStatus = reject;
            return;
        }

        IsIdleCStateRunning = true;
        IdleCStateProgress = 0;
        _idleCStateCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_idleCStateCts);
        using var leaseScope = opLease;

        var progress = new Progress<(string Status, double Percent)>(p =>
        {
            IdleCStateStatus = p.Status;
            IdleCStateProgress = p.Percent;
        });

        try
        {
            AppendLog($"[Idle C-State CO Verifier] Avvio verifica transitori C0↔C6 ({IdleCStateDurationSec}s su {Cores.Count} core)...");
            var report = await _idleCStateVerifier.RunAsync(Topology, Cores, _wheaService, IdleCStateDurationSec, progress, _idleCStateCts.Token);
            _lastIdleCStateReport = report;
            IdleCStateStatus = report.Summary;
            OnPropertyChanged(nameof(HasIdleRecommendedBackoff));

            foreach (var r in report.CoreResults)
            {
                var core = Cores.FirstOrDefault(c => c.CoreIndex == r.PhysicalCoreIndex);
                if (core == null) continue;
                core.StatusNote = r.Detail;
                if (!r.Passed)
                {
                    core.RecommendedCoOffset = r.RecommendedCoOffset;
                    core.DiagnosticState = r.NewWheaErrors > 0 ? CoreDiagnosticState.WheaDetected : CoreDiagnosticState.Unstable;
                }
            }
            AppendLog($"[Idle C-State CO Verifier] {report.Summary}");
        }
        catch (OperationCanceledException)
        {
            IdleCStateStatus = "Verifica Idle/C-State annullata.";
        }
        finally
        {
            IsIdleCStateRunning = false;
            _idleCStateCts?.Dispose();
            _idleCStateCts = null;
        }
    }

    public void CancelIdleCStateVerify() => _idleCStateCts?.Cancel();

    public string ApplyIdleRecommendedBackoff()
    {
        if (_lastIdleCStateReport == null || SelectedProfile == null)
            return "Nessun backoff Idle consigliato.";

        int updated = 0;
        foreach (var r in _lastIdleCStateReport.CoreResults.Where(x => !x.Passed))
        {
            var core = Cores.FirstOrDefault(c => c.CoreIndex == r.PhysicalCoreIndex);
            if (core != null)
            {
                core.CurveOptimizerOffset = Safety.ClampCo(r.RecommendedCoOffset);
                SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
                updated++;
            }
        }

        if (updated > 0)
        {
            SaveCurrentProfile();
            RefreshPendingHardwareDiffs();
            var res = ApplyActiveModeToSmu(explicitUserResumeAutomations: false);
            IdleCStateStatus = $"✓ Backoff CO applicato su {updated} core instabili in idle ({res.Status}).";
            AppendLog($"[Idle C-State Backoff] {IdleCStateStatus}");
        }
        return IdleCStateStatus;
    }

    // =========================================================================
    // 7. COOPERATIVE HYPEBOOST v4.0 LIVE BRIDGE
    // =========================================================================
    private void PublishHypeBoostBridgeTick()
    {
        if (!HypeBoostBridgeEnabled) return;
        var gpu = GetUnifiedLiveGpuTelemetry();
        _hypeBoostBridge.TryPublish(new HypeBoostLiveStatusSnapshot
        {
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            TimestampUtc = DateTime.UtcNow,
            Running = true,
            CpuName = Topology.ProcessorName,
            Codename = Safety.Codename,
            ActiveProfile = SelectedProfile?.Name ?? "Default",
            OperatingMode = ActiveMode.ToString(),
            HybridTier = HybridOcEnabled ? HybridOcStateBadge : "Off",
            SmuLiveReady = _smuBridge.LiveSmuWriteReady,
            TrayLowPowerMode = IsTrayLowPowerActive,
            CpuTempC = Math.Round(LiveTempValue, 1),
            VcoreV = Math.Round(LiveVcoreValue, 3),
            VdroopMv = Math.Round(ProTelemetry.CurrentVdroopMv, 1),
            ClockStretchPercent = Math.Round(ProTelemetry.ClockStretchPercent, 1),
            PptWatts = Math.Round(LivePowerValue, 1),
            PeakClockMHz = Math.Round(PeakClockMHz, 0),
            RecentWheaCount = RecentWheaCount,
            GpuName = IsRadeonGpuSupported ? (RadeonGpu?.AdapterName ?? string.Empty) : (NvidiaGpu?.AdapterName ?? string.Empty),
            GpuEdgeTempC = Math.Round(gpu.EdgeTempC, 1),
            GpuHotspotTempC = Math.Round(gpu.HotspotTempC, 1),
            GpuPowerW = Math.Round(gpu.BoardPowerWatts, 1)
        });
    }

    // =========================================================================
    // 8. SHAREABLE .RTPROFILE EXPORT / IMPORT
    // =========================================================================
    public string ShareableProfileStatusText
    {
        get => _shareableProfileStatusText;
        private set { _shareableProfileStatusText = value; OnPropertyChanged(); }
    }

    public string ExportShareableProfile(string destinationFilePath)
    {
        if (SelectedProfile == null) return "Nessun profilo CPU selezionato.";
        string path = ShareableProfileService.ExportToFile(
            destinationFilePath,
            Topology,
            SelectedProfile,
            IsRadeonGpuSupported ? _radeonProfile : null);
        ShareableProfileStatusText = $"✓ Profilo condivisibile esportato con integrità SHA-256: {Path.GetFileName(path)}";
        AppendLog($"[Shareable Profile] {ShareableProfileStatusText}");
        return ShareableProfileStatusText;
    }

    public ShareableProfileImportResult ImportShareableProfile(string sourceFilePath)
    {
        var result = ShareableProfileService.ImportFromFile(
            sourceFilePath,
            Topology,
            IsRadeonGpuSupported ? RadeonGpu?.Safety : null);

        if (result.Success && result.ImportedCpuProfile != null)
        {
            _profileService.SaveProfile(result.ImportedCpuProfile);
            Profiles.Add(result.ImportedCpuProfile);
            SelectedProfile = result.ImportedCpuProfile;
            RefreshPendingHardwareDiffs();
        }

        ShareableProfileStatusText = result.Message;
        AppendLog($"[Shareable Profile] {result.Message}");
        return result;
    }

    // =========================================================================
    // 9. 1-CLICK GUIDED Y-CRUNCHER INTEGRATION (CORECYCLER-CLASS CERTIFICATION)
    // =========================================================================
    public IReadOnlyList<YCruncherPresetOption> AvailableYCruncherPresets => YCruncherIntegrationService.Presets;

    public YCruncherPresetOption SelectedYCruncherPreset
    {
        get => _selectedYCruncherPreset;
        set
        {
            if (value != null && _selectedYCruncherPreset != value)
            {
                _selectedYCruncherPreset = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedYCruncherPresetDescription));
                if (UseExternalStressTool && !string.IsNullOrWhiteSpace(_yCruncherDetectedPath))
                {
                    ExternalToolArgs = value.ArgumentsTemplate;
                }
            }
        }
    }

    public string SelectedYCruncherPresetDescription => _selectedYCruncherPreset.Description;
    public bool IsYCruncherInstalled => !string.IsNullOrWhiteSpace(_yCruncherDetectedPath) && File.Exists(_yCruncherDetectedPath);
    public string YCruncherStatusBadge => IsYCruncherInstalled ? "✓ PRONTO" : "NON INSTALLATO";
    public string YCruncherStatusBadgeColorHex => IsYCruncherInstalled ? "#43C481" : "#E5A93C";
    public string YCruncherStatusText { get => _yCruncherStatusText; private set { _yCruncherStatusText = value; OnPropertyChanged(); } }
    public bool IsYCruncherDownloading { get => _isYCruncherDownloading; private set { _isYCruncherDownloading = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanDownloadYCruncher)); } }
    public bool CanDownloadYCruncher => !IsYCruncherDownloading;

    public void RefreshYCruncherDetection()
    {
        string? detected = _yCruncherService.DetectInstalledExecutable();
        _yCruncherDetectedPath = detected ?? string.Empty;
        OnPropertyChanged(nameof(IsYCruncherInstalled));
        OnPropertyChanged(nameof(YCruncherStatusBadge));
        OnPropertyChanged(nameof(YCruncherStatusBadgeColorHex));

        if (IsYCruncherInstalled)
        {
            YCruncherStatusText = $"Rilevato: {_yCruncherDetectedPath}";
            if (string.IsNullOrWhiteSpace(ExternalToolPath))
            {
                ExternalToolPath = _yCruncherDetectedPath;
                ExternalToolArgs = _selectedYCruncherPreset.ArgumentsTemplate;
            }
        }
        else
        {
            YCruncherStatusText = "Non rilevato: clicca 'Scarica y-cruncher' o 'Importa ZIP' per certificazione CoreCycler-class (VT3/N63/BBP).";
        }
    }

    public string ApplySelectedYCruncherPreset()
    {
        RefreshYCruncherDetection();
        if (!IsYCruncherInstalled)
        {
            YCruncherStatusText = "Installa o importa prima y-cruncher (.zip) o seleziona y-cruncher.exe manualmente.";
            return YCruncherStatusText;
        }

        ExternalToolPath = _yCruncherDetectedPath;
        ExternalToolArgs = _selectedYCruncherPreset.ArgumentsTemplate;
        UseExternalStressTool = true;
        YCruncherStatusText = $"✓ Attivo preset y-cruncher '{_selectedYCruncherPreset.Id.ToUpperInvariant()}' ({ExternalToolArgs}) — pronto per avviare Auto-Tuner!";
        AppendLog($"[y-cruncher] {YCruncherStatusText}");
        return YCruncherStatusText;
    }

    public async Task<YCruncherInstallResult> DownloadOrOpenYCruncherAsync()
    {
        if (IsYCruncherDownloading) return new YCruncherInstallResult { Success = false, Message = "Operazione già in corso." };
        IsYCruncherDownloading = true;
        try
        {
            var progress = new Progress<string>(msg => YCruncherStatusText = msg);
            var res = await _yCruncherService.TryDownloadOfficialAsync(progress, CancellationToken.None);
            RefreshYCruncherDetection();
            if (res.Success)
            {
                ApplySelectedYCruncherPreset();
            }
            else
            {
                YCruncherStatusText = res.Message;
            }
            AppendLog($"[y-cruncher] {res.Message}");
            return res;
        }
        finally
        {
            IsYCruncherDownloading = false;
        }
    }

    public YCruncherInstallResult ImportYCruncherZip(string zipPath)
    {
        var res = _yCruncherService.InstallFromLocalZip(zipPath);
        RefreshYCruncherDetection();
        if (res.Success)
        {
            ApplySelectedYCruncherPreset();
        }
        else
        {
            YCruncherStatusText = res.Message;
        }
        AppendLog($"[y-cruncher] {res.Message}");
        return res;
    }

    // =========================================================================
    // 10. RYZEN X3D PRO OPTIMIZER (5000X3D / 7000X3D / 9000X3D + VSOC/FCLK)
    // =========================================================================
    public bool IsX3dCpu => Safety.IsX3D;
    public bool IsDualCcdCpu => Topology.CcdCount >= 2;
    public string SiliconEfficiencyCardTitle => IsX3dCpu
        ? "🧬  RYZEN X3D PRO OPTIMIZER & VSOC / FCLK EFFICIENCY ADVISOR"
        : "⚡  VSOC & INFINITY FABRIC (FCLK) EFFICIENCY ADVISOR";
    public string SiliconRefreshBtnLabel => IsX3dCpu ? "🔄 Ricontrolla X3D" : "🔄 Aggiorna Stato";
    public IReadOnlyList<X3dThermalBoostPreset> X3dThermalPresets => _x3dThermalPresets;
    public X3dThermalBoostPreset? SelectedX3dThermalPreset
    {
        get => _selectedX3dThermalPreset;
        set { if (_selectedX3dThermalPreset != value) { _selectedX3dThermalPreset = value; OnPropertyChanged(); } }
    }
    public X3dVsocFclkAdvice X3dVsocAdvice { get => _x3dVsocAdvice; private set { _x3dVsocAdvice = value; OnPropertyChanged(); } }
    public X3dPlatformHealthReport X3dHealthReport { get => _x3dHealthReport; private set { _x3dHealthReport = value; OnPropertyChanged(); } }
    public int Ccd0BulkCoValue { get => _ccd0BulkCoValue; set { _ccd0BulkCoValue = Safety.ClampCo(value); OnPropertyChanged(); } }
    public int Ccd1BulkCoValue { get => _ccd1BulkCoValue; set { _ccd1BulkCoValue = Safety.ClampCo(value); OnPropertyChanged(); } }
    public string X3dActionStatusText { get => _x3dActionStatusText; private set { _x3dActionStatusText = value; OnPropertyChanged(); } }

    private void InitializeX3dProOptimizer()
    {
        _x3dThermalPresets = X3dProOptimizerService.GetThermalBoostPresets(Topology);
        _selectedX3dThermalPreset = _x3dThermalPresets.FirstOrDefault();
        OnPropertyChanged(nameof(X3dThermalPresets));
        OnPropertyChanged(nameof(SelectedX3dThermalPreset));
        RefreshX3dPlatformHealth();
        RefreshX3dLiveEfficiency(new LiveHardwareSensors());
    }

    public void RefreshX3dPlatformHealth()
    {
        X3dHealthReport = X3dProOptimizerService.EvaluatePlatformHealth(Topology, PowerPlans);
    }

    private void RefreshX3dLiveEfficiency(LiveHardwareSensors sensors)
    {
        double? vsoc = sensors.IsLiveSmuData && sensors.VsocVolts.HasValue && sensors.VsocVolts.Value > 0.3
            ? sensors.VsocVolts.Value
            : (double?)null;
        double? fclk = sensors.FclkMHz is > 500 ? sensors.FclkMHz : (MemoryTimings.FclkMHz > 500 ? MemoryTimings.FclkMHz : null);
        double? uclk = sensors.UclkMHz is > 500 ? sensors.UclkMHz : (MemoryTimings.UclkMHz > 500 ? MemoryTimings.UclkMHz : null);
        double? mclk = sensors.MclkMHz is > 500 ? sensors.MclkMHz : (MemoryTimings.MclkMHz > 500 ? MemoryTimings.MclkMHz : null);

        X3dVsocAdvice = X3dProOptimizerService.EvaluateVsocAndFclkEfficiency(Topology, vsoc, fclk, uclk, mclk);
    }

    public string ApplySelectedX3dThermalPreset()
    {
        if (SelectedProfile == null || SelectedX3dThermalPreset == null)
            return "Nessun preset X3D selezionato.";

        var p = SelectedX3dThermalPreset;
        SelectedProfile.Mode = OperatingMode.Pbo2CurveOptimizer;
        SelectedProfile.PptWatts = Safety.ClampPpt(p.PptWatts);
        SelectedProfile.TdcAmps = Safety.ClampTdc(p.TdcAmps);
        SelectedProfile.EdcAmps = Safety.ClampEdc(p.EdcAmps);
        SelectedProfile.ThermalThrottleLimitC = Math.Clamp(p.ThermalLimitC, 65, Safety.HardMaxThermalC);
        SelectedProfile.MaxBoostOverrideMHz = Safety.SupportsPboBoostOverride
            ? Math.Clamp(p.BoostOverrideMHz, 0, 200)
            : 0;

        foreach (var core in Cores)
        {
            int targetCo = core.CcdIndex == 0 ? p.Ccd0SuggestedCo : p.Ccd1SuggestedCo;
            int clamped = Safety.ClampCo(targetCo);
            core.CurveOptimizerOffset = clamped;
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = clamped;
        }

        SaveCurrentProfile();
        RaiseProfilePropertyChanges();
        RefreshPendingHardwareDiffs();
        var res = ApplyActiveModeToSmu(explicitUserResumeAutomations: false);

        string fmaxNote = SelectedProfile.MaxBoostOverrideMHz > 0 ? $" • Fmax +{SelectedProfile.MaxBoostOverrideMHz} MHz" : string.Empty;
        X3dActionStatusText = $"✓ Preset '{p.Name}' caricato ({SelectedProfile.PptWatts}W/{SelectedProfile.TdcAmps}A/{SelectedProfile.EdcAmps}A, {SelectedProfile.ThermalThrottleLimitC}°C{fmaxNote}) [{res.Status}].";
        LastSmuActionBanner = X3dActionStatusText;
        AppendLog($"[X3D Pro] {X3dActionStatusText}");
        return X3dActionStatusText;
    }

    public string ApplyCcdBulkCo(int ccdIndex, int coOffset)
    {
        if (SelectedProfile == null) return "Nessun profilo attivo.";
        int clamped = Safety.ClampCo(coOffset);
        int count = 0;
        foreach (var core in Cores.Where(c => c.CcdIndex == ccdIndex))
        {
            core.CurveOptimizerOffset = clamped;
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = clamped;
            count++;
        }
        if (count > 0)
        {
            SaveCurrentProfile();
            RefreshPendingHardwareDiffs();
            string role = (IsDualCcdX3d && ccdIndex == 0) ? " (3D V-Cache)" : (IsDualCcdX3d ? " (Frequency)" : string.Empty);
            X3dActionStatusText = $"✓ CO {clamped:+#;-#;0} applicato a tutti i {count} core di CCD {ccdIndex}{role}. Clicca 'Applica Live (SMU)' per attivare.";
            LastSmuActionBanner = X3dActionStatusText;
            AppendLog($"[CCD CO] {X3dActionStatusText}");
        }
        return X3dActionStatusText;
    }

    public string FixBalancedPowerPlanForX3d()
    {
        var balanced = PowerPlans.FirstOrDefault(p =>
            p.SchemeGuid == new Guid("381b4222-f694-41f0-9685-ff5bb260df2e") ||
            p.Name.Contains("Bilanciato", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains("Balanced", StringComparison.OrdinalIgnoreCase));

        if (balanced == null)
            return "Piano energetico 'Bilanciato' non trovato nel sistema.";

        bool ok = _powerPlanService.SetActivePowerPlan(balanced.SchemeGuid);
        RefreshPowerPlans();
        RefreshX3dPlatformHealth();
        X3dActionStatusText = ok
            ? $"✓ Piano energetico impostato su '{balanced.Name}' (AMD 3D V-Cache Core Parking abilitato)."
            : "Impossibile cambiare il piano energetico Windows.";
        AppendLog($"[X3D Pro] {X3dActionStatusText}");
        return X3dActionStatusText;
    }
}
