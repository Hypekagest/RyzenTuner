using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly NativeTelemetryService _telemetryService = new();
    private readonly WheaMonitorService _wheaService = new();
    private readonly ProfileService _profileService = new();
    private readonly HardwareBackendDetector _backendDetector = new();
    private readonly PowerPlanService _powerPlanService = new();
    private readonly BenchmarkService _benchmarkService;
    private readonly ModuleInstallerService _moduleInstaller = new();
    private readonly AppSettingsService _settingsService;
    private readonly TuningCheckpointService _checkpointService;
    private readonly StartupTaskService _startupTaskService = new();
    private readonly AppSettings _appSettings;
    private readonly SiliconMlEngine _mlEngine;
    private readonly CloudFleetService _cloudFleet = new();
    private readonly ProTelemetryAnalyzer _proTelemetryAnalyzer = new();
    private readonly RyzenSmuBridge _smuBridge;
    private readonly HybridOcEngine _hybridOcEngine;
    private readonly PerCoreStressEngine _stressEngine;
    private readonly AllCoreOcAutoTuner _allCoreAutoTuner;
    private readonly PerCoreOcAutoTuner _perCoreOcAutoTuner;
    private readonly HardwareOperationCoordinator _hwCoordinator = new();
    private readonly DispatcherTimer _telemetryTimer;

    public HardwareOperationCoordinator OperationCoordinator => _hwCoordinator;
    public HybridOcEngine HybridEngine => _hybridOcEngine;
    private readonly Dictionary<int, CoreCoSearchState> _coSearchStates = new();
    private bool _suppressActiveModeAutoApply;

    private CancellationTokenSource? _diagnosticCts;
    private CancellationTokenSource? _allCoreTuneCts;
    private CancellationTokenSource? _perCoreOcCts;
    private TuningProfile? _selectedProfile;
    private ProfileTableRow? _selectedProfileRow;
    private CoreTelemetry? _selectedCore;
    private bool _isApplyingProfile;
    private bool _isInitializing = true;
    private WindowsPowerPlan? _selectedPowerPlan;

    // Navigation (0=Control, 1=AutoTuner, 2=Hybrid/Manual, 4=BIOS/Profiles, 5=System/AI/WHEA, 8=Enthusiast, 10=DRAM, 11=GPU, 12=Settings/About)
    private int _activeNavIndex;

    private bool _isDiagnosticRunning;
    private double _diagnosticProgress;
    private string _diagnosticStatus = "Pronto: scegli la velocità e avvia l'Auto-Tuner adattivo per-core.";

    // Live Telemetry & Gauges
    private double _averageClockMHz;
    private double _peakClockMHz;
    private double _averageLoadPercent;
    private double _liveTempValue;
    private string _liveTempDisplay = "N/D";
    private string _liveTempSub = "Richiede PawnIO";
    private double _liveVcoreValue;
    private string _liveVcoreDisplay = "Auto";
    private string _liveVcoreSub = "PBO2 / BIOS";
    private double _livePowerValue;
    private string _livePowerDisplay = "-";
    private string _livePowerSub = "Limite PPT";
    private string _ramUsageText = "-";
    private string _uptimeText = "-";
    private int _recentWheaCount;
    private string _biosGuidePreview = string.Empty;
    private string _lastSmuActionBanner = string.Empty;

    // Diagnostic & Adaptive CO Settings
    private int _secondsPerCore = 20;
    private int _diagnosticPasses = 3;
    private bool _autoApplyCoBetweenPasses = true;
    private bool _enableMultiRegimeCoStress = true;
    private bool _coreCycler247Mode;
    private bool _suppressProfilesTableSave;
    private int _telemetryTickInFlight;
    private DateTime _lastHybridWheaCheckUtc = DateTime.UtcNow;
    private int _hybridWheaPollCounter;
    private WorkloadMode _selectedWorkload = WorkloadMode.GamingSim;
    private bool _useBothSmtThreads = true;
    private bool _stopOnFirstError;
    private int _coStepBack = 5;
    private int _coStepForward = 5; // Coarse-to-fine default (-5 instead of timid -2!)
    private int _bulkCoValue = -15;
    private string _newProfileName = "Custom Ryzen Profile";

    private bool _useExternalStressTool;
    private string _externalToolPath = string.Empty;
    private string _externalToolArgs = "skip-warnings stress BBP VT3 -TL:{seconds}";

    // All-Core OC Auto-Tuner state
    private bool _isAllCoreTuning;
    private double _allCoreTuneProgress;
    private string _allCoreTuneStatus = "Scegli un profilo sicuro e avvia l'Auto-Tuner All-Core per trovare frequenza e tensione ottimali.";
    private AllCoreTuningPreset _selectedAllCorePreset = AllCoreTuningPreset.BalancedDaily;
    private int _allCoreSecondsPerStep = 15;
    private int _allCoreStepMHz = 50;

    // Mode 2: Per-Core Gaming OC Auto-Tuner state
    private bool _isPerCoreGamingOcRunning;
    private double _perCoreGamingOcProgress;
    private string _perCoreGamingOcStatus = "Pronto: preserva i CO certificati, overclocca attivamente a step 25/50 MHz con doppia verifica 2/2 e aggiorna ALL (GAME), 1T-4T, 5T-8T.";
    private int _perCoreGamingSeconds = 12;
    private int _gamingOcStepMHz = 25;

    // RyzenPilot AI & Cloud Fleet state
    private int _siliconScore = 70;
    private string _siliconTierLabel = "In analisi...";
    private double _averageAiWheaRisk;
    private string _cloudStatusText = "Pronto per sincronizzare i dati globali del Cloud Fleet.";
    private string _anonymousPayloadPreview = string.Empty;

    // Hybrid OC State
    private bool _hybridOcEnabled;
    private string _hybridOcStateBadge = "Inattivo";
    private int _hybridP2EnterLoad = 50;
    private int _hybridP1ReturnLoad = 30;
    private int _hybridHysteresisSec = 2;
    private int _hybridThermalAbortC = 88;
    private bool _hybridRevertOnWhea = true;

    private ProTelemetrySnapshot _proTelemetry = new();

    public event EventHandler<(double AvgClock, double PeakClock, double AvgLoad, double VdroopMv, double TempC)>? TelemetrySampled;

    public ProTelemetrySnapshot ProTelemetry
    {
        get => _proTelemetry;
        private set { _proTelemetry = value; OnPropertyChanged(); }
    }

    public CpuTopologyInfo Topology { get; }
    public RyzenSafetyEnvelope Safety => Topology.SafetyEnvelope;
    public HardwareBackendStatus BackendStatus { get; }
    public RyzenSmuBridge SmuBridge => _smuBridge;

    public ObservableCollection<CoreTelemetry> Cores { get; } = new();
    public ObservableCollection<TuningProfile> Profiles { get; } = new();
    public ObservableCollection<ProfileTableRow> ProfilesTable { get; } = new();
    public ObservableCollection<AutoTunerProfileCardItem> AutoTunerProfiles { get; } = new();
    public ObservableCollection<WheaEventEntry> WheaEvents { get; } = new();
    public ObservableCollection<WindowsPowerPlan> PowerPlans { get; } = new();
    public ObservableCollection<string> LogEntries { get; } = new();

    public bool HasAutoTunerProfiles => AutoTunerProfiles.Count > 0;
    public bool HasNoAutoTunerProfiles => AutoTunerProfiles.Count == 0;
    public string ActiveProfileDisplay => SelectedProfile?.Name ?? (Loc.IsEnglish ? "None" : "Nessuno");
    public string ActiveProfileBanner => Loc.IsEnglish
        ? $"Active profile: {ActiveProfileDisplay}"
        : $"Profilo attivo: {ActiveProfileDisplay}";
    public string ModulesFolderBanner => Loc.IsEnglish
        ? $"Modules folder: {ModulesFolderPath}"
        : $"Cartella moduli: {ModulesFolderPath}";
    public string InstalledVersionBanner => Loc.IsEnglish
        ? $"Installed: {CurrentVersionDisplay}"
        : $"Installata: {CurrentVersionDisplay}";

    public IReadOnlyList<WorkloadOption> AvailableWorkloads => Loc.IsEnglish
        ? new List<WorkloadOption>
        {
            new() { Mode = WorkloadMode.GamingSim, DisplayName = "Gaming (Game Workload Simulation — Recommended)" },
            new() { Mode = WorkloadMode.IdleTransientDcfr, DisplayName = "DCFR Idle / C-State Transient (Anti-WHEA-18)" },
            new() { Mode = WorkloadMode.TransientBurst, DisplayName = "Transient Burst (Boost / Idle Jumps)" },
            new() { Mode = WorkloadMode.MixedFloatInt, DisplayName = "Mixed Float + Integer" },
            new() { Mode = WorkloadMode.CacheStress, DisplayName = "L1 / L2 / L3 Cache Stress" },
            new() { Mode = WorkloadMode.Avx2Heavy, DisplayName = "AVX2 / FMA Heavy (Extreme Load)" }
        }
        : new List<WorkloadOption>
        {
            new() { Mode = WorkloadMode.GamingSim, DisplayName = "Gaming (Simulazione Videogiochi — Consigliato)" },
            new() { Mode = WorkloadMode.IdleTransientDcfr, DisplayName = "DCFR Idle / C-State Transient (Anti-Crash WHEA-18)" },
            new() { Mode = WorkloadMode.TransientBurst, DisplayName = "Transient Burst (Salti Boost / Idle)" },
            new() { Mode = WorkloadMode.MixedFloatInt, DisplayName = "Misto Float + Integer" },
            new() { Mode = WorkloadMode.CacheStress, DisplayName = "Stress Cache L1 / L2 / L3" },
            new() { Mode = WorkloadMode.Avx2Heavy, DisplayName = "AVX2 / FMA Heavy (Carico Estremo)" }
        };

    public string CpuSummaryLine =>
        (Topology.SmtEnabled ? $"{Topology.PhysicalCores} Core / {Topology.LogicalProcessors} Thread" : $"{Topology.PhysicalCores} Core") +
        $"  •  {Topology.CcdCount} CCD  •  L2 {Topology.L2CacheKBPerCore}KB  •  L3 {Topology.L3CacheMBTotal}MB";

    public string SafetyLimitsSummary => Loc.IsEnglish
        ? $"Safe limits {Safety.Codename}: Vcore max {Safety.HardMaxVoltageV:F3}V (daily ≤ {Safety.RecommendedMaxDailyVoltageV:F3}V)  •  CO {Safety.MinCoOffset}..+{Safety.MaxCoOffset}  •  Thermal abort {Safety.DefaultThermalAbortC}°C"
        : $"Limiti sicuri {Safety.Codename}: Vcore max {Safety.HardMaxVoltageV:F3}V (daily ≤ {Safety.RecommendedMaxDailyVoltageV:F3}V)  •  CO {Safety.MinCoOffset}..+{Safety.MaxCoOffset}  •  Abort termico {Safety.DefaultThermalAbortC}°C";

    public string SmuStatusBadge => _smuBridge.LiveSmuWriteReady
        ? (Loc.IsEnglish ? "LIVE SMU ACTIVE" : "SMU LIVE ATTIVO")
        : "SAFE / BIOS MODE";
    public string SmuStatusDetails => _smuBridge.StatusSummary;
    public string ModulesFolderPath => _smuBridge.ModulesDirectory;
    public string ProfilesFolderPath => _profileService.ProfilesDirectory;
    public bool IsCurveShaperSupported => Safety.SupportsCurveShaper;
    public bool CanUseManualAllCoreOc => Safety.SupportsManualAllCoreOc;
    public bool HasX3DNote => !string.IsNullOrEmpty(Safety.X3DProtectionNote);
    public string HybridP2DisplayTitle => Safety.SupportsManualAllCoreOc
        ? $"Target: {ActiveManualFreqMHz} MHz"
        : (Loc.IsEnglish ? "PBO2 Thermal Eco (3D V-Cache)" : "PBO2 Eco Termico (3D V-Cache)");
    public string HybridP2DisplaySub => Safety.SupportsManualAllCoreOc
        ? (Loc.IsEnglish
            ? $"Safe Vcore: {ActiveManualVoltageV:F3} V (auto-calibrated)"
            : $"Vcore sicuro: {ActiveManualVoltageV:F3} V (auto-calibrato)")
        : (Loc.IsEnglish
            ? "X3D protection active • CO preserved"
            : "Protezione X3D attiva • CO preservato");
    public bool IsStartupTaskRegistered => _startupTaskService.IsTaskRegistered();
    public string StartupTaskStatusBadge => Loc.IsEnglish
        ? (IsStartupTaskRegistered ? "ACTIVE AT STARTUP" : "DISABLED")
        : (IsStartupTaskRegistered ? "ATTIVO ALL'AVVIO" : "DISATTIVATO");
    public string StartupToggleButtonText => Loc.IsEnglish
        ? (IsStartupTaskRegistered ? "Disable Windows Startup" : "Enable Windows Auto-Startup")
        : (IsStartupTaskRegistered ? "Disattiva Avvio Automatico" : "Attiva Avvio Automatico Windows");
    public bool StartMinimizedOnStartup
    {
        get => _appSettings.StartMinimizedOnStartup;
        set
        {
            if (_appSettings.StartMinimizedOnStartup != value)
            {
                _appSettings.StartMinimizedOnStartup = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }
    public string CopyrightNotice => Loc.IsEnglish
        ? "Copyright © 2026 Hypekagest — All rights reserved. Unauthorized distribution prohibited."
        : "Copyright © 2026 Hypekagest — Tutti i diritti riservati. Vietata la distribuzione senza consenso.";

    // Navigation Index & Visibility Helpers (0,1,2,4,5,8,10,11,12; legacy 6 redirected to 12 Settings & Info)
    public int ActiveNavIndex
    {
        get => _activeNavIndex;
        set
        {
            int normalized = value == 6 ? 12 : value;
            if (_activeNavIndex != normalized)
            {
                _activeNavIndex = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsControlView));
                OnPropertyChanged(nameof(IsAutoTunerView));
                OnPropertyChanged(nameof(IsHybridManualView));
                OnPropertyChanged(nameof(IsAutoTunerSplitView));
                OnPropertyChanged(nameof(IsHybridManualSplitView));
                OnPropertyChanged(nameof(IsUnifiedAutoTunerHybridView));
                OnPropertyChanged(nameof(IsBiosProfilesView));
                OnPropertyChanged(nameof(IsSystemView));
                OnPropertyChanged(nameof(IsEnthusiastView));
                OnPropertyChanged(nameof(IsDramOcView));
                OnPropertyChanged(nameof(IsRadeonGpuView));
                OnPropertyChanged(nameof(IsSettingsView));
            }
        }
    }

    public string AppVersionText => $"v{AutoUpdateService.GetCurrentAppVersion()}";
    public string AppWindowTitle => $"RyzenTuner {AppVersionText} © Hypekagest — CPU, DRAM & GPU Lab";
    public string AppTitleBarVersionLabel => $"{AppVersionText} • Hypekagest © 2026";
    public string SidebarVersionSubtitle => $"{AppVersionText} • Pure Silicon";

    public bool IsUnifiedAutoTunerHybridUi => BuildVariantFlags.UnifiedAutoTunerHybridUi;
    public bool IsSplitAutoTunerHybridUi => !BuildVariantFlags.UnifiedAutoTunerHybridUi;
    public string NavAutoTunerHybridUnifiedLabel => Loc.IsEnglish ? "⚡ Auto-Tuner & Hybrid OC" : "⚡ Auto-Tuner & Hybrid OC";
    public bool IsControlView => ActiveNavIndex == 0;
    public bool IsAutoTunerView => ActiveNavIndex == 1;
    public bool IsHybridManualView => ActiveNavIndex == 2;
    public bool IsAutoTunerSplitView => IsSplitAutoTunerHybridUi && ActiveNavIndex == 1;
    public bool IsHybridManualSplitView => IsSplitAutoTunerHybridUi && ActiveNavIndex == 2;
    public bool IsUnifiedAutoTunerHybridView => IsUnifiedAutoTunerHybridUi && (ActiveNavIndex == 1 || ActiveNavIndex == 2);
    public bool IsBiosProfilesView => ActiveNavIndex == 4;
    public bool IsSystemView => ActiveNavIndex == 5;

    // AI & Cloud Fleet Bindings
    public int SiliconScore { get => _siliconScore; set { _siliconScore = value; OnPropertyChanged(); } }
    public string SiliconTierLabel { get => _siliconTierLabel; set { _siliconTierLabel = value; OnPropertyChanged(); } }
    public double AverageAiWheaRisk { get => _averageAiWheaRisk; set { _averageAiWheaRisk = value; OnPropertyChanged(); } }
    public int LocalMlSamples => _mlEngine.State.LocalTrainingSamples;
    public int CloudFleetSamples => _mlEngine.State.CloudFleetSamples;
    public string CloudStatusText { get => _cloudStatusText; set { _cloudStatusText = value; OnPropertyChanged(); } }
    public string AnonymousPayloadPreview { get => _anonymousPayloadPreview; set { _anonymousPayloadPreview = value; OnPropertyChanged(); } }

    public bool CloudFleetOptIn
    {
        get => _appSettings.CloudFleetOptIn;
        set
        {
            if (_appSettings.CloudFleetOptIn != value)
            {
                _appSettings.CloudFleetOptIn = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }

    public string CloudCollectorUrl
    {
        get => _appSettings.CloudCollectorUrl;
        set
        {
            if (_appSettings.CloudCollectorUrl != value)
            {
                _appSettings.CloudCollectorUrl = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }

    // Operating Mode selector (Ryzen Master Mode Cards)
    public OperatingMode ActiveMode
    {
        get => SelectedProfile?.Mode ?? OperatingMode.Pbo2CurveOptimizer;
        set
        {
            if (SelectedProfile != null)
            {
                bool inEmergencyOrShutdown = _suppressActiveModeAutoApply ||
                    _hwCoordinator.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown;

                var previousMode = SelectedProfile.Mode;
                bool changed = previousMode != value;
                if (changed && !inEmergencyOrShutdown)
                {
                    SelectedProfile.Mode = value;
                    SelectedProfile.UpdatedAtUtc = DateTime.UtcNow;
                }

                // Persist active mode & profile ONLY outside initialization and outside EmergencyReset/Shutdown (N01)!
                if (!_isInitializing && !inEmergencyOrShutdown)
                {
                    try { _profileService.SaveProfile(SelectedProfile); } catch { }
                    if (_appSettings != null && _settingsService != null && _appSettings.LastActiveMode != value)
                    {
                        _appSettings.LastActiveMode = value;
                        if (value != OperatingMode.HybridOcDynamic)
                        {
                            _appSettings.HybridOcAutoStart = false;
                        }
                        _settingsService.Save(_appSettings);
                    }
                    if (value != OperatingMode.HybridOcDynamic && _hybridOcEnabled)
                    {
                        _hybridOcEnabled = false;
                        _hybridOcEngine.SetEnabled(false, SelectedProfile, BuildHybridConfig());
                        OnPropertyChanged(nameof(HybridOcEnabled));
                    }
                }

                if (changed)
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsModeStockEco));
                    OnPropertyChanged(nameof(IsModePbo2Co));
                    OnPropertyChanged(nameof(IsModeHybridOc));
                    OnPropertyChanged(nameof(IsModeManualOc));
                    OnPropertyChanged(nameof(IsManualModeInfoVisible));
                    RefreshBiosGuidePreview();

                    // N01 FIX: NEVER invoke ApplyActiveModeToSmu (or lift emergency suspension) while in EmergencyReset/Shutdown!
                    if (!_isInitializing &&
                        !inEmergencyOrShutdown &&
                        previousMode == OperatingMode.ManualAllCoreOc &&
                        value != OperatingMode.ManualAllCoreOc &&
                        _smuBridge.LiveSmuWriteReady &&
                        !_hwCoordinator.IsBusy)
                    {
                        ApplyActiveModeToSmu(explicitUserResumeAutomations: false);
                    }
                }
            }
        }
    }

    public bool IsModeStockEco { get => ActiveMode == OperatingMode.StockEco; set { if (value) ActiveMode = OperatingMode.StockEco; } }
    public bool IsModePbo2Co { get => ActiveMode == OperatingMode.Pbo2CurveOptimizer; set { if (value) ActiveMode = OperatingMode.Pbo2CurveOptimizer; } }
    public bool IsModeHybridOc { get => ActiveMode == OperatingMode.HybridOcDynamic; set { if (value) ActiveMode = OperatingMode.HybridOcDynamic; } }
    public bool IsModeManualOc { get => ActiveMode == OperatingMode.ManualAllCoreOc; set { if (value) ActiveMode = OperatingMode.ManualAllCoreOc; } }
    public bool IsManualModeInfoVisible => ActiveMode == OperatingMode.ManualAllCoreOc;

    public TuningProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (_selectedProfile != value)
            {
                _selectedProfile = value;
                if (value != null && !_isInitializing && _appSettings != null && _settingsService != null &&
                    (!string.Equals(_appSettings.LastActiveProfileName, value.Name, StringComparison.OrdinalIgnoreCase) ||
                     _appSettings.LastActiveMode != value.Mode))
                {
                    _appSettings.LastActiveProfileName = value.Name;
                    _appSettings.LastActiveMode = value.Mode;
                    _settingsService.Save(_appSettings);
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActiveProfileDisplay));
                OnPropertyChanged(nameof(ActiveProfileBanner));
                ApplySelectedProfileToCoreView();
                RefreshBiosGuidePreview();
                RaiseProfilePropertyChanges();
                RefreshAutoTunerProfileCards();
                SyncActiveRowHighlight();
            }
        }
    }

    public CoreTelemetry? SelectedCore { get => _selectedCore; set { _selectedCore = value; OnPropertyChanged(); } }
    public ProfileTableRow? SelectedProfileRow { get => _selectedProfileRow; set { _selectedProfileRow = value; OnPropertyChanged(); } }
    public WindowsPowerPlan? SelectedPowerPlan { get => _selectedPowerPlan; set { _selectedPowerPlan = value; OnPropertyChanged(); } }

    public bool IsDiagnosticRunning
    {
        get => _isDiagnosticRunning;
        private set
        {
            _isDiagnosticRunning = value;
            OnPropertyChanged();
            NotifyAllOperationGuardsChanged();
        }
    }

    private bool _autoCalibrateProfilesTableAndEnableHybrid = true;
    private bool _isSingleCoreOcRunning;
    private double _singleCoreOcProgress;
    private string _singleCoreOcStatus = "Pronto: testa 1T-4T Single-Core ad alta frequenza + ALL (AVX2) per calibrare tutta la Profiles Table.";
    private CancellationTokenSource? _singleCoreOcCts;

    public bool AutoCalibrateProfilesTableAndEnableHybrid
    {
        get => _autoCalibrateProfilesTableAndEnableHybrid;
        set { if (_autoCalibrateProfilesTableAndEnableHybrid != value) { _autoCalibrateProfilesTableAndEnableHybrid = value; OnPropertyChanged(); } }
    }

    public bool IsSingleCoreOcRunning
    {
        get => _isSingleCoreOcRunning;
        private set
        {
            if (_isSingleCoreOcRunning != value)
            {
                _isSingleCoreOcRunning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanStartSingleCoreOc));
                OnPropertyChanged(nameof(CanStartDiagnostic));
                OnPropertyChanged(nameof(CanStartAllCoreTune));
                OnPropertyChanged(nameof(CanStartPerCoreGamingOc));
            }
        }
    }

    private bool IsAnyExclusiveOperationRunning =>
        IsDiagnosticRunning || IsAllCoreTuning || IsPerCoreGamingOcRunning ||
        IsSingleCoreOcRunning || IsDramTestRunning || IsVrmLlcRunning || IsRadeonTestRunning ||
        IsVramEccTuning || IsDramMicroBenchRunning || IsIdleCStateRunning || !_hwCoordinator.CanBegin(HardwareOperationState.CpuTuning);

    private void NotifyAllOperationGuardsChanged()
    {
        OnPropertyChanged(nameof(CanStartSingleCoreOc));
        OnPropertyChanged(nameof(CanStartDiagnostic));
        OnPropertyChanged(nameof(CanStartAllCoreTune));
        OnPropertyChanged(nameof(CanStartPerCoreGamingOc));
        OnPropertyChanged(nameof(CanStartVrmLlc));
        OnPropertyChanged(nameof(CanRunDramTest));
        OnPropertyChanged(nameof(CanRunRadeonTest));
        OnPropertyChanged(nameof(CanStartVramEccTuning));
        OnPropertyChanged(nameof(CanRunDramMicroBench));
        OnPropertyChanged(nameof(CanStartIdleCState));
        OnPropertyChanged(nameof(CanMeasureCompare));
        UpdateTelemetryPollingCadence();
    }

    public bool CanStartSingleCoreOc => !IsAnyExclusiveOperationRunning;
    public double SingleCoreOcProgress { get => _singleCoreOcProgress; set { _singleCoreOcProgress = value; OnPropertyChanged(); } }
    public string SingleCoreOcStatus { get => _singleCoreOcStatus; set { _singleCoreOcStatus = value; OnPropertyChanged(); } }

    public bool CanStartDiagnostic => !IsAnyExclusiveOperationRunning;
    public bool CoreCycler247Mode { get => _coreCycler247Mode; set { if (_coreCycler247Mode != value) { _coreCycler247Mode = value; OnPropertyChanged(); } } }
    public double DiagnosticProgress { get => _diagnosticProgress; set { _diagnosticProgress = value; OnPropertyChanged(); } }
    public string DiagnosticStatus { get => _diagnosticStatus; set { _diagnosticStatus = value; OnPropertyChanged(); } }

    public bool IsAllCoreTuning
    {
        get => _isAllCoreTuning;
        private set
        {
            _isAllCoreTuning = value;
            OnPropertyChanged();
            NotifyAllOperationGuardsChanged();
        }
    }

    public bool CanStartAllCoreTune => Safety.SupportsManualAllCoreOc && !IsAnyExclusiveOperationRunning;
    public double AllCoreTuneProgress { get => _allCoreTuneProgress; set { _allCoreTuneProgress = value; OnPropertyChanged(); } }
    public string AllCoreTuneStatus { get => _allCoreTuneStatus; set { _allCoreTuneStatus = value; OnPropertyChanged(); } }
    public int AllCoreSecondsPerStep { get => _allCoreSecondsPerStep; set { _allCoreSecondsPerStep = Math.Clamp(value, 5, 120); OnPropertyChanged(); } }
    public IReadOnlyList<int> AvailableFreqSteps { get; } = new[] { 25, 50 };
    public int AllCoreStepMHz { get => _allCoreStepMHz; set { _allCoreStepMHz = AllCoreOcAutoTuner.NormalizeStepMHz(value); OnPropertyChanged(); } }

    public bool IsPerCoreGamingOcRunning
    {
        get => _isPerCoreGamingOcRunning;
        private set
        {
            _isPerCoreGamingOcRunning = value;
            OnPropertyChanged();
            NotifyAllOperationGuardsChanged();
        }
    }

    public bool CanStartPerCoreGamingOc => !IsAnyExclusiveOperationRunning;
    public double PerCoreGamingOcProgress { get => _perCoreGamingOcProgress; set { _perCoreGamingOcProgress = value; OnPropertyChanged(); } }
    public string PerCoreGamingOcStatus { get => _perCoreGamingOcStatus; set { _perCoreGamingOcStatus = value; OnPropertyChanged(); } }
    public int PerCoreGamingSeconds { get => _perCoreGamingSeconds; set { _perCoreGamingSeconds = Math.Clamp(value, 8, 90); OnPropertyChanged(); } }
    public int GamingOcStepMHz { get => _gamingOcStepMHz; set { _gamingOcStepMHz = AllCoreOcAutoTuner.NormalizeStepMHz(value); OnPropertyChanged(); } }

    public AllCoreTuningPreset SelectedAllCorePreset
    {
        get => _selectedAllCorePreset;
        set
        {
            if (_selectedAllCorePreset != value)
            {
                _selectedAllCorePreset = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAllCorePresetCool));
                OnPropertyChanged(nameof(IsAllCorePresetBalanced));
                OnPropertyChanged(nameof(IsAllCorePresetMaxSafe));
            }
        }
    }

    public bool IsAllCorePresetCool { get => SelectedAllCorePreset == AllCoreTuningPreset.CoolUndervolt; set { if (value) SelectedAllCorePreset = AllCoreTuningPreset.CoolUndervolt; } }
    public bool IsAllCorePresetBalanced { get => SelectedAllCorePreset == AllCoreTuningPreset.BalancedDaily; set { if (value) SelectedAllCorePreset = AllCoreTuningPreset.BalancedDaily; } }
    public bool IsAllCorePresetMaxSafe { get => SelectedAllCorePreset == AllCoreTuningPreset.MaxSafePerformance; set { if (value) SelectedAllCorePreset = AllCoreTuningPreset.MaxSafePerformance; } }

    // Gauges & Telemetry Properties
    public double AverageClockMHz { get => _averageClockMHz; set { _averageClockMHz = value; OnPropertyChanged(); OnPropertyChanged(nameof(PeakClockDisplay)); } }
    public double PeakClockMHz { get => _peakClockMHz; set { _peakClockMHz = value; OnPropertyChanged(); OnPropertyChanged(nameof(PeakClockDisplay)); } }
    public string PeakClockDisplay => $"{PeakClockMHz:F0}";
    public double AverageLoadPercent { get => _averageLoadPercent; set { _averageLoadPercent = value; OnPropertyChanged(); OnPropertyChanged(nameof(LoadDisplay)); } }
    public string LoadDisplay => $"{AverageLoadPercent:F0}%";
    public double LiveTempValue { get => _liveTempValue; set { _liveTempValue = value; OnPropertyChanged(); } }
    public string LiveTempDisplay { get => _liveTempDisplay; set { _liveTempDisplay = value; OnPropertyChanged(); } }
    public string LiveTempSub { get => _liveTempSub; set { _liveTempSub = value; OnPropertyChanged(); } }
    public double LiveVcoreValue { get => _liveVcoreValue; set { _liveVcoreValue = value; OnPropertyChanged(); } }
    public string LiveVcoreDisplay { get => _liveVcoreDisplay; set { _liveVcoreDisplay = value; OnPropertyChanged(); } }
    public string LiveVcoreSub { get => _liveVcoreSub; set { _liveVcoreSub = value; OnPropertyChanged(); } }
    public double LivePowerValue { get => _livePowerValue; set { _livePowerValue = value; OnPropertyChanged(); } }
    public string LivePowerDisplay { get => _livePowerDisplay; set { _livePowerDisplay = value; OnPropertyChanged(); } }
    public string LivePowerSub { get => _livePowerSub; set { _livePowerSub = value; OnPropertyChanged(); } }
    public string RamUsageText { get => _ramUsageText; set { _ramUsageText = value; OnPropertyChanged(); } }
    public string UptimeText { get => _uptimeText; set { _uptimeText = value; OnPropertyChanged(); } }
    public int RecentWheaCount { get => _recentWheaCount; set { _recentWheaCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(WheaDisplay)); OnPropertyChanged(nameof(WheaSubText)); } }
    public string WheaDisplay => RecentWheaCount.ToString();
    public string WheaSubText => RecentWheaCount == 0
        ? (Loc.IsEnglish ? "Stable • OK" : "Stabile • OK")
        : (Loc.IsEnglish ? "Errors detected" : "Errori rilevati");
    public string BiosGuidePreview { get => _biosGuidePreview; set { _biosGuidePreview = value; OnPropertyChanged(); } }
    public string LastSmuActionBanner { get => _lastSmuActionBanner; set { _lastSmuActionBanner = value; OnPropertyChanged(); } }

    // Diagnostic parameters
    public int SecondsPerCore { get => _secondsPerCore; set { _secondsPerCore = Math.Clamp(value, 5, 3600); OnPropertyChanged(); } }
    public int DiagnosticPasses { get => _diagnosticPasses; set { _diagnosticPasses = Math.Clamp(value, 1, 10); OnPropertyChanged(); } }
    public bool AutoApplyCoBetweenPasses { get => _autoApplyCoBetweenPasses; set { _autoApplyCoBetweenPasses = value; OnPropertyChanged(); } }
    public bool EnableMultiRegimeCoStress { get => _enableMultiRegimeCoStress; set { _enableMultiRegimeCoStress = value; OnPropertyChanged(); } }
    public WorkloadMode SelectedWorkload { get => _selectedWorkload; set { _selectedWorkload = value; OnPropertyChanged(); } }
    public bool UseBothSmtThreads { get => _useBothSmtThreads; set { _useBothSmtThreads = value; OnPropertyChanged(); } }
    public bool StopOnFirstError { get => _stopOnFirstError; set { _stopOnFirstError = value; OnPropertyChanged(); } }
    public int CoStepBack { get => _coStepBack; set { _coStepBack = Math.Clamp(value, 2, 12); OnPropertyChanged(); } }
    public int CoStepForward { get => _coStepForward; set { _coStepForward = Math.Clamp(value, 2, 10); OnPropertyChanged(); } }
    public int BulkCoValue { get => _bulkCoValue; set { _bulkCoValue = Safety.ClampCo(value); OnPropertyChanged(); } }
    public string NewProfileName { get => _newProfileName; set { _newProfileName = value; OnPropertyChanged(); } }

    public bool UseExternalStressTool { get => _useExternalStressTool; set { _useExternalStressTool = value; OnPropertyChanged(); } }
    public string ExternalToolPath { get => _externalToolPath; set { _externalToolPath = value; OnPropertyChanged(); } }
    public string ExternalToolArgs { get => _externalToolArgs; set { _externalToolArgs = value; OnPropertyChanged(); } }

    // Hybrid OC Properties
    public bool HybridOcEnabled
    {
        get => _hybridOcEnabled;
        set
        {
            if (_hybridOcEnabled != value)
            {
                bool inEmergencyOrShutdown = _suppressActiveModeAutoApply ||
                    _hwCoordinator.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown;

                // P0-04: Refuse enabling Hybrid OC while any exclusive operation or EmergencyReset/Shutdown is active!
                if (value && (inEmergencyOrShutdown || _hwCoordinator.IsBusy))
                {
                    LastSmuActionBanner = $"Impossibile attivare Hybrid OC: {_hwCoordinator.CurrentState} attivo.";
                    OnPropertyChanged();
                    return;
                }

                _hybridOcEnabled = value;
                if (!inEmergencyOrShutdown && _appSettings != null && _settingsService != null)
                {
                    _appSettings.HybridOcAutoStart = value;
                    _settingsService.Save(_appSettings);
                }
                if (value && !_isInitializing && !inEmergencyOrShutdown && SelectedProfile != null && SelectedProfile.Mode != OperatingMode.HybridOcDynamic)
                {
                    ActiveMode = OperatingMode.HybridOcDynamic;
                }
                OnPropertyChanged();
                UpdateTelemetryPollingCadence();
                if (SelectedProfile != null)
                {
                    _hybridOcEngine.SetEnabled(value, SelectedProfile, BuildHybridConfig(), GetSingleCoreTierRow());
                }
            }
        }
    }

    public string HybridOcStateBadge { get => _hybridOcStateBadge; set { _hybridOcStateBadge = value; OnPropertyChanged(); } }
    public int HybridP2EnterLoad
    {
        get => _hybridP2EnterLoad;
        set
        {
            _hybridP2EnterLoad = Math.Clamp(value, 25, 95);
            OnPropertyChanged();
            if (_hybridP1ReturnLoad > _hybridP2EnterLoad - 10)
            {
                _hybridP1ReturnLoad = Math.Max(10, _hybridP2EnterLoad - 10);
                OnPropertyChanged(nameof(HybridP1ReturnLoad));
            }
            PersistHybridTargetSettings();
        }
    }
    public int HybridP1ReturnLoad
    {
        get => _hybridP1ReturnLoad;
        set
        {
            _hybridP1ReturnLoad = Math.Clamp(value, 10, Math.Max(10, _hybridP2EnterLoad - 10));
            OnPropertyChanged();
            PersistHybridTargetSettings();
        }
    }
    public int HybridHysteresisSec { get => _hybridHysteresisSec; set { _hybridHysteresisSec = Math.Clamp(value, 1, 15); OnPropertyChanged(); PersistHybridTargetSettings(); } }
    public int HybridThermalAbortC { get => _hybridThermalAbortC; set { _hybridThermalAbortC = Math.Clamp(value, 70, Safety.HardMaxThermalC); OnPropertyChanged(); PersistHybridTargetSettings(); } }
    public bool HybridRevertOnWhea { get => _hybridRevertOnWhea; set { _hybridRevertOnWhea = value; OnPropertyChanged(); PersistHybridTargetSettings(); } }

    // Active Profile PBO + Manual OC + Curve Shaper Bindings (clamped to SafetyEnvelope)
    public int ActivePpt
    {
        get => SelectedProfile?.PptWatts ?? Safety.DefaultPptW;
        set { if (SelectedProfile != null) { SelectedProfile.PptWatts = Safety.ClampPpt(value); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActiveTdc
    {
        get => SelectedProfile?.TdcAmps ?? Safety.DefaultTdcA;
        set { if (SelectedProfile != null) { SelectedProfile.TdcAmps = Safety.ClampTdc(value); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActiveEdc
    {
        get => SelectedProfile?.EdcAmps ?? Safety.DefaultEdcA;
        set { if (SelectedProfile != null) { SelectedProfile.EdcAmps = Safety.ClampEdc(value); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActiveBoostOverride
    {
        get => SelectedProfile?.MaxBoostOverrideMHz ?? 0;
        set { if (SelectedProfile != null) { SelectedProfile.MaxBoostOverrideMHz = Math.Clamp(value, -200, 200); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActivePboScalar
    {
        get => SelectedProfile?.PboScalar ?? 1;
        set { if (SelectedProfile != null) { SelectedProfile.PboScalar = Math.Clamp(value, 1, 10); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActiveThermalLimit
    {
        get => SelectedProfile?.ThermalThrottleLimitC ?? Safety.DefaultThermalAbortC;
        set { if (SelectedProfile != null) { SelectedProfile.ThermalThrottleLimitC = Math.Clamp(value, 60, Safety.HardMaxThermalC); SelectedProfile.InvalidateCertification(); OnPropertyChanged(); RefreshBiosGuidePreview(); } }
    }

    public int ActiveManualFreqMHz
    {
        get => SelectedProfile != null && SelectedProfile.ManualAllCoreFreqMHz > 0
            ? SelectedProfile.ManualAllCoreFreqMHz
            : Safety.DefaultAllCoreFreqMHz;
        set
        {
            if (SelectedProfile != null)
            {
                SelectedProfile.ManualAllCoreFreqMHz = Safety.ClampFrequencyMHz(value);
                SelectedProfile.InvalidateCertification();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HybridP2DisplayTitle));
                PersistHybridTargetSettings();
                RefreshBiosGuidePreview();
            }
        }
    }

    public double ActiveManualVoltageV
    {
        get => SelectedProfile != null && SelectedProfile.ManualVoltageV > 0.5
            ? SelectedProfile.ManualVoltageV
            : Safety.DefaultAllCoreVoltageV;
        set
        {
            if (SelectedProfile != null)
            {
                SelectedProfile.ManualVoltageV = Math.Round(Safety.ClampVoltage(value), 3);
                SelectedProfile.InvalidateCertification();
                OnPropertyChanged();
                OnPropertyChanged(nameof(VoltageSafetyLabel));
                OnPropertyChanged(nameof(VoltageSafetyColorHex));
                OnPropertyChanged(nameof(VoltageSafetyBgHex));
                OnPropertyChanged(nameof(HybridP2DisplaySub));
                PersistHybridTargetSettings();
                RefreshBiosGuidePreview();
            }
        }
    }

    private void PersistHybridTargetSettings()
    {
        if (_isInitializing || _appSettings == null || _settingsService == null) return;
        if (SelectedProfile != null)
        {
            // N07: Bind persisted Hybrid P2 targets explicitly to SelectedProfile.Name so they NEVER overwrite another profile!
            _appSettings.SavedHybridTargetProfileName = SelectedProfile.Name;
            _appSettings.SavedHybridP2FreqMHz = SelectedProfile.ManualAllCoreFreqMHz;
            _appSettings.SavedHybridP2VoltageV = SelectedProfile.ManualVoltageV;
        }
        _appSettings.SavedHybridP2EnterLoad = _hybridP2EnterLoad;
        _appSettings.SavedHybridP1ReturnLoad = _hybridP1ReturnLoad;
        _appSettings.SavedHybridHysteresisSec = _hybridHysteresisSec;
        _appSettings.SavedHybridThermalAbortC = _hybridThermalAbortC;
        _appSettings.SavedHybridRevertOnWhea = _hybridRevertOnWhea;
        _settingsService.Save(_appSettings);
    }

    private void ResetHybridTargetSettingsAfterCrash()
    {
        _hybridOcEnabled = false;
        OnPropertyChanged(nameof(HybridOcEnabled));
        if (SelectedProfile != null)
        {
            SelectedProfile.ManualAllCoreFreqMHz = Safety.DefaultAllCoreFreqMHz;
            SelectedProfile.ManualVoltageV = Safety.DefaultAllCoreVoltageV;
            if (SelectedProfile.Mode == OperatingMode.HybridOcDynamic || SelectedProfile.Mode == OperatingMode.ManualAllCoreOc)
            {
                SelectedProfile.Mode = OperatingMode.Pbo2CurveOptimizer;
            }
            if (SelectedProfile.PptWatts > Safety.DefaultPptW) SelectedProfile.PptWatts = Safety.DefaultPptW;
            if (SelectedProfile.TdcAmps > Safety.DefaultTdcA) SelectedProfile.TdcAmps = Safety.DefaultTdcA;
            if (SelectedProfile.EdcAmps > Safety.DefaultEdcA) SelectedProfile.EdcAmps = Safety.DefaultEdcA;
            OnPropertyChanged(nameof(ActiveManualFreqMHz));
            OnPropertyChanged(nameof(ActiveManualVoltageV));
            OnPropertyChanged(nameof(ActivePpt));
            OnPropertyChanged(nameof(ActiveTdc));
            OnPropertyChanged(nameof(ActiveEdc));
            OnPropertyChanged(nameof(ActiveMode));
            OnPropertyChanged(nameof(HybridP2DisplayTitle));
            OnPropertyChanged(nameof(HybridP2DisplaySub));
            SaveCurrentProfile();
        }
        _hybridP2EnterLoad = 50;
        _hybridP1ReturnLoad = 30;
        _hybridHysteresisSec = 2;
        _hybridThermalAbortC = Safety.DefaultThermalAbortC;
        _hybridRevertOnWhea = true;
        OnPropertyChanged(nameof(HybridP2EnterLoad));
        OnPropertyChanged(nameof(HybridP1ReturnLoad));
        OnPropertyChanged(nameof(HybridHysteresisSec));
        OnPropertyChanged(nameof(HybridThermalAbortC));
        OnPropertyChanged(nameof(HybridRevertOnWhea));

        _appSettings.SavedHybridP2FreqMHz = null;
        _appSettings.SavedHybridP2VoltageV = null;
        _appSettings.SavedHybridP2EnterLoad = null;
        _appSettings.SavedHybridP1ReturnLoad = null;
        _appSettings.SavedHybridHysteresisSec = null;
        _appSettings.SavedHybridThermalAbortC = null;
        _appSettings.SavedHybridRevertOnWhea = null;
        _appSettings.HybridOcAutoStart = false;
        _settingsService.Save(_appSettings);
    }

    public string VoltageSafetyLabel => ActiveManualVoltageV <= Safety.RecommendedMaxDailyVoltageV
        ? $"✓ SICURO DAILY (≤ {Safety.RecommendedMaxDailyVoltageV:F3}V)"
        : (ActiveManualVoltageV <= Safety.VoltageWarningThresholdV
            ? $"⚡ ENTHUSIAST ({Safety.RecommendedMaxDailyVoltageV + 0.001:F3}–{Safety.VoltageWarningThresholdV:F3}V) — Controlla Tctl sotto carico"
            : $"⚠ ATTENZIONE VOLTAGGIO ALTO (> {Safety.VoltageWarningThresholdV:F3}V • max {Safety.HardMaxVoltageV:F3}V): richiede ottimo raffreddamento (Tctl < 85°C) — rischio usura accelerata silicio 24/7!");

    public string VoltageSafetyColorHex => ActiveManualVoltageV <= Safety.RecommendedMaxDailyVoltageV
        ? "#43C481"
        : (ActiveManualVoltageV <= Safety.VoltageWarningThresholdV ? "#E5A93C" : "#E05D66");

    public string VoltageSafetyBgHex => ActiveManualVoltageV <= Safety.RecommendedMaxDailyVoltageV
        ? "#182C23"
        : (ActiveManualVoltageV <= Safety.VoltageWarningThresholdV ? "#2D2414" : "#34171B");

    public int CurveShaperMin { get => SelectedProfile?.CurveShaperMinFreqOffset ?? 0; set { if (SelectedProfile != null) { SelectedProfile.CurveShaperMinFreqOffset = Math.Clamp(value, -30, 30); OnPropertyChanged(); RefreshBiosGuidePreview(); } } }
    public int CurveShaperMed { get => SelectedProfile?.CurveShaperMedFreqOffset ?? -10; set { if (SelectedProfile != null) { SelectedProfile.CurveShaperMedFreqOffset = Math.Clamp(value, -30, 30); OnPropertyChanged(); RefreshBiosGuidePreview(); } } }
    public int CurveShaperHigh { get => SelectedProfile?.CurveShaperHighFreqOffset ?? -15; set { if (SelectedProfile != null) { SelectedProfile.CurveShaperHighFreqOffset = Math.Clamp(value, -30, 30); OnPropertyChanged(); RefreshBiosGuidePreview(); } } }
    public int CurveShaperMax { get => SelectedProfile?.CurveShaperMaxFreqOffset ?? -10; set { if (SelectedProfile != null) { SelectedProfile.CurveShaperMaxFreqOffset = Math.Clamp(value, -30, 30); OnPropertyChanged(); RefreshBiosGuidePreview(); } } }

    public MainViewModel()
    {
        _benchmarkService = new BenchmarkService(profilesDirectory: _profileService.ProfilesDirectory);
        _settingsService = new AppSettingsService(_profileService.ProfilesDirectory);
        _checkpointService = new TuningCheckpointService(_profileService.ProfilesDirectory);
        _appSettings = _settingsService.Load();

        Topology = _telemetryService.DetectTopology();
        BackendStatus = _backendDetector.Detect();
        _mlEngine = new SiliconMlEngine(_profileService.ProfilesDirectory);
        _smuBridge = new RyzenSmuBridge(Topology);
        _smuBridge.Coordinator = _hwCoordinator;
        _hybridOcEngine = new HybridOcEngine(_smuBridge, Topology)
        {
            Coordinator = _hwCoordinator,
            EmergencyResetCallback = reason => RevertToSafeStockInternal(reason)
        };
        _hwCoordinator.StateChanged += OnCoordinatorStateChanged;
        _hwCoordinator.DiagnosticLogged += msg => AppendLog($"[Coordinator] {msg}");
        _stressEngine = new PerCoreStressEngine(_wheaService);
        _allCoreAutoTuner = new AllCoreOcAutoTuner(_wheaService, _smuBridge, _telemetryService, _checkpointService);
        _perCoreOcAutoTuner = new PerCoreOcAutoTuner(_telemetryService, _wheaService, _smuBridge, _mlEngine, _checkpointService);
        _hybridThermalAbortC = Safety.DefaultThermalAbortC;

        foreach (var mapping in Topology.CoreMappings)
        {
            var core = new CoreTelemetry
            {
                CoreIndex = mapping.PhysicalCoreIndex,
                CcdIndex = mapping.CcdIndex,
                LogicalIndices = mapping.LogicalProcessorIndices,
                LogicalThreadsLabel = string.Join(", ", mapping.LogicalProcessorIndices.Select(t => $"T{t}"))
            };
            core.PropertyChanged += OnCorePropertyChanged;
            Cores.Add(core);
            _coSearchStates[core.CoreIndex] = new CoreCoSearchState();
        }

        SelectedCore = Cores.FirstOrDefault();

        foreach (var profile in _profileService.LoadAllProfiles(Topology.PhysicalCores, Safety))
        {
            Profiles.Add(profile);
        }

        SelectedProfile = (!string.IsNullOrWhiteSpace(_appSettings.LastActiveProfileName)
                              ? Profiles.FirstOrDefault(p => p.Name.Equals(_appSettings.LastActiveProfileName, StringComparison.OrdinalIgnoreCase))
                              : null)
                       ?? Profiles.FirstOrDefault(p => p.Name.Contains("Daily", StringComparison.OrdinalIgnoreCase))
                       ?? Profiles.FirstOrDefault();

        // Restore the exact OperatingMode the user last left active (never force Manual All-Core OC!)
        if (SelectedProfile != null && _appSettings.LastActiveMode.HasValue)
        {
            var savedMode = _appSettings.LastActiveMode.Value;
            if (savedMode == OperatingMode.ManualAllCoreOc && !Safety.SupportsManualAllCoreOc)
            {
                savedMode = OperatingMode.Pbo2CurveOptimizer;
            }
            if (SelectedProfile.Mode != savedMode)
            {
                SelectedProfile.Mode = savedMode;
                RaiseProfilePropertyChanges();
            }
        }
        // Restore saved Hybrid OC target clock, voltage & thresholds (Hybrid OC switch itself stays OFF until manually activated!)
        if (_appSettings.SavedHybridP2EnterLoad.HasValue) _hybridP2EnterLoad = Math.Clamp(_appSettings.SavedHybridP2EnterLoad.Value, 25, 95);
        if (_appSettings.SavedHybridP1ReturnLoad.HasValue) _hybridP1ReturnLoad = Math.Clamp(_appSettings.SavedHybridP1ReturnLoad.Value, 10, Math.Max(10, _hybridP2EnterLoad - 10));
        if (_appSettings.SavedHybridHysteresisSec.HasValue) _hybridHysteresisSec = Math.Clamp(_appSettings.SavedHybridHysteresisSec.Value, 1, 15);
        if (_appSettings.SavedHybridThermalAbortC.HasValue) _hybridThermalAbortC = Math.Clamp(_appSettings.SavedHybridThermalAbortC.Value, 70, Safety.HardMaxThermalC);
        if (_appSettings.SavedHybridRevertOnWhea.HasValue) _hybridRevertOnWhea = _appSettings.SavedHybridRevertOnWhea.Value;
        // N07 FIX: Restore saved Hybrid P2 targets ONLY when they belong to the exact same SelectedProfile.Name
        // (or legacy un-scoped settings where SelectedProfile matches LastActiveProfileName)! Never overwrite Profile B with Profile A!
        if (SelectedProfile != null)
        {
            bool hybridTargetsMatchProfile =
                (!string.IsNullOrWhiteSpace(_appSettings.SavedHybridTargetProfileName) &&
                 string.Equals(_appSettings.SavedHybridTargetProfileName, SelectedProfile.Name, StringComparison.OrdinalIgnoreCase)) ||
                (string.IsNullOrWhiteSpace(_appSettings.SavedHybridTargetProfileName) &&
                 !string.IsNullOrWhiteSpace(_appSettings.LastActiveProfileName) &&
                 string.Equals(_appSettings.LastActiveProfileName, SelectedProfile.Name, StringComparison.OrdinalIgnoreCase));

            if (hybridTargetsMatchProfile)
            {
                if (_appSettings.SavedHybridP2FreqMHz.HasValue && _appSettings.SavedHybridP2FreqMHz.Value > 0)
                    SelectedProfile.ManualAllCoreFreqMHz = Safety.ClampFrequencyMHz(_appSettings.SavedHybridP2FreqMHz.Value);
                if (_appSettings.SavedHybridP2VoltageV.HasValue && _appSettings.SavedHybridP2VoltageV.Value > 0.5)
                    SelectedProfile.ManualVoltageV = Math.Round(Safety.ClampVoltage(_appSettings.SavedHybridP2VoltageV.Value), 3);
            }
            RaiseProfilePropertyChanges();
        }
        _hybridOcEnabled = false;
        _isInitializing = false;

        RefreshPowerPlans();

        _hybridOcEngine.StateChanged += OnHybridOcStateChanged;
        _stressEngine.ProgressChanged += OnDiagnosticProgressChanged;
        _stressEngine.LogMessage += (_, msg) => AppendLog(msg);
        _allCoreAutoTuner.ProgressChanged += OnAllCoreTuneProgress;
        _allCoreAutoTuner.LogMessage += (_, msg) => AppendLog(msg);
        _perCoreOcAutoTuner.ProgressChanged += OnPerCoreOcProgress;
        _perCoreOcAutoTuner.LogMessage += (_, msg) => AppendLog(msg);

        LastSmuActionBanner = _smuBridge.StatusSummary;
        AppendLog($"RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} © Hypekagest avviato su {Topology.ProcessorName} ({Safety.Codename}).");
        AppendLog(_smuBridge.StatusSummary);

        // Keep Windows Task Scheduler entry synchronized with the currently running installed exe
        // (prevents stale ancient versions like Release_v5.1.10 from firing on Windows logon!)
        if (_appSettings.AutoApplyOnStartup && SecurityHelper.IsRunningAsAdministrator())
        {
            string? currentExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(currentExe))
            {
                _ = Task.Run(() => _startupTaskService.RefreshTaskPathIfStale(currentExe));
            }
        }

        InitializeProfilesTable();
        RefreshWheaEvents();
        RefreshAiPredictions();
        RefreshAutoTunerProfileCards();
        InitializeEnthusiastLab();
        InitializeDramAndRadeonLabs();
        InitializeDiagnosticWatchdog();
        InitializePureSuiteServices();

        _telemetryService.SamplePerLogicalProcessor();
        SampleTelemetry();
        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _telemetryTimer.Tick += (_, _) => _ = SampleTelemetryAsync();
        _telemetryTimer.Start();
    }

    private async Task SampleTelemetryAsync()
    {
        if (Interlocked.CompareExchange(ref _telemetryTickInFlight, 1, 0) != 0) return;
        try
        {
            bool lowPowerTray = IsTrayLowPowerActive;
            bool pollHybridWhea = HybridOcEnabled && (++_hybridWheaPollCounter % 2 == 0);
            DateTime wheaSince = _lastHybridWheaCheckUtc;
            int nextGpuTick = _radeonTickCounter + 1;
            bool pollRadeon = _radeonBridge != null && IsRadeonGpuSupported &&
                              (!lowPowerTray ? (IsRadeonGpuView || IsEasyMode || nextGpuTick % 5 == 0) : (nextGpuTick % 4 == 0));
            bool pollNvidia = _nvidiaBridge != null && IsNvidiaGpuDetected &&
                              (!lowPowerTray ? (IsRadeonGpuView || IsEasyMode || nextGpuTick % 3 == 0) : (nextGpuTick % 4 == 0));
            bool pollCrashGuard = GameCrashGuardEnabled &&
                                  (lowPowerTray ? (nextGpuTick % 2 == 0) : (nextGpuTick % 4 == 0)) &&
                                  !_hwCoordinator.IsBusy && _hwCoordinator.CanRunBackgroundAutomation;
            var radeonProfSnap = RadeonProfile;
            double lastHotspotSnap = RadeonTelemetry.HotspotTempC;

            // SENSOR ISOLATION: Poll CPU/SMU and GPU drivers (ADLX/NVML) on SEPARATE parallel tasks
            // so a slow GPU driver or EventLog query NEVER stalls or delays CPU SMU telemetry!
            var cpuTask = Task.Run(() =>
            {
                var cpu = _telemetryService.SamplePerLogicalProcessor();
                var sensors = _smuBridge.ReadLiveSensors();
                var mem = PowerPlanService.GetMemoryAndUptime();
                return (cpu, sensors, mem);
            });

            var gpuAndEventsTask = Task.Run(() =>
            {
                int newWhea = 0;
                if (pollHybridWhea)
                {
                    var list = _wheaService.QueryRecentWheaEvents(Topology, wheaSince.AddSeconds(-1), 5);
                    newWhea = list.Count;
                }

                RadeonGpuLiveTelemetry? radeonTel = pollRadeon ? _radeonBridge!.ReadLiveTelemetry() : null;
                NvidiaGpuLiveTelemetry? nvidiaTel = pollNvidia ? _nvidiaBridge!.ReadLiveTelemetry() : null;
                CrashGuardHealEvent? gpuHeal = null;
                int? failingWheaCore = null;
                if (pollCrashGuard)
                {
                    if (_radeonBridge != null && _radeonMlEngine != null && IsRadeonGpuSupported)
                    {
                        double hotC = radeonTel?.HotspotTempC ?? lastHotspotSnap;
                        gpuHeal = _crashGuard.PollGpuTdrAndHeal(_radeonBridge, _radeonMlEngine, radeonProfSnap, hotC);
                    }
                    failingWheaCore = _crashGuard.PollNewCpuWheaCore(_wheaService, Topology);
                }

                return (newWhea, radeonTel, nvidiaTel, gpuHeal, failingWheaCore);
            });

            await Task.WhenAll(cpuTask, gpuAndEventsTask);
            var cpuPolled = cpuTask.Result;
            var gpuPolled = gpuAndEventsTask.Result;

            if (pollHybridWhea) _lastHybridWheaCheckUtc = DateTime.UtcNow;
            ApplySampledTelemetry(
                cpuPolled.cpu.CurrentMHz,
                cpuPolled.cpu.MaxMHz,
                cpuPolled.cpu.LoadPercent,
                cpuPolled.sensors,
                cpuPolled.mem,
                gpuPolled.newWhea,
                prePolledGpu: true,
                polledRadeon: gpuPolled.radeonTel,
                polledNvidia: gpuPolled.nvidiaTel,
                polledGpuHeal: gpuPolled.gpuHeal,
                polledWheaCore: gpuPolled.failingWheaCore);
        }
        catch (Exception ex)
        {
            // P2-11: Never silently swallow telemetry polling failures — record rate-limited diagnostic issue
            _watchdog.RecordIssue(
                "WARN",
                "TELEMETRY_POLL",
                $"TELEMETRY:POLL_{ex.GetType().Name}",
                $"SampleTelemetryAsync exception: {ex.Message}",
                minIntervalSeconds: 60);
        }
        finally
        {
            Interlocked.Exchange(ref _telemetryTickInFlight, 0);
        }
    }

    public void SampleTelemetry()
    {
        var (currentMhz, maxMhz, loads) = _telemetryService.SamplePerLogicalProcessor();
        var sensors = _smuBridge.ReadLiveSensors();
        var mem = PowerPlanService.GetMemoryAndUptime();
        ApplySampledTelemetry(currentMhz, maxMhz, loads, sensors, mem, newHybridWheaCount: 0);
    }

    private void ApplySampledTelemetry(
        double[] currentMhz,
        double[] maxMhz,
        double[] loads,
        LiveHardwareSensors sensors,
        SystemMemorySnapshot mem,
        int newHybridWheaCount,
        bool prePolledGpu = false,
        RadeonGpuLiveTelemetry? polledRadeon = null,
        NvidiaGpuLiveTelemetry? polledNvidia = null,
        CrashGuardHealEvent? polledGpuHeal = null,
        int? polledWheaCore = null)
    {
        var tickSw = Stopwatch.StartNew();
        double sumMhz = 0;
        double peakMhz = 0;
        double sumLoad = 0;

        foreach (var core in Cores)
        {
            double coreCurr = 0;
            double coreMax = 0;
            double coreLoad = 0;
            int valid = 0;

            foreach (int tid in core.LogicalIndices)
            {
                if (tid >= 0 && tid < currentMhz.Length)
                {
                    coreCurr = Math.Max(coreCurr, currentMhz[tid]);
                    coreMax = Math.Max(coreMax, maxMhz[tid]);
                    coreLoad += loads[tid];
                    valid++;
                }
            }

            if (valid > 0)
            {
                core.CurrentClockMHz = coreCurr;
                core.MaxClockMHz = coreMax;
                core.LoadPercent = Math.Clamp(coreLoad / valid, 0, 100);
                sumMhz += coreCurr;
                if (coreCurr > peakMhz) peakMhz = coreCurr;
                sumLoad += core.LoadPercent;
            }
        }

        if (Cores.Count > 0)
        {
            AverageClockMHz = sumMhz / Cores.Count;
            PeakClockMHz = peakMhz;
            AverageLoadPercent = sumLoad / Cores.Count;
        }

        // Live SMU Hardware Sensors (already polled off UI thread in SampleTelemetryAsync!)
        if (sensors.IsLiveSmuData)
        {
            bool isCached = sensors.IsCachedFallback;
            if (sensors.TctlTempC.HasValue)
            {
                LiveTempValue = sensors.TctlTempC.Value;
                LiveTempDisplay = $"{sensors.TctlTempC.Value:F1}°C";
                LiveTempSub = isCached
                    ? "SMU (cache)"
                    : (sensors.TctlTempC.Value >= HybridThermalAbortC ? "CALDA!" : "Tctl Live");
            }
            if (sensors.VcoreVolts.HasValue)
            {
                LiveVcoreValue = sensors.VcoreVolts.Value;
                LiveVcoreDisplay = $"{sensors.VcoreVolts.Value:F3}V";
                LiveVcoreSub = !sensors.VcoreIsActual
                    ? "VID Req (no SVI2)"
                    : (isCached ? "SVI2 (cache)" : "SVI2 Live");

                if (!sensors.VcoreIsActual)
                {
                    _watchdog.Record("VOLT", $"Vcore fallback to requested VID={sensors.VcoreVolts.Value:F3}V (real SVI2/PM Vcore unavailable on {Safety.Codename})", 120);
                }
                else if (ActiveMode == OperatingMode.ManualAllCoreOc && ActiveManualVoltageV <= 1.30 && sensors.VcoreVolts.Value >= 1.38)
                {
                    _watchdog.Record("VOLT_ANOMALY", $"High reported Vcore={sensors.VcoreVolts.Value:F3}V while Manual target={ActiveManualVoltageV:F3}V on {Safety.Codename} (Src={sensors.SourceLabel})", 60);
                }
            }
            if (sensors.PackagePowerWatts.HasValue)
            {
                LivePowerValue = sensors.PackagePowerWatts.Value;
                LivePowerDisplay = $"{sensors.PackagePowerWatts.Value:F0}W";
                LivePowerSub = isCached ? "PPT (cache)" : $"PPT / {ActivePpt}W";
            }
        }
        else
        {
            // Never flap to "Installa PawnIO" when PawnIO/SMU is actually installed!
            bool en = Loc.IsEnglish;
            string statusTempSub = _smuBridge.LiveSmuWriteReady ? "SMU Live..."
                : (_smuBridge.PawnIoDriverInstalled && !_smuBridge.IsRunningAsAdmin ? (en ? "Run Admin" : "Avvia Admin")
                : (_smuBridge.PawnIoDriverInstalled ? (en ? "SMU waiting" : "SMU in attesa") : (en ? "Install PawnIO" : "Installa PawnIO")));

            LiveTempValue = 0;
            LiveTempDisplay = _smuBridge.LiveSmuWriteReady ? "..." : "N/D";
            LiveTempSub = statusTempSub;
            LiveVcoreValue = ActiveManualVoltageV;
            LiveVcoreDisplay = ActiveMode == OperatingMode.ManualAllCoreOc ? $"{ActiveManualVoltageV:F2}V" : "Auto";
            LiveVcoreSub = ActiveMode == OperatingMode.ManualAllCoreOc ? "Target OC" : "PBO2 / BIOS";
            LivePowerValue = ActivePpt;
            LivePowerDisplay = $"{ActivePpt}W";
            LivePowerSub = en ? "PPT Limit" : "Limite PPT";

            if (_smuBridge.PawnIoDriverInstalled && _smuBridge.IsRunningAsAdmin)
            {
                _watchdog.Record("SMU_MISS", $"No live sensors on tick ({statusTempSub}) | Timeouts={_smuBridge.TotalSensorTimeouts} Recoveries={_smuBridge.TotalPipeRecoveries} | {_smuBridge.LastIpcDiagnostic}", 60);
            }
        }

        // NOTE: core.CurrentClockMHz comes from Windows PDH "% Processor Performance" (hardware APERF/MPERF),
        // which ALREADY IS the real effective clock under load!
        // Never compare APERF/MPERF against ZenStates-Core GetCoreClockMhz (MSR 0xC0010293 static P0 base clock ~3500 MHz),
        // because subtracting static 3500 MHz from 4650 MHz boost produces fake 20-25% stretching that rises as boost rises!
        // Instead, treat active Hybrid P2 All-Core OC just like ManualAllCoreOc so ProTelemetryAnalyzer measures TRUE
        // (TargetAllCoreMHz - APERF/MPERF) stretching under heavy load; in PBO2+CO, true stretching is verified via IPC throughput.
        OperatingMode effectiveTelemetryMode =
            (ActiveMode == OperatingMode.HybridOcDynamic && _hybridOcEngine.CurrentState == HybridOcState.ProfileP2HeavyAllCore)
                ? OperatingMode.ManualAllCoreOc
                : ActiveMode;

        // Pro Telemetry Analytics (Real SVI2 Vdroop, VRM LLC Impedance, True Clock Stretching %, Bottleneck Limiter, VSoC/FCLK, MHz/W)
        ProTelemetry = _proTelemetryAnalyzer.Analyze(
            sensors: sensors,
            avgClockMHz: AverageClockMHz,
            peakClockMHz: PeakClockMHz,
            avgLoadPct: AverageLoadPercent,
            activePptLimitW: ActivePpt,
            activeTdcLimitA: ActiveTdc,
            activeEdcLimitA: ActiveEdc,
            safeThermalLimitC: HybridThermalAbortC,
            targetManualFreqMHz: ActiveManualFreqMHz,
            targetManualVoltV: ActiveManualVoltageV,
            activeMode: effectiveTelemetryMode,
            safety: Safety,
            smuLiveReady: _smuBridge.LiveSmuWriteReady);

        // Tick Dynamic Multi-Tier Hybrid OC Engine ONLY when no tuner/emergency reset is active & sensors are live (not cached fallback!)
        if (HybridOcEnabled && SelectedProfile != null && _hwCoordinator.CanRunBackgroundAutomation)
        {
            int activeLoadedThreads = ComputeActiveLoadedThreads();
            bool isGameActive = HasAnyLiveGpuTelemetry && GetUnifiedLiveGpuTelemetry().GpuLoadPercent >= 45;
            double? freshTempC = (sensors.IsLiveSmuData && !sensors.IsCachedFallback) ? sensors.TctlTempC : null;
            _hybridOcEngine.TickDynamicTable(
                AverageLoadPercent,
                activeLoadedThreads,
                freshTempC,
                sensors.IsCachedFallback ? null : sensors.PackagePowerWatts,
                sensors.IsCachedFallback ? null : sensors.EdcAmps,
                isGameActive,
                newHybridWheaCount,
                SelectedProfile,
                BuildHybridConfig(),
                ProfilesTable);
        }

        RamUsageText = $"{mem.UsedRamGB:F1} / {mem.TotalRamGB:F1} GB ({mem.MemoryLoadPercent}%)";
        UptimeText = $"Uptime {(int)mem.Uptime.TotalHours}h {mem.Uptime.Minutes:D2}m";

        if (prePolledGpu)
        {
            ApplyPrePolledGpuAndCrashGuard(polledRadeon, polledNvidia, polledGpuHeal, polledWheaCore);
        }
        else
        {
            TickRadeonTelemetry();
        }
        TickEnthusiastTelemetry(sensors);

        tickSw.Stop();
        _watchdog.RecordTickPerformance(tickSw.Elapsed.TotalMilliseconds);
        TickDiagnosticWatchdog();
        RefreshX3dLiveEfficiency(sensors);
        PublishHypeBoostBridgeTick();
        if (IsEasyMode && !IsWindowHiddenInTray) RefreshEzModeProperties();

        TelemetrySampled?.Invoke(this, (AverageClockMHz, PeakClockMHz, AverageLoadPercent, ProTelemetry.CurrentVdroopMv, LiveTempValue));
    }

    public void ResetProTelemetryPeaks()
    {
        _proTelemetryAnalyzer.ResetSessionPeaks();
        SampleTelemetry();
        AppendLog("[Pro Telemetry] Picchi sessione (Vdroop, Clock Stretch, Tctl, Vcore Min/Max) azzerati.");
    }

    private void OnCoordinatorStateChanged()
    {
        var disp = Application.Current?.Dispatcher;
        if (disp != null && disp.Thread.IsAlive && !disp.HasShutdownStarted && !disp.HasShutdownFinished && !disp.CheckAccess())
        {
            disp.BeginInvoke(NotifyAllOperationGuardsChanged);
        }
        else
        {
            NotifyAllOperationGuardsChanged();
        }
    }

    private static HardwareApplyStatus CombineSmuStatuses(params SmuApplyResult[] results)
    {
        if (results.Length == 0) return HardwareApplyStatus.Unknown;
        if (results.Any(r => r.Status == HardwareApplyStatus.Cancelled)) return HardwareApplyStatus.Cancelled;
        if (results.Any(r => r.SimulatedOnly || r.Status == HardwareApplyStatus.Simulated)) return HardwareApplyStatus.Simulated;
        if (results.All(r => r.Status == HardwareApplyStatus.Verified && r.Success)) return HardwareApplyStatus.Verified;
        if (results.All(r => r.Success) && results.Any(r => r.Status == HardwareApplyStatus.AppliedUnverified))
            return HardwareApplyStatus.AppliedUnverified;
        if (results.Any(r => r.Success || r.Status is HardwareApplyStatus.Partial or HardwareApplyStatus.AppliedUnverified))
            return HardwareApplyStatus.Partial;
        if (results.All(r => r.Status == HardwareApplyStatus.Unsupported)) return HardwareApplyStatus.Unsupported;
        return HardwareApplyStatus.Failed;
    }

    public bool ResumeAutomationsExplicitly()
    {
        bool resumed = _hwCoordinator.ResumeAutomations(requireIdleAndReconciled: true);
        if (resumed)
        {
            AppendLog("[Coordinator] Automatismi (Hybrid OC / App-Aware) riattivati su conferma esplicita utente.");
        }
        else
        {
            AppendLog($"[Coordinator] Impossibile riattivare automatismi: stato={_hwCoordinator.CurrentState}, residualWrites={_hwCoordinator.HasUncertainResidualWrites}.");
        }
        return resumed;
    }

    public SmuApplyResult ApplyActiveModeToSmu(bool explicitUserResumeAutomations = false)
    {
        if (SelectedProfile == null)
        {
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Failed, Message = "Nessun profilo attivo." };
        }

        // P0-04 & N01 Guard: NEVER allow direct SMU apply while an exclusive tuner, EmergencyReset or ShuttingDown is active!
        if (_hwCoordinator.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown || _hwCoordinator.IsBusy)
        {
            string blockedMsg = $"Applicazione profilo bloccata: operazione prioritaria in corso ({_hwCoordinator.CurrentState}: {_hwCoordinator.ActiveOperationName}).";
            LastSmuActionBanner = blockedMsg;
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Cancelled, Message = blockedMsg };
        }

        SaveCurrentProfile();
        WriteBlackBoxHeartbeatNow(scanMonitors: false);
        SmuApplyResult res;

        switch (ActiveMode)
        {
            case OperatingMode.StockEco:
                res = _smuBridge.ApplyPboLimits(Math.Min(ActivePpt, 88), Math.Min(ActiveTdc, 60), Math.Min(ActiveEdc, 90), ActiveThermalLimit, 1);
                break;

            case OperatingMode.Pbo2CurveOptimizer:
                var pbo = _smuBridge.ApplyPboLimits(ActivePpt, ActiveTdc, ActiveEdc, ActiveThermalLimit, ActivePboScalar, boostOverrideOffsetMHz: ActiveBoostOverride);
                var co = _smuBridge.ApplyPerCoreCurveOptimizer(SelectedProfile.PerCoreCoOffsets);
                var pboCoStatus = CombineSmuStatuses(pbo, co);
                bool pboCoOk = pbo.Success && co.Success && !pbo.SimulatedOnly && !co.SimulatedOnly;
                res = new SmuApplyResult
                {
                    Success = pboCoOk,
                    SimulatedOnly = pbo.SimulatedOnly || co.SimulatedOnly,
                    Status = pboCoStatus,
                    ParameterOutcomes = pbo.ParameterOutcomes.Concat(co.ParameterOutcomes).ToArray(),
                    Message = $"[{pboCoStatus}] {pbo.Message} | {co.Message}"
                };
                break;

            case OperatingMode.HybridOcDynamic:
                var pboHyb = _smuBridge.ApplyPboLimits(ActivePpt, ActiveTdc, ActiveEdc, ActiveThermalLimit, ActivePboScalar, boostOverrideOffsetMHz: ActiveBoostOverride);
                var coHyb = _smuBridge.ApplyPerCoreCurveOptimizer(SelectedProfile.PerCoreCoOffsets);
                var hybStatus = CombineSmuStatuses(pboHyb, coHyb);
                bool hybOk = pboHyb.Success && coHyb.Success && !pboHyb.SimulatedOnly && !coHyb.SimulatedOnly;
                if (hybOk && explicitUserResumeAutomations)
                {
                    _hwCoordinator.ResumeAutomations(requireIdleAndReconciled: true);
                }
                if (hybOk) HybridOcEnabled = true;
                res = new SmuApplyResult
                {
                    Success = hybOk,
                    SimulatedOnly = pboHyb.SimulatedOnly || coHyb.SimulatedOnly,
                    Status = hybStatus,
                    ParameterOutcomes = pboHyb.ParameterOutcomes.Concat(coHyb.ParameterOutcomes).ToArray(),
                    Message = hybOk
                        ? $"Hybrid OC Dinamico [{hybStatus}] (P1 PBO2/CO ↔ P2 {ActiveManualFreqMHz} MHz @ {ActiveManualVoltageV:F3}V, Watchdog {HybridThermalAbortC}°C) | {pboHyb.Message} | {coHyb.Message}"
                        : $"⚠ Hybrid OC [{hybStatus}] ({pboHyb.Message} | {coHyb.Message})"
                };
                break;

            case OperatingMode.ManualAllCoreOc:
                HybridOcEnabled = false;
                res = _smuBridge.ApplySafeAllCoreOc(ActiveManualFreqMHz, ActiveManualVoltageV, ProfileRowScope.ManualAllCore);
                break;

            default:
                res = _smuBridge.RevertToSafeStock();
                break;
        }

        // N01 Guard: Lift automation suspension ONLY on explicit user command AND after verified apply (never implicitly!)
        if (explicitUserResumeAutomations && res.IsFullyVerified)
        {
            _hwCoordinator.ResumeAutomations(requireIdleAndReconciled: true);
        }

        if (res.Success && !res.SimulatedOnly)
        {
            RecordVerifiedCpuSnapshot();
        }
        RefreshPendingHardwareDiffs();
        UpdateTelemetryPollingCadence();

        LastSmuActionBanner = res.Message;
        AppendLog(res.Message);
        return res;
    }

    /// <summary>
    /// P0-03 &amp; N01 Highest-Priority Emergency Stock Revert (Ctrl+Alt+S / Tray / UI / Sensor-Loss):
    /// Atomically suspends Hybrid OC &amp; App-Aware automations, increments OperationEpoch, cancels EVERY active
    /// tuner/stress/benchmark CTS, drains in-flight hardware writes, preserves the user's saved profile untouched,
    /// NEVER invokes ApplyActiveModeToSmu or ResumeAutomations, and executes a fenced stock revert.
    /// </summary>
    public SmuApplyResult RevertToSafeStock() =>
        RevertToSafeStockInternal("Ctrl+Alt+S / RevertToSafeStock");

    private SmuApplyResult RevertToSafeStockInternal(string reason)
    {
        using var emergencyLease = _hwCoordinator.BeginEmergencyReset(reason);
        _suppressActiveModeAutoApply = true;
        try
        {
            if (_hybridOcEnabled)
            {
                _hybridOcEnabled = false;
                if (SelectedProfile != null)
                {
                    _hybridOcEngine.SetEnabled(false, SelectedProfile, BuildHybridConfig(), GetSingleCoreTierRow());
                }
                OnPropertyChanged(nameof(HybridOcEnabled));
            }
            HybridOcStateBadge = "EMERGENCY RESET...";
        }
        finally
        {
            _suppressActiveModeAutoApply = false;
        }

        var res = _smuBridge.RevertToSafeStock(emergencyLease.Epoch);
        bool fullyConfirmed = res.IsFullyVerified && emergencyLease.DrainedAllWriters;
        if (fullyConfirmed)
        {
            _hwCoordinator.MarkResidualWritesReconciled();
            HybridOcStateBadge = "SAFETY REVERT (Stock verificato)";
        }
        else
        {
            HybridOcStateBadge = "⚠ STATO SCONOSCIUTO (Reset non verificato)";
        }

        string drainNote = emergencyLease.DrainedAllWriters
            ? string.Empty
            : " [ATTENZIONE: scritture precedenti non drenate entro il timeout — stato da riconciliare]";
        string banner = fullyConfirmed
            ? $"✓ Ripristino Stock verificato ({reason}): tutti i tuner e gli automatismi sono sospesi fino a riattivazione manuale. {res.Message}"
            : $"⚠ ATTENZIONE: Ripristino Stock NON completamente verificato ({reason} — automatismi sospesi per sicurezza): {res.Message}{drainNote}";
        LastSmuActionBanner = banner;
        AppendLog(banner);
        return fullyConfirmed
            ? res
            : new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = res.SimulatedOnly,
                Status = res.SimulatedOnly ? HardwareApplyStatus.Simulated : (emergencyLease.DrainedAllWriters ? res.Status : HardwareApplyStatus.Unknown),
                ParameterOutcomes = res.ParameterOutcomes,
                Message = banner
            };
    }

    public void ReinitializeSmuBridge()
    {
        _smuBridge.Initialize();
        OnPropertyChanged(nameof(SmuStatusBadge));
        OnPropertyChanged(nameof(SmuStatusDetails));
        LastSmuActionBanner = _smuBridge.StatusSummary;
        AppendLog($"Bridge SMU ricaricato: {_smuBridge.StatusSummary}");
    }

    public async Task<ModuleInstallResult> InstallPawnIoAsync()
    {
        var progress = new Progress<string>(msg =>
        {
            LastSmuActionBanner = msg;
            AppendLog($"[Installer] {msg}");
        });
        var res = await _moduleInstaller.DownloadAndLaunchPawnIoInstallerAsync(_smuBridge.ModulesDirectory, progress);
        LastSmuActionBanner = res.Message;
        AppendLog($"[Installer] {res.Message}");
        return res;
    }

    public async Task<ModuleInstallResult> DownloadZenStatesCoreAsync()
    {
        var progress = new Progress<string>(msg =>
        {
            LastSmuActionBanner = msg;
            AppendLog($"[Installer] {msg}");
        });
        var res = await _moduleInstaller.DownloadZenStatesCoreAsync(_smuBridge.ModulesDirectory, progress);
        if (res.Success)
        {
            ReinitializeSmuBridge();
        }
        LastSmuActionBanner = res.Message;
        AppendLog($"[Installer] {res.Message}");
        return res;
    }

    public void ApplyDiagnosticPreset(int secondsPerCore, int passes, int coarseStep)
    {
        SecondsPerCore = secondsPerCore;
        DiagnosticPasses = passes;
        CoStepForward = coarseStep;
        AutoApplyCoBetweenPasses = true;
    }

    public void NudgeCoreCo(CoreTelemetry core, int delta)
    {
        core.CurveOptimizerOffset = Safety.ClampCo(core.CurveOptimizerOffset + delta);
        if (SelectedProfile != null)
        {
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
            SaveCurrentProfile();
            RefreshPendingHardwareDiffs();
        }
    }

    public (bool Success, string Message) ToggleWindowsStartup(bool enable)
    {
        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RyzenTuner.exe");
        var res = enable
            ? _startupTaskService.EnableStartupTask(exePath)
            : _startupTaskService.DisableStartupTask();

        if (res.Success)
        {
            _appSettings.AutoApplyOnStartup = enable;
            _appSettings.LastActiveProfileName = SelectedProfile?.Name ?? _appSettings.LastActiveProfileName;
            _settingsService.Save(_appSettings);
        }

        OnPropertyChanged(nameof(IsStartupTaskRegistered));
        OnPropertyChanged(nameof(StartupTaskStatusBadge));
        OnPropertyChanged(nameof(StartupToggleButtonText));
        LastSmuActionBanner = res.Message;
        AppendLog($"[Avvio Windows] {res.Message}");
        return res;
    }

    public async Task ExecuteStartupAutoApplyAsync(int stabilizationDelayMs = 5000)
    {
        // P1-09 FIX: Respect current user opt-in preference UNCONDITIONALLY even if App.IsStartupLaunch == true!
        if (!_appSettings.AutoApplyOnStartup)
        {
            AppendLog("[Avvio Windows] Auto-apply disattivato nelle preferenze: nessuna scrittura SMU eseguita.");
            return;
        }

        if (!_settingsService.TryBeginSafeStartupApply(_appSettings))
        {
            string warn = "⚠ PROTEZIONE ANTI-CRASH: applicazione SMU all'avvio saltata dopo un riavvio anomalo! Verifica i valori prima di riapplicare.";
            LastSmuActionBanner = warn;
            AppendLog(warn);
            return;
        }

        try
        {
            var res = ApplyActiveModeToSmu(explicitUserResumeAutomations: false);
            AppendLog($"[Avvio Windows] Profilo '{SelectedProfile?.Name}' [{res.Status}]: {res.Message}");

            // P1-09: Keep PendingApplyGuard armed on failure, partial apply, or unverified/simulated state!
            if (!res.IsFullyVerified)
            {
                AppendLog("[Avvio Windows] ⚠ Applicazione avvio NON completamente verificata — PendingApplyGuard mantenuta armata per sicurezza.");
                return;
            }

            if (stabilizationDelayMs > 0)
            {
                await Task.Delay(stabilizationDelayMs);
            }

            if (!_settingsService.MarkStartupApplySucceeded(_appSettings))
            {
                AppendLog("[Avvio Windows] ⚠ Impossibile salvare lo stato di conferma post-avvio su disco (guardia mantenuta).");
                return;
            }
            AppendLog("[Avvio Windows] Controllo stabilità post-avvio superato (guardia anti-crash disattivata).");
        }
        catch (Exception ex)
        {
            // P1-09 CRITICAL FIX: NEVER clear PendingApplyGuard inside catch!
            AppendLog($"[Avvio Windows] Errore durante applicazione automatica (guardia anti-crash conservata): {ex.Message}");
        }
    }

    public void RefreshPowerPlans()
    {
        var plans = _powerPlanService.GetPowerPlans();
        PowerPlans.Clear();
        foreach (var p in plans) PowerPlans.Add(p);
        SelectedPowerPlan = PowerPlans.FirstOrDefault(p => p.IsActive) ?? PowerPlans.FirstOrDefault();
    }

    public bool ApplySelectedPowerPlan()
    {
        if (SelectedPowerPlan == null) return false;
        bool ok = _powerPlanService.SetActivePowerPlan(SelectedPowerPlan.SchemeGuid);
        if (ok)
        {
            AppendLog($"Piano energetico Windows impostato su: {SelectedPowerPlan.Name}");
            RefreshPowerPlans();
        }
        return ok;
    }

    public void RefreshWheaEvents()
    {
        var events = _wheaService.QueryRecentWheaEvents(Topology, DateTime.UtcNow.AddDays(-14), 50);
        WheaEvents.Clear();
        foreach (var core in Cores) core.WheaCount = 0;

        foreach (var ev in events)
        {
            WheaEvents.Add(ev);
            if (ev.MappedPhysicalCore.HasValue)
            {
                var core = Cores.FirstOrDefault(c => c.CoreIndex == ev.MappedPhysicalCore.Value);
                if (core != null) core.WheaCount++;
            }
        }

        RecentWheaCount = WheaEvents.Count;
    }

    public async Task StartDiagnosticAsync(bool singleCoreOnly)
    {
        if (!CanStartDiagnostic) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "Auto-Tuner CO", out var opLease, out string reject))
        {
            DiagnosticStatus = reject;
            return;
        }

        var targets = singleCoreOnly && SelectedCore != null
            ? new List<CoreTelemetry> { SelectedCore }
            : Cores.ToList();

        if (targets.Count == 0) { opLease?.Dispose(); return; }

        IsDiagnosticRunning = true;
        DiagnosticProgress = 0;
        _diagnosticCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_diagnosticCts);
        using var leaseScope = opLease;
        using var epochScope = _smuBridge.EnterOperationWriteScope(opLease!.Epoch);

        foreach (var c in targets)
        {
            _coSearchStates[c.CoreIndex] = new CoreCoSearchState();
            c.HasConverged = false;
            c.DiagnosticState = CoreDiagnosticState.Untested;
            c.QualityBadge = "In analisi...";
            c.StatusNote = "In coda";
        }

        var options = new DiagnosticOptions
        {
            SecondsPerCore = SecondsPerCore,
            Passes = DiagnosticPasses,
            CoreCycler247Mode = CoreCycler247Mode,
            AutoApplyCoBetweenPasses = AutoApplyCoBetweenPasses,
            EnableMultiRegimeCoStress = EnableMultiRegimeCoStress,
            WorkloadMode = SelectedWorkload,
            UseBothSmtThreads = UseBothSmtThreads,
            StopOnFirstError = StopOnFirstError,
            CoStepBackOnFailure = CoStepBack,
            CoStepAggressiveOnPass = CoStepForward,
            MinCoLimit = Safety.MinCoOffset,
            MaxCoLimit = Safety.MaxCoOffset,
            UseExternalStressTool = UseExternalStressTool,
            ExternalExecutablePath = ExternalToolPath,
            ExternalArgumentsTemplate = ExternalToolArgs
        };

        try
        {
            // Stage 0: Capture TRUE Stock (CO=0) per-core + all-core AVX2 IPC baseline BEFORE going negative!
            await CaptureAutoTunerStockIpcBaselinesAsync(targets, _diagnosticCts.Token);

            // P1-03 & v5.2.2: Skip already-converged cores on later passes so verified limits stay locked!
            var diagResults = await _stressEngine.RunDiagnosticAsync(
                Topology, targets, options, _diagnosticCts.Token,
                onCoreCompletedAsync: HandleCoreTestCompletedAsync,
                shouldSkipCore: coreIdx => _coSearchStates.TryGetValue(coreIdx, out var st) && st.HasConverged);

            // v5.2.2 ANTI-"-30" GUARANTEE: Lock every tested core strictly to its VERIFIED safe CO
            // (never leaving any core on an untested NextTestOffset!) and push final safe CO map to SMU.
            var finalSafeCoMap = new Dictionary<int, int>();
            foreach (var c in targets)
            {
                _coSearchStates.TryGetValue(c.CoreIndex, out var st);
                bool isGold = c.CppcRank is 1 or 2;
                int finalSafe = CurveOptimizerAdvisor.ResolveFinalVerifiedSafeOffset(st, c.CurveOptimizerOffset, Safety, isGold);
                c.CurveOptimizerOffset = finalSafe;
                c.RecommendedCoOffset = finalSafe;
                if (SelectedProfile != null) SelectedProfile.PerCoreCoOffsets[c.CoreIndex] = finalSafe;
                finalSafeCoMap[c.CoreIndex] = finalSafe;
            }
            if (finalSafeCoMap.Count > 0 && _smuBridge.LiveSmuWriteReady && Safety.SupportsCurveOptimizer)
            {
                await Task.Run(() => _smuBridge.ApplyPerCoreCurveOptimizer(finalSafeCoMap), _diagnosticCts.Token);
            }
            RefreshPendingHardwareDiffs();

            int testedCoreIds = diagResults.Select(r => r.PhysicalCoreIndex).Distinct().Count();
            bool anyUnresolvedError = targets.Any(c => c.DiagnosticState is CoreDiagnosticState.Unstable or CoreDiagnosticState.WheaDetected);
            bool allTargetsCovered = testedCoreIds >= targets.Count && !anyUnresolvedError && !_diagnosticCts.IsCancellationRequested;

            // Stage 2: Verify real Multi-Core AVX2 throughput >= Stock CO=0 (re-tests after backoff — P1-05!)
            var mcStretchRes = await VerifyAllCoreMultiThreadNoStretchAsync(targets, _diagnosticCts.Token);

            var createdProfile = SaveAutoTunerCoAsNewProfile();
            bool scOk = false;
            string scSummary = string.Empty;
            if (allTargetsCovered && AutoCalibrateProfilesTableAndEnableHybrid && !_diagnosticCts.IsCancellationRequested)
            {
                DiagnosticProgress = 80;
                DiagnosticStatus = "Sequenza Completa: Fase A (Max Clock 1T ogni singolo core) -> Fase B (Scalata All-Core) -> Fase C (ALL AVX2) -> Hybrid OC...";
                AppendLog("[Auto-Tuner -> Sequenza Completa] Avvio test clock massimo singolo core uno per uno + scalata All-Core/ALL (GAME) + verifica ALL (AVX2)...");
                var scRes = await _perCoreOcAutoTuner.RunLightThreadSingleCoreOcAsync(
                    Topology, Cores, ActiveManualFreqMHz, ActiveManualVoltageV,
                    secondsPerStep: Math.Clamp(SecondsPerCore / 2, 6, 15),
                    thermalAbortC: HybridThermalAbortC,
                    cancellationToken: _diagnosticCts.Token,
                    stepMHz: 25,
                    testEveryCoreIndividually: true,
                    escalateAllCoreFromScratch: true);
                scSummary = scRes.Summary;
                if (scRes.Success && scRes.LiveHardwareVerified && scRes.Avx2Certified)
                {
                    scOk = true;
                    UpdateProfilesTableFromSingleCoreOc(scRes);
                    SingleCoreOcProgress = 100;
                    SingleCoreOcStatus = scRes.Summary;
                    HybridOcEnabled = true;
                    AppendLog($"[Auto-Tuner -> Hybrid OC] Sequenza completa terminata! Profiles Table calibrata e Hybrid OC Dinamico attivato automaticamente! ({scRes.Summary})");
                }
                else
                {
                    SingleCoreOcStatus = scRes.Summary;
                    AppendLog($"[Auto-Tuner -> Hybrid OC] ⚠ Calibrazione completa NON certificata: {scRes.Summary} (Hybrid OC NON attivato).");
                }
            }

            bool fullDiagVerified = allTargetsCovered && mcStretchRes.Verified && (!AutoCalibrateProfilesTableAndEnableHybrid || scOk);
            if (fullDiagVerified)
            {
                createdProfile.MarkHardwareCertified();
                _profileService.SaveProfile(createdProfile);
            }
            else
            {
                createdProfile.InvalidateCertification();
                _profileService.SaveProfile(createdProfile);
            }

            DiagnosticProgress = 100;
            DiagnosticStatus = fullDiagVerified
                ? (AutoCalibrateProfilesTableAndEnableHybrid
                    ? $"Auto-Tuner + Profiles Table completati e verificati! '{createdProfile.Name}' salvato e Hybrid OC Dinamico ATTIVO."
                    : $"Auto-Tuner completato (zero Clock Stretching)! Creato e verificato '{createdProfile.Name}'.")
                : $"⚠ Auto-Tuner salvato come BOZZA/PARZIALE ('{createdProfile.Name}'): coperti {testedCoreIds}/{targets.Count} core, MC={mcStretchRes.Summary}{(AutoCalibrateProfilesTableAndEnableHybrid && !scOk ? $" | Hybrid: {scSummary}" : "")}";
            AppendLog($"[Auto-Save] '{createdProfile.Name}' salvato (certificato={fullDiagVerified}).");
            RefreshWheaEvents();
            RefreshAiPredictions();
            if (fullDiagVerified)
            {
                await TryAutoUploadCloudFleetAsync("Auto-Tuner CO");
            }
        }
        catch (OperationCanceledException)
        {
            DiagnosticStatus = "Diagnostica interrotta dall'utente.";
            AppendLog("Diagnostica annullata.");
        }
        finally
        {
            IsDiagnosticRunning = false;
            _diagnosticCts?.Dispose();
            _diagnosticCts = null;
        }
    }

    public void StopDiagnostic() => _diagnosticCts?.Cancel();

    public TuningCheckpoint? PendingCrashCheckpoint => _checkpointService.LoadPendingCrashCheckpoint();

    public void DiscardCrashCheckpoint() => _checkpointService.ClearCheckpoint();

    public enum CrashRecoveryRoute
    {
        RejectInvalid,
        ResumeGamingOc,
        ResumeAllCoreOc,
        RestartSingleCoreFresh,
        KeepSafeRecovered
    }

    /// <summary>
    /// P0-05: Pure, side-effect-free validation and exhaustive routing of a crash checkpoint
    /// BEFORE mutating ML, cores, profiles or starting any tuner.
    /// </summary>
    public (bool IsValid, CrashRecoveryRoute Route, int SafeFreqMHz, int ResumeFreqMHz, string TunerLabel, string Reason)
        PlanCrashCheckpointRecovery(TuningCheckpoint? cp, bool userConfirmedResume)
    {
        var (ok, status, reason) = TuningCheckpointService.ValidateCheckpoint(cp, Topology);
        if (!ok || cp == null)
        {
            return (false, CrashRecoveryRoute.RejectInvalid, Safety.DefaultAllCoreFreqMHz, Safety.DefaultAllCoreFreqMHz, "Sconosciuto", $"{status}: {reason}");
        }

        int safeFreq = TuningCheckpointService.ComputeRecoveredSafeFreqMHz(cp, Safety);
        int resumeFreq = TuningCheckpointService.ComputeResumeVerifyFreqMHz(cp, Safety);

        if (cp.TunerKind.Equals("GamingOc", StringComparison.OrdinalIgnoreCase))
        {
            return (true, userConfirmedResume ? CrashRecoveryRoute.ResumeGamingOc : CrashRecoveryRoute.KeepSafeRecovered,
                safeFreq, resumeFreq, "Gaming OC Auto", "OK");
        }
        if (cp.TunerKind.Equals("AllCoreOc", StringComparison.OrdinalIgnoreCase))
        {
            return (true, userConfirmedResume ? CrashRecoveryRoute.ResumeAllCoreOc : CrashRecoveryRoute.KeepSafeRecovered,
                safeFreq, resumeFreq, "Auto-Tuner All-Core OC", "OK");
        }
        if (cp.TunerKind.Equals("SingleCoreTableOc", StringComparison.OrdinalIgnoreCase))
        {
            // P0-05: NEVER route SingleCoreTableOc to ResumeAllCoreOc! Offer a fresh Single-Core test instead.
            return (true, userConfirmedResume ? CrashRecoveryRoute.RestartSingleCoreFresh : CrashRecoveryRoute.KeepSafeRecovered,
                safeFreq, safeFreq, "Single-Core OC (1T-4T)", "OK");
        }

        return (false, CrashRecoveryRoute.RejectInvalid, Safety.DefaultAllCoreFreqMHz, Safety.DefaultAllCoreFreqMHz, "Sconosciuto", $"Tipo sconosciuto: {cp.TunerKind}");
    }

    /// <summary>
    /// P0-05: Recovers ONLY verified stable state after user choice and checkpoint validation.
    /// Never mutates ML/cores/profiles on invalid checkpoints and never converts SingleCoreTableOc into All-Core OC!
    /// </summary>
    public (int SafeFreqMHz, int ResumeVerifyFreqMHz, string Summary) RecoverStableStateFromCrashCheckpoint(TuningCheckpoint cp, bool recordCrashObservation = false)
    {
        var (isValid, _, safeFreq, resumeFreq, _, reason) = PlanCrashCheckpointRecovery(cp, userConfirmedResume: false);
        if (!isValid)
        {
            string rejectMsg = $"[Crash Recovery] Checkpoint scartato senza modifiche ({reason}).";
            AppendLog(rejectMsg);
            return (Safety.DefaultAllCoreFreqMHz, Safety.DefaultAllCoreFreqMHz, rejectMsg);
        }

        double safeVolt = cp.LastStableWasVerified && cp.LastStableVoltageV > 0.8
            ? Safety.ClampVoltage(cp.LastStableVoltageV)
            : Safety.DefaultAllCoreVoltageV;

        // P0-05: Defer ML learning unless explicitly requested on an accepted, validated crash checkpoint (and NEVER mark hadWhea=true!)
        if (recordCrashObservation && cp.LastStableWasVerified)
        {
            int mlCore = cp.AttemptedCoreIndex >= 0 && cp.AttemptedCoreIndex < Topology.PhysicalCores ? cp.AttemptedCoreIndex : 0;
            int mlCo = cp.AttemptedCoreIndex >= 0 ? cp.AttemptedCoreCo : (Cores.FirstOrDefault()?.CurveOptimizerOffset ?? 0);
            _mlEngine.ObserveCoreTest(
                Topology,
                mlCore,
                testedCo: mlCo,
                freqMHz: cp.AttemptedFreqMHz > 500 ? cp.AttemptedFreqMHz : safeFreq,
                voltV: safeVolt,
                passed: false,
                hadWhea: false);
        }

        // Restore any verified per-core CO & peaks saved before crash (strictly validated core IDs)
        if (cp.VerifiedCoByCore.Count > 0)
        {
            _isApplyingProfile = true;
            try
            {
                foreach (var core in Cores)
                {
                    if (cp.VerifiedCoByCore.TryGetValue(core.CoreIndex, out int co))
                    {
                        core.CurveOptimizerOffset = Safety.ClampCo(co);
                        core.RecommendedCoOffset = core.CurveOptimizerOffset;
                        core.HasConverged = true;
                    }
                    if (cp.MeasuredPeakMHzByCore.TryGetValue(core.CoreIndex, out int peak) && peak > 500)
                    {
                        core.MeasuredMaxBoostMHz = peak;
                    }
                }
            }
            finally
            {
                _isApplyingProfile = false;
            }
        }

        if (cp.TunerKind.Equals("SingleCoreTableOc", StringComparison.OrdinalIgnoreCase))
        {
            string scMsg = $"Recupero Single-Core OC dopo crash a {cp.AttemptedFreqMHz} MHz (Core #{cp.AttemptedCoreIndex}): frequenza single-core NON applicata All-Core; profili All-Core lasciati intatti.";
            SingleCoreOcStatus = scMsg;
            RefreshAiPredictions();
            RefreshAutoTunerProfileCards();
            LastSmuActionBanner = scMsg;
            AppendLog($"[Crash Recovery SingleCore] {scMsg}");
            return (safeFreq, safeFreq, scMsg);
        }
        else if (cp.TunerKind.Equals("GamingOc", StringComparison.OrdinalIgnoreCase))
        {
            if (cp.LastStableWasVerified)
            {
                var recoveredRes = new PerCoreOcResult
                {
                    Success = true,
                    GeneratedGamingProfile = PerCoreOcAutoTuner.BuildAutoGamingProfile(
                        Topology,
                        cp.VerifiedCoByCore.Count > 0 ? cp.VerifiedCoByCore : Cores.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset),
                        cp.MeasuredPeakMHzByCore.Count > 0 ? cp.MeasuredPeakMHzByCore : Cores.ToDictionary(c => c.CoreIndex, c => safeFreq),
                        safeFreq,
                        safeVolt),
                    MeasuredPeakMHzPerCore = cp.MeasuredPeakMHzByCore,
                    OptimalCoPerCore = cp.VerifiedCoByCore.Count > 0 ? cp.VerifiedCoByCore : Cores.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset),
                    MeasuredAllGameMHz = safeFreq,
                    ValidatedGamingVoltageV = safeVolt,
                    UsedActiveFreqOverclock = Safety.SupportsManualAllCoreOc,
                    Summary = $"Recuperato dopo crash a {cp.AttemptedFreqMHz} MHz -> ultimo step verificato {safeFreq} MHz @ {safeVolt:F3}V"
                };

                var gp = recoveredRes.GeneratedGamingProfile;
                var existing = Profiles.FirstOrDefault(p => p.Name.Equals(gp.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null) Profiles[Profiles.IndexOf(existing)] = gp;
                else Profiles.Add(gp);

                ActiveManualFreqMHz = safeFreq;
                ActiveManualVoltageV = safeVolt;
                _profileService.SaveProfile(gp);
                SelectedProfile = gp;
                UpdateProfilesTableFromGamingOc(recoveredRes);
                PerCoreGamingOcStatus = recoveredRes.Summary;
            }
            else
            {
                PerCoreGamingOcStatus = $"Crash durante Gaming OC a {cp.AttemptedFreqMHz} MHz senza step verificato precedente -> profilo lasciato intatto.";
            }
        }
        else if (cp.TunerKind.Equals("AllCoreOc", StringComparison.OrdinalIgnoreCase))
        {
            if (cp.LastStableWasVerified)
            {
                var recoveredAllCore = new AllCoreOcResult
                {
                    Success = true,
                    RecommendedFreqMHz = safeFreq,
                    RecommendedVoltageV = safeVolt,
                    StoppedByWheaOrError = true,
                    Summary = $"Recuperato dopo crash a {cp.AttemptedFreqMHz} MHz -> ultimo step verificato {safeFreq} MHz @ {safeVolt:F3}V"
                };
                ActiveManualFreqMHz = safeFreq;
                ActiveManualVoltageV = safeVolt;
                SaveCurrentProfile();
                UpdateProfilesTableFromAllCoreOc(recoveredAllCore);
                AllCoreTuneStatus = recoveredAllCore.Summary;
            }
            else
            {
                AllCoreTuneStatus = $"Crash durante All-Core OC a {cp.AttemptedFreqMHz} MHz senza step verificato precedente -> profilo lasciato intatto.";
            }
        }

        RefreshAiPredictions();
        RefreshAutoTunerProfileCards();

        string msg = cp.LastStableWasVerified
            ? $"Crash Recovery completato: ultimo step verificato {safeFreq} MHz @ {safeVolt:F3}V recuperato (crash a {cp.AttemptedFreqMHz} MHz)."
            : $"Crash Recovery: nessuno step verificato salvato prima del crash a {cp.AttemptedFreqMHz} MHz; profilo invariato.";
        LastSmuActionBanner = msg;
        AppendLog($"[Crash Recovery] {msg}");
        return (safeFreq, resumeFreq, msg);
    }

    public async Task StartAllCoreAutoTuneAsync(TuningCheckpoint? resumeFromCrash = null)
    {
        if (!CanStartAllCoreTune) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "All-Core Auto-Tuner", out var opLease, out string reject))
        {
            AllCoreTuneStatus = reject;
            return;
        }

        if (resumeFromCrash != null)
        {
            AllCoreStepMHz = AllCoreOcAutoTuner.NormalizeStepMHz(resumeFromCrash.StepMHz);
            if (Enum.TryParse<AllCoreTuningPreset>(resumeFromCrash.AllCorePresetName, out var parsedPreset))
            {
                SelectedAllCorePreset = parsedPreset;
            }
        }

        IsAllCoreTuning = true;
        AllCoreTuneProgress = resumeFromCrash != null ? 80 : 0;
        _allCoreTuneCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_allCoreTuneCts);
        using var leaseScope = opLease;
        using var epochScope = _smuBridge.EnterOperationWriteScope(opLease!.Epoch);

        try
        {
            var res = await _allCoreAutoTuner.RunAutoTuneAsync(
                Topology,
                SelectedAllCorePreset,
                AllCoreSecondsPerStep,
                HybridThermalAbortC,
                _allCoreTuneCts.Token,
                stepMHz: AllCoreStepMHz,
                resumeFromCrash: resumeFromCrash);

            if (res.Success)
            {
                ActiveManualFreqMHz = res.RecommendedFreqMHz;
                ActiveManualVoltageV = res.RecommendedVoltageV;
                SaveCurrentProfile();
                UpdateProfilesTableFromAllCoreOc(res);
                _mlEngine.ObserveAllCoreRun(Topology, res.RecommendedFreqMHz, res.RecommendedVoltageV);
                RefreshAiPredictions();
                AllCoreTuneProgress = 100;
                AllCoreTuneStatus = res.Summary;
                LastSmuActionBanner = res.Summary;
                RefreshWheaEvents();
                await TryAutoUploadCloudFleetAsync("All-Core OC");
            }
        }
        catch (OperationCanceledException)
        {
            _checkpointService.ClearCheckpoint();
            AllCoreTuneStatus = "Auto-Tuner All-Core interrotto dall'utente.";
            AppendLog("[Auto-Tuner All-Core] Interrotto dall'utente.");
        }
        finally
        {
            IsAllCoreTuning = false;
            _allCoreTuneCts?.Dispose();
            _allCoreTuneCts = null;
        }
    }

    public void StopAllCoreAutoTune() => _allCoreTuneCts?.Cancel();

    private void OnAllCoreTuneProgress(object? sender, AllCoreOcStepProgress e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            AllCoreTuneProgress = e.ProgressPercent;
            AllCoreTuneStatus = e.StatusText;
        });
    }

    public async Task StartPerCoreGamingOcAsync(TuningCheckpoint? resumeFromCrash = null)
    {
        if (!CanStartPerCoreGamingOc) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "Per-Core Gaming OC", out var opLease, out string reject))
        {
            PerCoreGamingOcStatus = reject;
            return;
        }

        if (resumeFromCrash != null)
        {
            GamingOcStepMHz = AllCoreOcAutoTuner.NormalizeStepMHz(resumeFromCrash.StepMHz);
        }

        IsPerCoreGamingOcRunning = true;
        PerCoreGamingOcProgress = resumeFromCrash != null ? 80 : 0;
        _perCoreOcCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_perCoreOcCts);
        using var leaseScope = opLease;
        using var epochScope = _smuBridge.EnterOperationWriteScope(opLease!.Epoch);

        try
        {
            var res = await _perCoreOcAutoTuner.RunPerCoreGamingOcAsync(
                Topology, Cores, PerCoreGamingSeconds, HybridThermalAbortC, _perCoreOcCts.Token,
                stepMHz: GamingOcStepMHz, resumeFromCrash: resumeFromCrash);

            if (res.Success)
            {
                var gp = res.GeneratedGamingProfile;
                var existing = Profiles.FirstOrDefault(p => p.Name.Equals(gp.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    int idx = Profiles.IndexOf(existing);
                    Profiles[idx] = gp;
                }
                else
                {
                    Profiles.Add(gp);
                }

                // N07 FIX: Select the new Gaming profile BEFORE updating ActiveManualFreqMHz/VoltageV
                // so the previous profile is NEVER contaminated with the new Gaming OC clock/voltage!
                SelectedProfile = gp;
                if (res.UsedActiveFreqOverclock)
                {
                    ActiveManualFreqMHz = res.MeasuredAllGameMHz;
                    ActiveManualVoltageV = res.ValidatedGamingVoltageV;
                    if (res.Success && res.DoubleConfirmed && res.AppliedLiveToSmu)
                        gp.MarkHardwareCertified();
                }

                _profileService.SaveProfile(gp);
                UpdateProfilesTableFromGamingOc(res);
                RefreshAutoTunerProfileCards();
                RefreshAiPredictions();
                PerCoreGamingOcProgress = 100;
                PerCoreGamingOcStatus = res.Summary;
                LastSmuActionBanner = res.Summary;
                RefreshWheaEvents();
                await TryAutoUploadCloudFleetAsync("Gaming Per-Core OC");
            }
        }
        catch (OperationCanceledException)
        {
            _checkpointService.ClearCheckpoint();
            PerCoreGamingOcStatus = "Test Per-Core Gaming OC interrotto.";
            AppendLog("[Per-Core Gaming OC] Interrotto dall'utente.");
        }
        finally
        {
            IsPerCoreGamingOcRunning = false;
            _perCoreOcCts?.Dispose();
            _perCoreOcCts = null;
        }
    }

    public void StopPerCoreGamingOc() => _perCoreOcCts?.Cancel();

    public async Task StartSingleCoreTierOcAsync()
    {
        if (!CanStartSingleCoreOc) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "Single-Core Tier OC", out var opLease, out string reject))
        {
            SingleCoreOcStatus = reject;
            return;
        }
        IsSingleCoreOcRunning = true;
        SingleCoreOcProgress = 0;
        _singleCoreOcCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_singleCoreOcCts);
        using var leaseScope = opLease;
        using var epochScope = _smuBridge.EnterOperationWriteScope(opLease!.Epoch);

        try
        {
            var res = await _perCoreOcAutoTuner.RunLightThreadSingleCoreOcAsync(
                Topology, Cores, ActiveManualFreqMHz, ActiveManualVoltageV,
                secondsPerStep: Math.Clamp(PerCoreGamingSeconds / 2, 8, 25),
                thermalAbortC: HybridThermalAbortC,
                cancellationToken: _singleCoreOcCts.Token,
                stepMHz: GamingOcStepMHz,
                testEveryCoreIndividually: true,
                escalateAllCoreFromScratch: true);

            if (res.Success)
            {
                UpdateProfilesTableFromSingleCoreOc(res);
                SingleCoreOcProgress = 100;
                SingleCoreOcStatus = res.Summary;
                LastSmuActionBanner = res.Summary;
                HybridOcEnabled = true;
                RefreshWheaEvents();
                RefreshAiPredictions();
                AppendLog($"[Single-Core 1T-4T OC] {res.Summary} -> Hybrid OC Dinamico attivato automaticamente!");
            }
        }
        catch (OperationCanceledException)
        {
            SingleCoreOcStatus = "Test OC Single-Core (1T-4T) interrotto dall'utente.";
            AppendLog("[Single-Core 1T-4T OC] Interrotto dall'utente.");
        }
        finally
        {
            IsSingleCoreOcRunning = false;
            _singleCoreOcCts?.Dispose();
            _singleCoreOcCts = null;
        }
    }

    public void StopSingleCoreTierOc() => _singleCoreOcCts?.Cancel();

    private int ComputeActiveLoadedThreads()
    {
        if (Cores.Count == 0) return 1;
        int smtFactor = Topology.LogicalProcessors > Topology.PhysicalCores ? 2 : 1;
        int activeThreads = 0;
        foreach (var c in Cores)
        {
            if (c.LoadPercent >= 55.0) activeThreads += smtFactor;
            else if (c.LoadPercent >= 20.0) activeThreads += 1;
        }
        return Math.Clamp(activeThreads, 1, Math.Max(1, Topology.LogicalProcessors));
    }

    public void UpdateProfilesTableFromSingleCoreOc(SingleCoreTierOcResult res)
    {
        var coMap = Cores.ToDictionary(c => c.CoreIndex, c => Safety.ClampCo(c.CurveOptimizerOffset));
        int vid1T = (int)Math.Round(Safety.ClampVoltage(res.Certified1T4TVoltageV) * 1000.0);
        int vid5T = (int)Math.Round(Safety.ClampVoltage(res.Certified5T8TVoltageV) * 1000.0);
        int vid9T = (int)Math.Round(Safety.ClampVoltage(res.Certified9T16TVoltageV) * 1000.0);
        int vidGame = (int)Math.Round(Safety.ClampVoltage(res.CertifiedAllGameVoltageV) * 1000.0);
        int vidAvx = (int)Math.Round(Safety.ClampVoltage(res.CertifiedAvx2VoltageV) * 1000.0);

        // Persist per-core certified max 1T frequencies into CoreTelemetry & active TuningProfile!
        if (res.CertifiedMaxMHzByCore != null && res.CertifiedMaxMHzByCore.Count > 0)
        {
            foreach (var kv in res.CertifiedMaxMHzByCore)
            {
                var core = Cores.FirstOrDefault(c => c.CoreIndex == kv.Key);
                if (core != null) core.MeasuredMaxBoostMHz = kv.Value;
                if (SelectedProfile != null) SelectedProfile.PerCoreMaxFreqMHz[kv.Key] = kv.Value;
            }
        }

        if (res.UsedActiveSingleCoreOc && res.CertifiedAllGameFreqMHz >= Safety.MinManualFreqMHz)
        {
            ActiveManualFreqMHz = res.CertifiedAllGameFreqMHz;
            ActiveManualVoltageV = res.CertifiedAllGameVoltageV;
            SaveCurrentProfile();
        }

        void SetTier(string name, int freq, int vidMv, bool dynamicMode, ProfileRowScope scope)
        {
            var row = ProfilesTable.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (row == null) return;
            row.Enabled = true;
            row.TargetFreqMHz = Safety.ClampFrequencyMHz(freq);
            row.VidMv = vidMv;
            row.Dynamic = dynamicMode;
            row.Scope = scope;
            row.PerCoreCo = new Dictionary<int, int>(coMap);
            row.UpdatedAtUtc = DateTime.UtcNow;
        }

        _suppressProfilesTableSave = true;
        try
        {
            // P0-01: Binding ProfileRowScope prevents 1T-4T or interpolated tiers from ever being treated as ManualAllCore!
            bool midTiersDynamic = res.MidTiersInterpolated || !res.UsedActiveSingleCoreOc;
            SetTier("1T-4T", res.Certified1T4TFreqMHz, vid1T, dynamicMode: !res.UsedActiveSingleCoreOc,
                scope: res.UsedActiveSingleCoreOc ? ProfileRowScope.SingleCoreOnly : ProfileRowScope.DynamicPbo);
            SetTier("5T-8T", res.Certified5T8TFreqMHz, vid5T, dynamicMode: midTiersDynamic, scope: ProfileRowScope.DynamicPbo);
            SetTier("9T-16T", res.Certified9T16TFreqMHz, vid9T, dynamicMode: midTiersDynamic, scope: ProfileRowScope.DynamicPbo);
            SetTier("ALL (GAME)", res.CertifiedAllGameFreqMHz, vidGame, dynamicMode: !res.UsedActiveSingleCoreOc,
                scope: res.UsedActiveSingleCoreOc ? ProfileRowScope.AllCoreGaming : ProfileRowScope.DynamicPbo);
            SetTier("ALL (AVX2)", res.CertifiedAvx2FreqMHz, vidAvx, dynamicMode: !Safety.SupportsManualAllCoreOc,
                scope: Safety.SupportsManualAllCoreOc ? ProfileRowScope.AllCoreAvx2 : ProfileRowScope.DynamicPbo);
            SetTier("MANUAL OC", res.CertifiedAvx2FreqMHz, vidAvx, dynamicMode: false, scope: ProfileRowScope.ManualAllCore);
        }
        finally
        {
            _suppressProfilesTableSave = false;
        }
        _profileService.SaveProfilesTable(ProfilesTable);
    }

    private void OnPerCoreOcProgress(object? sender, PerCoreOcProgressEventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (IsSingleCoreOcRunning)
            {
                SingleCoreOcProgress = e.ProgressPercent;
                SingleCoreOcStatus = e.StatusText;
            }
            else
            {
                PerCoreGamingOcProgress = e.ProgressPercent;
                PerCoreGamingOcStatus = e.StatusText;
            }
        });
    }

    public void RefreshAiPredictions()
    {
        foreach (var core in Cores)
        {
            core.AiPredictedCo = _mlEngine.PredictOptimalStartCo(Topology, core.CoreIndex);
            core.AiWheaRiskPercent = _mlEngine.PredictWheaRiskPercent(
                Topology, core.CoreIndex, core.CurveOptimizerOffset, ActiveManualFreqMHz, ActiveManualVoltageV);
        }

        AverageAiWheaRisk = Cores.Count > 0 ? Math.Round(Cores.Average(c => c.AiWheaRiskPercent), 1) : 0;
        var (score, tier) = _mlEngine.ComputeSiliconLotteryScore(
            Topology, Cores, null);
        SiliconScore = score;
        SiliconTierLabel = tier;
        OnPropertyChanged(nameof(LocalMlSamples));
        OnPropertyChanged(nameof(CloudFleetSamples));

        var previewPayload = BuildAnonymousSubmission();
        AnonymousPayloadPreview = System.Text.Json.JsonSerializer.Serialize(previewPayload,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    public void ApplyAiPredictionsToProfile()
    {
        if (SelectedProfile == null) return;
        foreach (var core in Cores)
        {
            core.CurveOptimizerOffset = Safety.ClampCo(core.AiPredictedCo);
            core.RecommendedCoOffset = core.CurveOptimizerOffset;
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
        }

        if (Safety.SupportsManualAllCoreOc)
        {
            int predictedFreq = Math.Min(_mlEngine.PredictOptimalAllCoreFreqMHz(Topology), Safety.DefaultAllCoreFreqMHz + 150);
            ActiveManualFreqMHz = predictedFreq;
            double safePairedV = ComputeSafePairedVoltageV(predictedFreq, Safety);
            if (ActiveManualVoltageV < safePairedV)
            {
                ActiveManualVoltageV = safePairedV;
            }
        }

        SaveCurrentProfile();
        RefreshAiPredictions();
        LastSmuActionBanner = $"Predizioni RyzenPilot AI applicate e salvate in '{SelectedProfile.Name}'.";
        AppendLog($"[RyzenPilot AI] {LastSmuActionBanner}");
    }

    /// <summary>
    /// Ensures any automatically assigned All-Core / Hybrid P2 frequency is always paired with a safe,
    /// realistic daily voltage (never leaving e.g. 4650 MHz starved at 1.215V on Vermeer!).
    /// </summary>
    public static double ComputeSafePairedVoltageV(int targetFreqMHz, RyzenSafetyEnvelope env)
    {
        int mhzAboveDefault = Math.Max(0, targetFreqMHz - env.DefaultAllCoreFreqMHz);
        double scaled = env.DefaultAllCoreVoltageV + (mhzAboveDefault / 100.0) * 0.032;
        // AI auto-pairing stays strictly at or below VoltageWarningThresholdV (never auto-enters high-voltage warning zone!)
        double safeCeiling = Math.Min(env.HardMaxVoltageV - 0.025, Math.Min(env.VoltageWarningThresholdV, env.RecommendedMaxDailyVoltageV));
        safeCeiling = Math.Max(env.DefaultAllCoreVoltageV, safeCeiling);
        return Math.Round(Math.Clamp(scaled, env.DefaultAllCoreVoltageV, safeCeiling), 3);
    }

    public async Task<(bool Success, string Message)> SyncCloudFleetAsync()
    {
        CloudStatusText = "Connessione al Cloud Fleet in corso...";
        string? workerPriorsUrl = CloudFleetService.ResolvePriorsUrl(CloudCollectorUrl);
        var res = await _cloudFleet.DownloadAndMergeFleetPriorsAsync(_mlEngine, workerPriorsUrl);
        CloudStatusText = res.Message;
        RefreshAiPredictions();
        LastSmuActionBanner = res.Message;
        AppendLog($"[Cloud Fleet] {res.Message}");
        return (res.Success, res.Message);
    }

    private async Task TryAutoUploadCloudFleetAsync(string triggerName)
    {
        if (!CloudFleetOptIn) return;
        // P2-03: Never upload uncertified benchmarks or unverified active configurations as stable OC samples!
        if (SelectedProfile == null || !SelectedProfile.IsCertificationValid())
        {
            AppendLog($"[Cloud Fleet Auto] ({triggerName}) Upload saltato: profilo corrente non certificato da prova di stabilità verificata.");
            return;
        }
        if (CloudFleetService.ResolveSubmitUrl(CloudCollectorUrl) == null) return;

        var payload = BuildAnonymousSubmission();
        var res = await _cloudFleet.UploadAnonymousSessionAsync(
            payload, CloudCollectorUrl, _profileService.ProfilesDirectory, allowLocalFallback: false);
        CloudStatusText = res.Message;
        AppendLog($"[Cloud Fleet Auto] ({triggerName}) {res.Message}");
        if (res.Success)
        {
            // P2-02: Refresh from remote without artificially incrementing CloudFleetSamples if server dataset did not change!
            await SyncCloudFleetAsync();
        }
    }

    public async Task<(bool Success, string Message)> UploadToCloudFleetAsync()
    {
        var payload = BuildAnonymousSubmission();
        var res = await _cloudFleet.UploadAnonymousSessionAsync(
            payload, CloudCollectorUrl, _profileService.ProfilesDirectory);
        CloudStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Cloud Fleet] {res.Message}");
        if (res.Success)
        {
            int before = CloudFleetSamples;
            await SyncCloudFleetAsync();
            if (CloudFleetSamples <= before)
            {
                _mlEngine.RecordCloudUploadAccepted();
                RefreshAiPredictions();
            }
            string combinedMsg = $"{res.Message} ({CloudFleetSamples:N0} campioni nel Cloud Fleet)";
            CloudStatusText = combinedMsg;
            LastSmuActionBanner = combinedMsg;
            return (true, combinedMsg);
        }
        return res;
    }

    private AnonymousFleetSubmission BuildAnonymousSubmission()
    {
        var coMap = new Dictionary<int, int>();
        var peakMap = new Dictionary<int, int>();
        foreach (var c in Cores)
        {
            coMap[c.CoreIndex] = c.CurveOptimizerOffset;
            if (c.MeasuredMaxBoostMHz > 100)
            {
                peakMap[c.CoreIndex] = (int)Math.Round(c.MeasuredMaxBoostMHz);
            }
        }

        return new AnonymousFleetSubmission
        {
            CpuModel = SiliconMlEngine.ExtractCpuModelKey(Topology.ProcessorName),
            Generation = Safety.Codename,
            IsX3D = Safety.IsX3D,
            PhysicalCores = Topology.PhysicalCores,
            StablePerCoreCo = coMap,
            MeasuredPerCorePeakMHz = peakMap,
            StableAllCoreMHz = ActiveManualFreqMHz,
            StableVoltageV = ActiveManualVoltageV,
            WheaCount = RecentWheaCount,
            BenchmarkSc = 0,
            BenchmarkMc = 0,
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            TimestampUtc = DateTime.UtcNow
        };
    }

    public string BuildFullReport()
    {
        string activePlan = PowerPlans.FirstOrDefault(p => p.IsActive)?.Name ?? "N/D";
        return ReportService.GenerateFullDiagnosticReport(
            Topology, SelectedProfile, Cores, WheaEvents, Array.Empty<BenchmarkResult>(), activePlan, ProTelemetry);
    }

    public bool TryLaunchRyzenMaster()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AMD", "RyzenMaster", "bin", "AMD Ryzen Master.exe");
        if (!File.Exists(path)) return false;
        try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); return true; }
        catch { return false; }
    }

    public TuningProfile SaveAutoTunerCoAsNewProfile()
    {
        string profileName = ProfileService.GetNextAutoTunerProfileName(Profiles, "Auto-Tuner Profile");

        // Never silently throttle BIOS PBO limits down below what BIOS already allows!
        int safePpt = ActivePpt;
        int safeTdc = ActiveTdc;
        int safeEdc = ActiveEdc;
        if (_smuBridge.LiveSmuWriteReady)
        {
            var biosLive = _smuBridge.ReadBiosSmuSync();
            if (biosLive.IsLiveData)
            {
                if (biosLive.FusedPptW.HasValue && biosLive.FusedPptW.Value > safePpt)
                    safePpt = Safety.ClampPpt(biosLive.FusedPptW.Value);
                if (biosLive.FusedTdcA.HasValue && biosLive.FusedTdcA.Value > safeTdc)
                    safeTdc = Safety.ClampTdc(biosLive.FusedTdcA.Value);
                if (biosLive.FusedEdcA.HasValue && biosLive.FusedEdcA.Value > safeEdc)
                    safeEdc = Safety.ClampEdc(biosLive.FusedEdcA.Value);
            }
        }

        var newProfile = new TuningProfile
        {
            Name = profileName,
            Description = $"Generato automaticamente dall'Auto-Tuner CO Anti-Stretch ({DateTime.Now:dd/MM/yyyy HH:mm}) su {Topology.ProcessorName}",
            UpdatedAtUtc = DateTime.UtcNow,
            Mode = OperatingMode.Pbo2CurveOptimizer,
            PptWatts = safePpt,
            TdcAmps = safeTdc,
            EdcAmps = safeEdc,
            MaxBoostOverrideMHz = ActiveBoostOverride,
            PboScalar = ActivePboScalar,
            ThermalThrottleLimitC = ActiveThermalLimit,
            ManualAllCoreFreqMHz = ActiveManualFreqMHz,
            ManualVoltageV = ActiveManualVoltageV
        };

        foreach (var core in Cores)
        {
            int targetCo = core.DiagnosticState != CoreDiagnosticState.Untested
                ? Safety.ClampCo(core.RecommendedCoOffset)
                : Safety.ClampCo(core.CurveOptimizerOffset);
            core.CurveOptimizerOffset = targetCo;
            newProfile.PerCoreCoOffsets[core.CoreIndex] = targetCo;
        }

        _profileService.SaveProfile(newProfile);
        Profiles.Add(newProfile);
        SelectedProfile = newProfile;
        UpsertAutoTunerRowInProfilesTable(newProfile);
        RefreshAutoTunerProfileCards();

        if (_smuBridge.LiveSmuWriteReady)
        {
            var smuRes = ApplyActiveModeToSmu();
            AppendLog($"[Auto-Tuner] '{profileName}' applicato live su SMU: {smuRes.Message}");
        }

        return newProfile;
    }

    private void InitializeProfilesTable()
    {
        ProfilesTable.Clear();
        var rows = _profileService.LoadProfilesTable(Topology.PhysicalCores, Safety);
        foreach (var row in rows)
        {
            AttachProfileRowEvents(row);
            ProfilesTable.Add(row);
        }

        // Ensure any saved Auto-Tuner Profile files also appear in the Profiles Table
        foreach (var p in Profiles.Where(p => p.Name.StartsWith("Auto-Tuner Profile", StringComparison.OrdinalIgnoreCase)))
        {
            if (!ProfilesTable.Any(r => r.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                var row = BuildRowFromTuningProfile(p);
                AttachProfileRowEvents(row);
                int insertIdx = Math.Max(0, ProfilesTable.Count - 3);
                ProfilesTable.Insert(insertIdx, row);
            }
        }

        SyncActiveRowHighlight();
        SelectedProfileRow = ProfilesTable.FirstOrDefault(r => r.IsActive) ?? ProfilesTable.FirstOrDefault();
    }

    private void AttachProfileRowEvents(ProfileTableRow row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (_suppressProfilesTableSave) return;
            if (e.PropertyName is nameof(ProfileTableRow.Enabled) or nameof(ProfileTableRow.VidMv)
                or nameof(ProfileTableRow.TargetFreqMHz) or nameof(ProfileTableRow.Dynamic)
                or nameof(ProfileTableRow.ThermalLimitC))
            {
                _profileService.SaveProfilesTable(ProfilesTable);
            }
        };
    }

    private ProfileTableRow BuildRowFromTuningProfile(TuningProfile p)
    {
        int targetMHz = p.PerCoreMaxFreqMHz.Count > 0
            ? (int)Math.Round(p.PerCoreMaxFreqMHz.Values.Average())
            : (p.ManualAllCoreFreqMHz > 0 ? p.ManualAllCoreFreqMHz : Safety.DefaultAllCoreFreqMHz);
        int vidMv = (int)Math.Round(Safety.ClampVoltage(p.ManualVoltageV > 0.5 ? p.ManualVoltageV : Safety.DefaultAllCoreVoltageV) * 1000.0);

        return new ProfileTableRow
        {
            Name = p.Name,
            Enabled = true,
            VidMv = vidMv,
            TargetFreqMHz = targetMHz,
            Dynamic = p.Mode != OperatingMode.ManualAllCoreOc,
            ThermalLimitC = Math.Clamp(p.ThermalThrottleLimitC, 60, Safety.HardMaxThermalC),
            PptWatts = p.PptWatts,
            TdcAmps = p.TdcAmps,
            EdcAmps = p.EdcAmps,
            PboScalar = p.PboScalar,
            IsManualOcRow = p.Mode == OperatingMode.ManualAllCoreOc,
            PerCoreCo = new Dictionary<int, int>(p.PerCoreCoOffsets),
            UpdatedAtUtc = p.UpdatedAtUtc
        };
    }

    private void UpsertAutoTunerRowInProfilesTable(TuningProfile profile)
    {
        var existing = ProfilesTable.FirstOrDefault(r => r.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase));
        var row = BuildRowFromTuningProfile(profile);
        if (existing != null)
        {
            int idx = ProfilesTable.IndexOf(existing);
            AttachProfileRowEvents(row);
            ProfilesTable[idx] = row;
        }
        else
        {
            AttachProfileRowEvents(row);
            int insertIdx = ProfilesTable.ToList().FindIndex(r => r.Name.StartsWith("CUSTOM", StringComparison.OrdinalIgnoreCase));
            if (insertIdx < 0) insertIdx = ProfilesTable.Count;
            ProfilesTable.Insert(insertIdx, row);
        }

        foreach (var r in ProfilesTable) r.IsActive = ReferenceEquals(r, row);
        SelectedProfileRow = row;

        // Propagate certified per-core CO curve cleanly to ALL PBO2/Gaming workload tiers
        foreach (string tierName in new[] { "1T-4T", "5T-8T", "9T-16T", "ALL (GAME)", "ALL (AVX2)" })
        {
            var tierRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals(tierName, StringComparison.OrdinalIgnoreCase));
            if (tierRow != null)
            {
                tierRow.PerCoreCo = new Dictionary<int, int>(profile.PerCoreCoOffsets);
                tierRow.UpdatedAtUtc = DateTime.UtcNow;
            }
        }

        _profileService.SaveProfilesTable(ProfilesTable);
    }

    /// <summary>
    /// Resets the Profiles Table to clean hardware-calibrated defaults for the detected Ryzen CPU.
    /// </summary>
    public void ResetProfilesTableToDefaults()
    {
        var defaults = ProfileService.CreateDefaultProfilesTable(Topology.PhysicalCores, Safety);
        ProfilesTable.Clear();
        foreach (var row in defaults)
        {
            AttachProfileRowEvents(row);
            ProfilesTable.Add(row);
        }
        _profileService.SaveProfilesTable(ProfilesTable);
        SelectedProfileRow = ProfilesTable.FirstOrDefault();
        LastSmuActionBanner = $"↺ Profiles Table ripristinata ai valori sicuri calibrati per {Safety.Codename}.";
        AppendLog($"[Profiles Table] {LastSmuActionBanner}");
    }

    /// <summary>
    /// Automatically softens Profiles Table &amp; active profile after a silent hard-reboot or CPU WHEA crash
    /// to break infinite crash loops across ALL Ryzen generations!
    /// </summary>
    public string HealProfilesTableAfterCrash(
        bool isManualFreqCrash,
        int crashedFreqMHz,
        bool isIdleCoCrash,
        int? specificWheaCoreIndex = null)
    {
        var actions = new List<string>();
        bool tableChanged = false;
        int maxVidMv = (int)Math.Round(Safety.HardMaxVoltageV * 1000.0);
        _suppressProfilesTableSave = true;
        try
        {
            if (isManualFreqCrash && crashedFreqMHz > Safety.MinManualFreqMHz)
        {
            // P0-06: NEVER increase voltage automatically after a crash — ONLY reduce unstable frequency ceiling!
            int safeCeilingMHz = Safety.ClampFrequencyMHz(crashedFreqMHz - 50);
            foreach (var row in ProfilesTable)
            {
                if (row.TargetFreqMHz > safeCeilingMHz)
                {
                    row.TargetFreqMHz = safeCeilingMHz;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                    tableChanged = true;
                }
            }
            if (SelectedProfile != null && SelectedProfile.ManualAllCoreFreqMHz > safeCeilingMHz)
            {
                SelectedProfile.ManualAllCoreFreqMHz = safeCeilingMHz;
                SaveCurrentProfile();
                RaiseProfilePropertyChanges();
            }
            actions.Add($"Tetto frequenze Profiles Table abbassato a ≤ {safeCeilingMHz} MHz (tensione invariata per sicurezza)");
        }

        if (isIdleCoCrash || specificWheaCoreIndex.HasValue)
        {
            var tierNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1T-4T", "5T-8T", "9T-16T", "ALL (GAME)", "ALL (AVX2)"
            };

            if (specificWheaCoreIndex.HasValue)
            {
                int cIdx = specificWheaCoreIndex.Value;
                var core = Cores.FirstOrDefault(c => c.CoreIndex == cIdx);
                if (core != null)
                {
                    int healedCo = core.CurveOptimizerOffset;
                    foreach (var row in ProfilesTable)
                    {
                        if (!row.IsManualOcRow && row.PerCoreCo.TryGetValue(cIdx, out int curCo) && curCo < healedCo)
                        {
                            row.PerCoreCo[cIdx] = healedCo;
                            row.UpdatedAtUtc = DateTime.UtcNow;
                            tableChanged = true;
                        }
                    }
                    actions.Add($"Core {cIdx} CO aggiornato a {healedCo:+#;-#;0} in tutta la Profiles Table");
                }
            }
            else
            {
                // Idle C-State crash: relax all negative CO values by +5 across active profile & table tiers
                bool relaxedAnyCore = false;
                foreach (var core in Cores)
                {
                    if (core.CurveOptimizerOffset < 0)
                    {
                        int relaxed = Math.Min(0, core.CurveOptimizerOffset + 5);
                        core.CurveOptimizerOffset = relaxed;
                        core.RecommendedCoOffset = relaxed;
                        relaxedAnyCore = true;
                    }
                }
                if (relaxedAnyCore && SelectedProfile != null)
                {
                    SaveCurrentProfile();
                }

                foreach (var row in ProfilesTable)
                {
                    if (row.IsManualOcRow) continue;
                    if (!tierNames.Contains(row.Name) && !ProfileService.IsAutoTunerProfileName(row.Name)) continue;
                    bool rowDirty = false;
                    foreach (int k in row.PerCoreCo.Keys.ToList())
                    {
                        if (row.PerCoreCo[k] < 0)
                        {
                            row.PerCoreCo[k] = Math.Min(0, row.PerCoreCo[k] + 5);
                            rowDirty = true;
                        }
                    }
                    if (rowDirty)
                    {
                        row.UpdatedAtUtc = DateTime.UtcNow;
                        tableChanged = true;
                    }
                }
                if (relaxedAnyCore || tableChanged)
                {
                    actions.Add("CO negativi alleggeriti di +5 su profilo attivo e Profiles Table (anti-loop crash in idle)");
                }
            }
        }
        }
        finally
        {
            _suppressProfilesTableSave = false;
        }

        if (tableChanged)
        {
            _profileService.SaveProfilesTable(ProfilesTable);
            // Force DataGrid cell refresh for CoAvgDisplay / TargetFreqMHz
            var snapshot = ProfilesTable.ToList();
            ProfilesTable.Clear();
            foreach (var r in snapshot) ProfilesTable.Add(r);
        }

        return actions.Count > 0 ? string.Join(" • ", actions) : string.Empty;
    }

    private void UpdateProfilesTableFromAllCoreOc(AllCoreOcResult res)
    {
        int vidMv = (int)Math.Round(Safety.ClampVoltage(res.RecommendedVoltageV) * 1000.0);
        int maxVidMv = (int)Math.Round(Safety.HardMaxVoltageV * 1000.0);
        _suppressProfilesTableSave = true;
        try
        {

        var manualRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("MANUAL OC", StringComparison.OrdinalIgnoreCase));
        if (manualRow != null)
        {
            manualRow.Enabled = Safety.SupportsManualAllCoreOc;
            manualRow.Dynamic = false;
            manualRow.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz);
            manualRow.VidMv = vidMv;
            manualRow.UpdatedAtUtc = DateTime.UtcNow;
        }

        var avxRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (AVX2)", StringComparison.OrdinalIgnoreCase));
        if (avxRow != null)
        {
            avxRow.Enabled = true;
            avxRow.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz - 50);
            avxRow.VidMv = Math.Max(950, vidMv - 15);
            avxRow.UpdatedAtUtc = DateTime.UtcNow;
        }

        var midMultiRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("9T-16T", StringComparison.OrdinalIgnoreCase));
        if (midMultiRow != null)
        {
            midMultiRow.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz);
            midMultiRow.VidMv = vidMv;
            midMultiRow.UpdatedAtUtc = DateTime.UtcNow;
        }

        // CRITICAL FIX: overwrite (NEVER Math.Max against stale poisoned 4950 MHz rows!)
        var row5T = ProfilesTable.FirstOrDefault(r => r.Name.Equals("5T-8T", StringComparison.OrdinalIgnoreCase));
        if (row5T != null)
        {
            row5T.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 50);
            row5T.VidMv = Math.Min(maxVidMv, vidMv + 25);
            row5T.UpdatedAtUtc = DateTime.UtcNow;
        }

        var row1T = ProfilesTable.FirstOrDefault(r => r.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase));
        if (row1T != null)
        {
            row1T.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 100);
            row1T.VidMv = Math.Min(maxVidMv, vidMv + 40);
            row1T.UpdatedAtUtc = DateTime.UtcNow;
        }

        var allGameRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase));
        if (allGameRow != null)
        {
            allGameRow.TargetFreqMHz = Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 25);
            allGameRow.VidMv = vidMv;
            allGameRow.UpdatedAtUtc = DateTime.UtcNow;
        }
        }
        finally
        {
            _suppressProfilesTableSave = false;
        }

        _profileService.SaveProfilesTable(ProfilesTable);
        AppendLog($"[Profiles Table] Ricalibrati TUTTI i tier da All-Core OC: MANUAL {res.RecommendedFreqMHz} MHz, ALL (GAME) {Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 25)} MHz, 5T-8T {Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 50)} MHz, 1T-4T {Safety.ClampFrequencyMHz(res.RecommendedFreqMHz + 100)} MHz.");
    }

    private void UpdateProfilesTableFromGamingOc(PerCoreOcResult res)
    {
        int peak1T = res.MeasuredPeakMHzPerCore.Count > 0 ? res.MeasuredPeakMHzPerCore.Values.Max() : Safety.DefaultAllCoreFreqMHz;
        int allGameMHz = res.MeasuredAllGameMHz > 500 ? res.MeasuredAllGameMHz : peak1T;
        int top1T = Safety.ClampFrequencyMHz(Math.Max(peak1T, allGameMHz + 50));
        int gamingVidMv = (int)Math.Round(Safety.ClampVoltage(res.ValidatedGamingVoltageV > 0.5 ? res.ValidatedGamingVoltageV : Safety.DefaultAllCoreVoltageV) * 1000.0);
        var gp = res.GeneratedGamingProfile;
        _suppressProfilesTableSave = true;
        try
        {

        var allGameRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase));
        if (allGameRow != null)
        {
            allGameRow.Enabled = true;
            allGameRow.Dynamic = !res.UsedActiveFreqOverclock;
            allGameRow.TargetFreqMHz = allGameMHz;
            allGameRow.VidMv = gamingVidMv;
            allGameRow.PptWatts = gp.PptWatts;
            allGameRow.TdcAmps = gp.TdcAmps;
            allGameRow.EdcAmps = gp.EdcAmps;
            allGameRow.ThermalLimitC = gp.ThermalThrottleLimitC;
            allGameRow.PerCoreCo = new Dictionary<int, int>(res.OptimalCoPerCore);
            allGameRow.UpdatedAtUtc = DateTime.UtcNow;
            foreach (var r in ProfilesTable) r.IsActive = ReferenceEquals(r, allGameRow);
            SelectedProfileRow = allGameRow;
        }

        var row1T = ProfilesTable.FirstOrDefault(r => r.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase));
        if (row1T != null)
        {
            row1T.TargetFreqMHz = top1T;
            row1T.VidMv = Math.Min(1325, gamingVidMv + 35);
            row1T.PerCoreCo = new Dictionary<int, int>(res.OptimalCoPerCore);
            row1T.UpdatedAtUtc = DateTime.UtcNow;
        }

        var row5T = ProfilesTable.FirstOrDefault(r => r.Name.Equals("5T-8T", StringComparison.OrdinalIgnoreCase));
        if (row5T != null)
        {
            row5T.TargetFreqMHz = Safety.ClampFrequencyMHz(((top1T + allGameMHz) / 50) * 25);
            row5T.VidMv = gamingVidMv;
            row5T.PerCoreCo = new Dictionary<int, int>(res.OptimalCoPerCore);
            row5T.UpdatedAtUtc = DateTime.UtcNow;
        }

        var row9T = ProfilesTable.FirstOrDefault(r => r.Name.Equals("9T-16T", StringComparison.OrdinalIgnoreCase));
        if (row9T != null)
        {
            row9T.TargetFreqMHz = Safety.ClampFrequencyMHz(allGameMHz - 50);
            row9T.VidMv = Math.Max(950, gamingVidMv - 15);
            row9T.PerCoreCo = new Dictionary<int, int>(res.OptimalCoPerCore);
            row9T.UpdatedAtUtc = DateTime.UtcNow;
        }
        }
        finally
        {
            _suppressProfilesTableSave = false;
        }

        _profileService.SaveProfilesTable(ProfilesTable);
        AppendLog($"[Profiles Table] Aggiornati ALL (GAME) ({allGameMHz} MHz), 1T-4T ({top1T} MHz), 5T-8T e 9T-16T.");
    }

    private void SyncActiveRowHighlight()
    {
        if (SelectedProfile == null) return;
        foreach (var r in ProfilesTable)
        {
            r.IsActive = r.Name.Equals(SelectedProfile.Name, StringComparison.OrdinalIgnoreCase) ||
                         (r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase) &&
                          SelectedProfile.Name.Equals("Gaming OC Auto", StringComparison.OrdinalIgnoreCase));
        }
    }

    public SmuApplyResult ActivateProfileTableRow(ProfileTableRow row)
    {
        // P0-04 Guard: Refuse direct table activation while an exclusive tuner, EmergencyReset or ShuttingDown is active
        if (_hwCoordinator.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown || _hwCoordinator.IsBusy)
        {
            string blocked = $"Attivazione riga '{row.Name}' bloccata: {_hwCoordinator.CurrentState} ({_hwCoordinator.ActiveOperationName}) in corso.";
            LastSmuActionBanner = blocked;
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Cancelled, Message = blocked };
        }

        var effectiveScope = row.ResolveEffectiveScope();
        if (row.IsManualOcRow && !Safety.SupportsManualAllCoreOc)
        {
            LastSmuActionBanner = Safety.X3DProtectionNote;
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Status = HardwareApplyStatus.Unsupported, Message = Safety.X3DProtectionNote };
        }

        // P0-01: Validate core IDs in row.PerCoreCo before any SMU write!
        if (row.PerCoreCo != null && row.PerCoreCo.Keys.Any(k => k < 0 || k >= Math.Max(1, Topology.PhysicalCores)))
        {
            string badCoreMsg = $"Riga '{row.Name}' rifiutata: contiene ID core fuori range (0..{Math.Max(0, Topology.PhysicalCores - 1)}).";
            LastSmuActionBanner = badCoreMsg;
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Failed, Message = badCoreMsg };
        }

        int safePpt = Safety.ClampPpt(row.PptWatts);
        int safeTdc = Safety.ClampTdc(row.TdcAmps);
        int safeEdc = Safety.ClampEdc(row.EdcAmps);
        int safeScalar = Math.Clamp(row.PboScalar, 1, 10);
        int safeThm = Math.Clamp(row.ThermalLimitC, 60, Safety.HardMaxThermalC);
        int safeFreq = Safety.ClampFrequencyMHz(row.TargetFreqMHz);
        double safeVolt = Math.Round(Safety.ClampVoltage(row.VidMv / 1000.0), 3);
        var effectiveCo = (row.PerCoreCo != null && row.PerCoreCo.Count > 0)
            ? new Dictionary<int, int>(row.PerCoreCo)
            : (SelectedProfile?.PerCoreCoOffsets != null
                ? new Dictionary<int, int>(SelectedProfile.PerCoreCoOffsets)
                : Cores.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset));

        // P0-01 CRITICAL GUARD: A SingleCoreOnly / PerCore / DynamicPbo row (including static 1T-4T!)
        // MUST NEVER be promoted to OperatingMode.ManualAllCoreOc or send global ApplySafeAllCoreOc!
        bool allowGlobalManualOc = row.PermitsGlobalAllCoreOc &&
                                   (row.IsManualOcRow || !row.Dynamic) &&
                                   Safety.SupportsManualAllCoreOc;

        SmuApplyResult res;
        if (allowGlobalManualOc)
        {
            res = _smuBridge.ApplySafeAllCoreOc(safeFreq, safeVolt, effectiveScope);
        }
        else
        {
            // Safe PBO2 + Per-Core CO (+ optional FMax on non-X3D if 1T-4T), NEVER global all-core static OC!
            int fmax = (Safety.SupportsPboBoostOverride && effectiveScope is ProfileRowScope.SingleCoreOnly or ProfileRowScope.PerCore &&
                        safeFreq >= Safety.MinManualFreqMHz)
                ? safeFreq
                : 0;
            var pbo = _smuBridge.ApplyPboLimits(safePpt, safeTdc, safeEdc, safeThm, safeScalar, targetFmaxMHz: fmax);
            var co = _smuBridge.ApplyPerCoreCurveOptimizer(effectiveCo);
            var status = CombineSmuStatuses(pbo, co);
            bool ok = pbo.Success && co.Success && !pbo.SimulatedOnly && !co.SimulatedOnly;
            res = new SmuApplyResult
            {
                Success = ok,
                SimulatedOnly = pbo.SimulatedOnly || co.SimulatedOnly,
                Status = status,
                ParameterOutcomes = pbo.ParameterOutcomes.Concat(co.ParameterOutcomes).ToArray(),
                Message = $"[{status}] {pbo.Message} | {co.Message}"
            };
        }

        // P0-01: Postpone persisting profile & active row state until hardware apply succeeds (or is explicitly simulated)!
        if (res.Success || res.SimulatedOnly)
        {
            row.Enabled = true;
            foreach (var r in ProfilesTable) r.IsActive = ReferenceEquals(r, row);
            SelectedProfileRow = row;

            var profile = Profiles.FirstOrDefault(p => p.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase));
            if (profile == null)
            {
                profile = new TuningProfile { Name = row.Name, Description = $"Profilo tabella '{row.Name}' ({Safety.Codename})" };
                Profiles.Add(profile);
            }

            profile.Mode = allowGlobalManualOc ? OperatingMode.ManualAllCoreOc : OperatingMode.Pbo2CurveOptimizer;
            profile.PptWatts = safePpt;
            profile.TdcAmps = safeTdc;
            profile.EdcAmps = safeEdc;
            profile.PboScalar = safeScalar;
            profile.ThermalThrottleLimitC = safeThm;
            if (allowGlobalManualOc)
            {
                profile.ManualAllCoreFreqMHz = safeFreq;
                profile.ManualVoltageV = safeVolt;
            }
            if (row.PerCoreCo != null && row.PerCoreCo.Count > 0)
            {
                profile.PerCoreCoOffsets = new Dictionary<int, int>(row.PerCoreCo);
            }

            _suppressActiveModeAutoApply = true;
            try
            {
                SelectedProfile = profile;
            }
            finally
            {
                _suppressActiveModeAutoApply = false;
            }
            _profileService.SaveProfile(profile);
            _profileService.SaveProfilesTable(ProfilesTable);
            RefreshAutoTunerProfileCards();
        }

        LastSmuActionBanner = $"Profilo '{row.Name}' [{res.Status}] — {res.Message}";
        AppendLog($"[Profiles Table] '{row.Name}' (scope={effectiveScope}): {res.Message}");
        return res;
    }

    /// <summary>
    /// P1-22 (T15): Applies a Profiles Table row as a transient App-Aware per-game hardware override
    /// WITHOUT mutating SelectedProfile or overwriting user's saved desktop profile on disk!
    /// Still strictly enforces P0-01 ProfileRowScope &amp; Coordinator exclusivity.
    /// </summary>
    public SmuApplyResult ApplyProfileTableRowAsSessionOverride(ProfileTableRow row)
    {
        if (_hwCoordinator.CurrentState is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown || _hwCoordinator.IsBusy)
        {
            return new SmuApplyResult { Success = false, Status = HardwareApplyStatus.Cancelled, Message = $"Override sessione '{row.Name}' bloccato ({_hwCoordinator.CurrentState})." };
        }

        var effectiveScope = row.ResolveEffectiveScope();
        if (row.IsManualOcRow && !Safety.SupportsManualAllCoreOc)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Status = HardwareApplyStatus.Unsupported, Message = Safety.X3DProtectionNote };
        }

        int safePpt = Safety.ClampPpt(row.PptWatts);
        int safeTdc = Safety.ClampTdc(row.TdcAmps);
        int safeEdc = Safety.ClampEdc(row.EdcAmps);
        int safeScalar = Math.Clamp(row.PboScalar, 1, 10);
        int safeThm = Math.Clamp(row.ThermalLimitC, 60, Safety.HardMaxThermalC);
        int safeFreq = Safety.ClampFrequencyMHz(row.TargetFreqMHz);
        double safeVolt = Math.Round(Safety.ClampVoltage(row.VidMv / 1000.0), 3);
        var effectiveCo = (row.PerCoreCo != null && row.PerCoreCo.Count > 0)
            ? new Dictionary<int, int>(row.PerCoreCo)
            : (SelectedProfile?.PerCoreCoOffsets != null
                ? new Dictionary<int, int>(SelectedProfile.PerCoreCoOffsets)
                : Cores.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset));

        bool allowGlobalManualOc = row.PermitsGlobalAllCoreOc &&
                                   (row.IsManualOcRow || !row.Dynamic) &&
                                   Safety.SupportsManualAllCoreOc;

        SmuApplyResult res;
        if (allowGlobalManualOc)
        {
            res = _smuBridge.ApplySafeAllCoreOc(safeFreq, safeVolt, effectiveScope);
        }
        else
        {
            int fmax = (Safety.SupportsPboBoostOverride && effectiveScope is ProfileRowScope.SingleCoreOnly or ProfileRowScope.PerCore &&
                        safeFreq >= Safety.MinManualFreqMHz)
                ? safeFreq
                : 0;
            var pbo = _smuBridge.ApplyPboLimits(safePpt, safeTdc, safeEdc, safeThm, safeScalar, targetFmaxMHz: fmax);
            var co = _smuBridge.ApplyPerCoreCurveOptimizer(effectiveCo);
            var status = CombineSmuStatuses(pbo, co);
            bool ok = pbo.Success && co.Success && !pbo.SimulatedOnly && !co.SimulatedOnly;
            res = new SmuApplyResult
            {
                Success = ok,
                SimulatedOnly = pbo.SimulatedOnly || co.SimulatedOnly,
                Status = status,
                ParameterOutcomes = pbo.ParameterOutcomes.Concat(co.ParameterOutcomes).ToArray(),
                Message = $"[Session Override '{row.Name}'] {pbo.Message} | {co.Message}"
            };
        }

        foreach (var r in ProfilesTable) r.IsActive = ReferenceEquals(r, row);
        LastSmuActionBanner = res.Message;
        AppendLog($"[App-Aware Session Override] '{row.Name}' (scope={effectiveScope}, desktop profile untouched): {res.Message}");
        return res;
    }

    public void SaveCurrentCoreCoIntoSelectedRow()
    {
        var row = SelectedProfileRow ?? ProfilesTable.FirstOrDefault(r => r.IsActive);
        if (row != null)
        {
            var map = new Dictionary<int, int>();
            foreach (var c in Cores) map[c.CoreIndex] = c.CurveOptimizerOffset;
            row.PerCoreCo = map;
            row.PptWatts = ActivePpt;
            row.TdcAmps = ActiveTdc;
            row.EdcAmps = ActiveEdc;
            row.ThermalLimitC = ActiveThermalLimit;
            row.UpdatedAtUtc = DateTime.UtcNow;
        }
        SaveCurrentProfile();
        _profileService.SaveProfilesTable(ProfilesTable);
        LastSmuActionBanner = row != null
            ? $"Tabella profili e valori CO salvati in '{row.Name}' (cartella condivisa tra versioni)."
            : "Tabella profili salvata nella cartella condivisa.";
        AppendLog($"[Profiles Table] {LastSmuActionBanner}");
    }

    public SmuApplyResult ActivateAutoTunerProfile(TuningProfile profile)
    {
        SelectedProfile = profile;
        SaveCurrentProfile();
        RefreshAutoTunerProfileCards();

        var res = ApplyActiveModeToSmu();
        LastSmuActionBanner = $"Profilo '{profile.Name}' attivato — {res.Message}";
        AppendLog($"[Control Center] Attivato profilo '{profile.Name}': {res.Message}");
        return res;
    }

    public bool DeleteProfileTableRow(ProfileTableRow? row)
    {
        if (row == null || !ProfilesTable.Contains(row))
            return false;

        if (ProfilesTable.Count <= 1)
        {
            LastSmuActionBanner = "Impossibile eliminare l'ultima riga rimasta nella Profiles Table (usa '↺ Reset' per ripristinare i default).";
            AppendLog($"[Profiles Table] {LastSmuActionBanner}");
            return false;
        }

        string name = row.Name;
        int removedIdx = ProfilesTable.IndexOf(row);
        bool wasActive = row.IsActive;
        bool wasSelected = ReferenceEquals(SelectedProfileRow, row);

        ProfilesTable.Remove(row);
        _profileService.SaveProfilesTable(ProfilesTable);

        if (wasSelected || SelectedProfileRow == null)
        {
            SelectedProfileRow = ProfilesTable[Math.Clamp(removedIdx, 0, ProfilesTable.Count - 1)];
        }

        // Remove any matching TuningProfile on disk too so deleted Auto-Tuner / table profiles never reappear on restart
        var matchingProfile = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (matchingProfile != null && Profiles.Count > 1)
        {
            bool wasSelectedProfile = ReferenceEquals(SelectedProfile, matchingProfile);
            _profileService.DeleteProfile(matchingProfile.Name);
            Profiles.Remove(matchingProfile);
            if (wasSelectedProfile)
            {
                SelectedProfile = Profiles.FirstOrDefault();
            }
            RefreshAutoTunerProfileCards();
        }

        if (wasActive)
        {
            SyncActiveRowHighlight();
        }

        LastSmuActionBanner = $"Profilo '{name}' eliminato dalla Profiles Table.";
        AppendLog($"[Profiles Table] {LastSmuActionBanner}");
        return true;
    }

    public void DeleteAutoTunerProfile(TuningProfile profile)
    {
        if (Profiles.Count <= 1) return;
        string name = profile.Name;
        bool wasSelected = ReferenceEquals(SelectedProfile, profile);
        _profileService.DeleteProfile(name);
        Profiles.Remove(profile);
        RemoveMatchingRowFromProfilesTable(name);
        if (wasSelected)
        {
            SelectedProfile = Profiles.FirstOrDefault();
        }
        RefreshAutoTunerProfileCards();
        AppendLog($"Eliminato profilo '{name}'.");
    }

    private void RemoveMatchingRowFromProfilesTable(string profileName)
    {
        if (ProfilesTable.Count <= 1) return;
        var row = ProfilesTable.FirstOrDefault(r => r.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;
        int idx = ProfilesTable.IndexOf(row);
        bool wasSelected = ReferenceEquals(SelectedProfileRow, row);
        ProfilesTable.Remove(row);
        _profileService.SaveProfilesTable(ProfilesTable);
        if (wasSelected)
        {
            SelectedProfileRow = ProfilesTable[Math.Clamp(idx, 0, ProfilesTable.Count - 1)];
        }
    }

    public void RefreshAutoTunerProfileCards()
    {
        AutoTunerProfiles.Clear();
        var autoList = Profiles
            .Where(p => ProfileService.IsAutoTunerProfileName(p.Name))
            .OrderByDescending(p => p.UpdatedAtUtc)
            .ToList();

        foreach (var p in autoList)
        {
            string coSummary = p.PerCoreCoOffsets.Count > 0
                ? string.Join("   ", p.PerCoreCoOffsets.OrderBy(k => k.Key).Select(k => $"C{k.Key}: {k.Value:+#;-#;0}"))
                : "CO Stock (0)";

            string modeLabel = p.Mode switch
            {
                OperatingMode.Pbo2CurveOptimizer => "PBO2 + CO",
                OperatingMode.HybridOcDynamic => "Hybrid OC",
                OperatingMode.ManualAllCoreOc => $"All-Core {p.ManualAllCoreFreqMHz} MHz",
                _ => "Stock / Eco"
            };

            string meta = $"{modeLabel}  •  PPT {p.PptWatts}W / TDC {p.TdcAmps}A / EDC {p.EdcAmps}A  •  Salvato {p.UpdatedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}";
            bool isActive = SelectedProfile != null &&
                            string.Equals(SelectedProfile.Name, p.Name, StringComparison.OrdinalIgnoreCase);

            AutoTunerProfiles.Add(new AutoTunerProfileCardItem
            {
                Profile = p,
                Name = p.Name,
                CoSummary = coSummary,
                MetaSummary = meta,
                IsActive = isActive
            });
        }

        OnPropertyChanged(nameof(HasAutoTunerProfiles));
        OnPropertyChanged(nameof(HasNoAutoTunerProfiles));
    }

    public void ApplyRecommendedCoToProfile()
    {
        if (SelectedProfile == null || !ProfileService.IsAutoTunerProfileName(SelectedProfile.Name))
        {
            var created = SaveAutoTunerCoAsNewProfile();
            AppendLog($"Valori Curve Optimizer salvati nel nuovo profilo dedicato '{created.Name}'.");
            return;
        }

        foreach (var core in Cores)
        {
            if (core.DiagnosticState != CoreDiagnosticState.Untested)
            {
                core.CurveOptimizerOffset = Safety.ClampCo(core.RecommendedCoOffset);
                SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
            }
        }
        SaveCurrentProfile();
        RefreshAutoTunerProfileCards();
        AppendLog($"Valori Curve Optimizer consigliati applicati al profilo '{SelectedProfile.Name}'.");
    }

    public void ApplyBulkCoOffset()
    {
        if (SelectedProfile == null) return;
        int safeVal = Safety.ClampCo(BulkCoValue);
        _isApplyingProfile = true;
        try
        {
            foreach (var core in Cores)
            {
                core.CurveOptimizerOffset = safeVal;
                core.RecommendedCoOffset = safeVal;
                SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = safeVal;
            }
        }
        finally
        {
            _isApplyingProfile = false;
        }
        SaveCurrentProfile();
        SyncActiveRowCoFromCores();
        AppendLog($"Impostato e salvato CO = {safeVal} su tutti i {Cores.Count} core.");
    }

    public void SaveCurrentProfile()
    {
        if (SelectedProfile == null) return;
        foreach (var core in Cores)
        {
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
        }
        _profileService.SaveProfile(SelectedProfile);
        _appSettings.LastActiveProfileName = SelectedProfile.Name;
        _settingsService.Save(_appSettings);
        RefreshBiosGuidePreview();
        RefreshAutoTunerProfileCards();
    }

    public void CreateNewProfile()
    {
        string name = string.IsNullOrWhiteSpace(NewProfileName)
            ? $"Profilo {DateTime.Now:HHmmss}"
            : NewProfileName.Trim();

        var profile = new TuningProfile
        {
            Name = name,
            Description = $"Profilo creato per {Safety.Codename}",
            Mode = ActiveMode,
            PptWatts = ActivePpt,
            TdcAmps = ActiveTdc,
            EdcAmps = ActiveEdc,
            MaxBoostOverrideMHz = ActiveBoostOverride,
            PboScalar = ActivePboScalar,
            ThermalThrottleLimitC = ActiveThermalLimit,
            ManualAllCoreFreqMHz = ActiveManualFreqMHz,
            ManualVoltageV = ActiveManualVoltageV
        };

        foreach (var core in Cores) profile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;

        _profileService.SaveProfile(profile);
        Profiles.Add(profile);
        SelectedProfile = profile;
        AppendLog($"Creato nuovo profilo '{name}'.");
    }

    public void DeleteSelectedProfile()
    {
        if (SelectedProfile == null || Profiles.Count <= 1) return;
        string name = SelectedProfile.Name;
        _profileService.DeleteProfile(name);
        Profiles.Remove(SelectedProfile);
        RemoveMatchingRowFromProfilesTable(name);
        SelectedProfile = Profiles.FirstOrDefault();
        RefreshAutoTunerProfileCards();
    }

    public bool ExportSelectedProfileToFile(string filePath)
    {
        if (SelectedProfile == null) return false;
        foreach (var core in Cores)
        {
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
        }
        _profileService.ExportProfileToFile(SelectedProfile, filePath);
        AppendLog($"Profilo '{SelectedProfile.Name}' esportato in: {filePath}");
        return true;
    }

    public TuningProfile ImportProfileFromFile(string filePath)
    {
        var imported = _profileService.ImportProfileFromFile(filePath, Topology.PhysicalCores, Safety);
        var existing = Profiles.FirstOrDefault(p => p.Name.Equals(imported.Name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            int idx = Profiles.IndexOf(existing);
            Profiles[idx] = imported;
        }
        else
        {
            Profiles.Add(imported);
        }

        SelectedProfile = imported;
        AppendLog($"Profilo '{imported.Name}' importato e validato nei limiti sicuri {Safety.Codename}.");
        return imported;
    }

    public void RefreshBiosGuidePreview()
    {
        if (SelectedProfile == null) { BiosGuidePreview = string.Empty; return; }
        BiosGuidePreview = _profileService.GenerateBiosGuide(SelectedProfile, Topology);
    }

    private HybridOcConfig BuildHybridConfig() => new()
    {
        Enabled = HybridOcEnabled,
        P2EnterLoadPercent = HybridP2EnterLoad,
        P1ReturnLoadPercent = HybridP1ReturnLoad,
        HysteresisSeconds = HybridHysteresisSec,
        P2AllCoreFreqMHz = ActiveManualFreqMHz,
        P2TargetVoltageV = ActiveManualVoltageV,
        ThermalAbortC = HybridThermalAbortC,
        RevertOnWhea = HybridRevertOnWhea
    };

    private ProfileTableRow? GetSingleCoreTierRow() =>
        ProfilesTable.FirstOrDefault(r => r.Name.Equals("1T-4T", StringComparison.OrdinalIgnoreCase) && r.Enabled);

    private void OnHybridOcStateChanged(object? sender, HybridOcTransitionEventArgs e)
    {
        var scRow = GetSingleCoreTierRow();
        string tierLabel = !string.IsNullOrWhiteSpace(e.ActiveTierName)
            ? e.ActiveTierName
            : (e.NewState == HybridOcState.ProfileP2HeavyAllCore ? "ALL (AVX2)" : "1T-4T");

        HybridOcStateBadge = e.NewState switch
        {
            HybridOcState.ProfileP1GamingPbo => e.TargetFreqMHz > 0
                ? $"ATTIVO • {tierLabel} ({e.TargetFreqMHz} MHz {(e.IsManualTier ? $"@ {e.TargetVidMv / 1000.0:F3}V" : "PBO2+CO")})"
                : (scRow != null ? $"ATTIVO • 1T-4T ({scRow.TargetFreqMHz} MHz PBO2+CO)" : "ATTIVO • 1T-4T (PBO2 + CO)"),
            HybridOcState.ProfileP2HeavyAllCore => e.TargetFreqMHz > 0
                ? $"ATTIVO • {tierLabel} ({e.TargetFreqMHz} MHz @ {e.TargetVidMv / 1000.0:F3}V)"
                : $"ATTIVO • {tierLabel} ({ActiveManualFreqMHz} MHz)",
            HybridOcState.SafetyReverted => e.ResetVerified
                ? "SAFETY REVERT (Stock verificato)"
                : "⚠ STATO SCONOSCIUTO (Reset non verificato)",
            _ => "Inattivo"
        };

        // Live-highlight exact active tier row in Profiles Table (1T-4T / 5T-8T / 9T-16T / ALL (GAME) / ALL (AVX2) / MANUAL OC)
        if (e.NewState is HybridOcState.ProfileP1GamingPbo or HybridOcState.ProfileP2HeavyAllCore)
        {
            if (ProfilesTable.Any(r => r.Name.Equals(tierLabel, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var r in ProfilesTable)
                {
                    r.IsActive = r.Name.Equals(tierLabel, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        else if (e.NewState == HybridOcState.Inactive)
        {
            SyncActiveRowHighlight();
        }

        if (e.NewState == HybridOcState.SafetyReverted)
        {
            _hybridOcEnabled = false;
            OnPropertyChanged(nameof(HybridOcEnabled));
        }

        LastSmuActionBanner = e.Reason;
        AppendLog($"[Hybrid OC] {e.Reason}");
    }

    private void ApplySelectedProfileToCoreView()
    {
        if (SelectedProfile == null) return;
        _isApplyingProfile = true;
        try
        {
            foreach (var core in Cores)
            {
                int offset = SelectedProfile.PerCoreCoOffsets.TryGetValue(core.CoreIndex, out int val) ? val : 0;
                core.CurveOptimizerOffset = Safety.ClampCo(offset);
                if (SelectedProfile.PerCoreMaxFreqMHz.TryGetValue(core.CoreIndex, out int peak) && peak > 500)
                {
                    core.MeasuredMaxBoostMHz = peak;
                }
                if (core.DiagnosticState == CoreDiagnosticState.Untested)
                {
                    core.RecommendedCoOffset = core.CurveOptimizerOffset;
                }
            }
        }
        finally
        {
            _isApplyingProfile = false;
        }
    }

    private void SyncActiveRowCoFromCores()
    {
        var activeRow = ProfilesTable.FirstOrDefault(r => r.IsActive);
        if (activeRow == null) return;
        var map = new Dictionary<int, int>();
        foreach (var c in Cores) map[c.CoreIndex] = c.CurveOptimizerOffset;
        activeRow.PerCoreCo = map;
        activeRow.UpdatedAtUtc = DateTime.UtcNow;
        _profileService.SaveProfilesTable(ProfilesTable);
    }

    private void OnCorePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isApplyingProfile || IsDiagnosticRunning || IsPerCoreGamingOcRunning) return;
        if (e.PropertyName == nameof(CoreTelemetry.CurveOptimizerOffset) && sender is CoreTelemetry core && SelectedProfile != null)
        {
            SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = core.CurveOptimizerOffset;
            SelectedProfile.InvalidateCertification();
            _profileService.SaveProfile(SelectedProfile);
            SyncActiveRowCoFromCores();
            RefreshBiosGuidePreview();
        }
    }

    private void OnDiagnosticProgressChanged(object? sender, DiagnosticProgressEventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var core = Cores.FirstOrDefault(c => c.CoreIndex == e.CurrentCoreIndex);
            if (core != null && core.DiagnosticState != CoreDiagnosticState.Testing)
            {
                core.DiagnosticState = CoreDiagnosticState.Testing;
                core.StatusNote = UseExternalStressTool ? "Testing (Tool Esterno)" : $"Test a CO {core.CurveOptimizerDisplay}";
            }

            double overall = ((e.CompletedCores + (e.CoreProgressPercent / 100.0)) / Math.Max(1, e.TotalCores)) * 100.0;
            DiagnosticProgress = Math.Clamp(overall, 0, 100);
            DiagnosticStatus = e.StatusText;
        });
    }

    private async Task HandleCoreTestCompletedAsync(CoreTestResult result)
    {
        // P1-06 FIX: Execute IPC throughput measurement OFF the WPF UI Dispatcher on a cancellable worker thread
        // BEFORE dispatching lightweight UI state updates, and verify OperationEpoch before mutating UI!
        long capturedEpoch = _hwCoordinator.CurrentEpoch;
        var diagCt = _diagnosticCts?.Token ?? CancellationToken.None;
        var targetCore = Cores.FirstOrDefault(c => c.CoreIndex == result.PhysicalCoreIndex);
        int capturedTestedCo = targetCore?.CurveOptimizerOffset ?? 0;
        double preMeasuredIpcOps = 0;

        if (result.Passed && IpcClockStretchGuardEnabled && targetCore != null && targetCore.LogicalIndices.Count > 0)
        {
            if (!_perCoreIpcDetectors.TryGetValue(targetCore.CoreIndex, out var det))
            {
                det = new ClockStretchingIpcDetector();
                _perCoreIpcDetectors[targetCore.CoreIndex] = det;
            }
            preMeasuredIpcOps = await det.MeasureCoreIpcThroughputAsync(targetCore.LogicalIndices[0], 240, diagCt);
        }

        if (diagCt.IsCancellationRequested || !_hwCoordinator.IsEpochCurrent(capturedEpoch))
            return;

        int? nextCoToApply = null;
        int coreIdxToApply = result.PhysicalCoreIndex;

        void UpdateUiAndState()
        {
            if (!_hwCoordinator.IsEpochCurrent(capturedEpoch)) return;
            var core = Cores.FirstOrDefault(c => c.CoreIndex == result.PhysicalCoreIndex);
            if (core == null) return;

            if (!_coSearchStates.TryGetValue(core.CoreIndex, out var searchState))
            {
                searchState = new CoreCoSearchState();
                _coSearchStates[core.CoreIndex] = searchState;
            }

            int testedCo = capturedTestedCo;
            bool isFinalPass = result.PassNumber >= Math.Max(1, result.TotalPasses);
            bool isGoldCore = core.CppcRank is 1 or 2;

            var decision = CurveOptimizerAdvisor.EvaluateStep(
                testedCo,
                result,
                searchState,
                Safety,
                coarseStep: CoStepForward,
                fineBackoffOnWhea: CoStepBack,
                isFinalPass: isFinalPass,
                isCppcGoldCore: isGoldCore);

            if (!decision.ClockStretchingDetected && result.Passed && preMeasuredIpcOps > 0)
            {
                if (EvaluatePreMeasuredIpcStretchOnCore(core, testedCo, preMeasuredIpcOps, ref decision))
                {
                    searchState.HitClockStretching = true;
                    searchState.HasConverged = true;
                }
            }

            core.RecommendedCoOffset = decision.RecommendedFinalOffset;
            core.HasConverged = decision.Converged;
            core.QualityBadge = decision.QualityBadge;

            if (AutoApplyCoBetweenPasses)
            {
                // v5.2.2 ANTI-"-30" FIX: On final pass or convergence, apply RecommendedFinalOffset (VERIFIED!), never an untested probe!
                int targetToApply = (isFinalPass || decision.Converged)
                    ? decision.RecommendedFinalOffset
                    : decision.NextTestOffset;
                core.CurveOptimizerOffset = targetToApply;
                if (SelectedProfile != null)
                {
                    // Explicitly sync into SelectedProfile even while IsDiagnosticRunning == true!
                    SelectedProfile.PerCoreCoOffsets[core.CoreIndex] = targetToApply;
                }
                nextCoToApply = targetToApply;
            }

            if (result.Passed)
            {
                core.DiagnosticState = decision.Converged
                    ? CoreDiagnosticState.StableConverged
                    : CoreDiagnosticState.ProbingDeeper;
                core.StatusNote = decision.Explanation;
            }
            else if (result.DetectedWheaEvents.Count > 0)
            {
                core.DiagnosticState = CoreDiagnosticState.WheaDetected;
                core.WheaCount += result.DetectedWheaEvents.Count;
                core.StatusNote = decision.Explanation;
            }
            else
            {
                core.DiagnosticState = CoreDiagnosticState.Unstable;
                core.StatusNote = decision.Explanation;
            }

            // Online ML training: observe the ACTUAL testedCo (never the untested NextTestOffset!)
            _mlEngine.ObserveCoreTest(
                Topology,
                core.CoreIndex,
                testedCo: testedCo,
                freqMHz: (int)Math.Round(core.CurrentClockMHz > 500 ? core.CurrentClockMHz : Safety.DefaultAllCoreFreqMHz),
                voltV: ActiveManualVoltageV,
                passed: result.Passed,
                hadWhea: result.DetectedWheaEvents.Count > 0);
            RefreshAiPredictions();
        }

        if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
        {
            await Application.Current.Dispatcher.InvokeAsync(UpdateUiAndState);
        }
        else
        {
            UpdateUiAndState();
        }

        // Apply the single core's new CO offset to SMU synchronously on worker thread BEFORE starting the next core/pass!
        if (nextCoToApply.HasValue && _smuBridge.LiveSmuWriteReady)
        {
            int newVal = nextCoToApply.Value;
            await Task.Run(() => _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [coreIdxToApply] = newVal }));
        }
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (Application.Current?.Dispatcher.CheckAccess() ?? true)
        {
            LogEntries.Insert(0, line);
            while (LogEntries.Count > 300) LogEntries.RemoveAt(LogEntries.Count - 1);
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                LogEntries.Insert(0, line);
                while (LogEntries.Count > 300) LogEntries.RemoveAt(LogEntries.Count - 1);
            });
        }
    }

    private void RaiseProfilePropertyChanges()
    {
        OnPropertyChanged(nameof(ActiveMode));
        OnPropertyChanged(nameof(IsModeStockEco));
        OnPropertyChanged(nameof(IsModePbo2Co));
        OnPropertyChanged(nameof(IsModeHybridOc));
        OnPropertyChanged(nameof(IsModeManualOc));
        OnPropertyChanged(nameof(IsManualModeInfoVisible));
        OnPropertyChanged(nameof(ActivePpt));
        OnPropertyChanged(nameof(ActiveTdc));
        OnPropertyChanged(nameof(ActiveEdc));
        OnPropertyChanged(nameof(ActiveBoostOverride));
        OnPropertyChanged(nameof(ActivePboScalar));
        OnPropertyChanged(nameof(ActiveThermalLimit));
        OnPropertyChanged(nameof(ActiveManualFreqMHz));
        OnPropertyChanged(nameof(ActiveManualVoltageV));
        OnPropertyChanged(nameof(HybridP2DisplayTitle));
        OnPropertyChanged(nameof(HybridP2DisplaySub));
        OnPropertyChanged(nameof(VoltageSafetyLabel));
        OnPropertyChanged(nameof(VoltageSafetyColorHex));
        OnPropertyChanged(nameof(VoltageSafetyBgHex));
        OnPropertyChanged(nameof(CurveShaperMin));
        OnPropertyChanged(nameof(CurveShaperMed));
        OnPropertyChanged(nameof(CurveShaperHigh));
        OnPropertyChanged(nameof(CurveShaperMax));
        RefreshPendingHardwareDiffs();
    }

    public void Dispose()
    {
        _hwCoordinator.StateChanged -= OnCoordinatorStateChanged;
        _telemetryTimer.Stop();
        // P0-04: Cancel all registered operations and wait for active hardware writers & tasks BEFORE disposing bridges!
        _hwCoordinator.BeginShutdown(drainTimeoutMs: 2000);
        _diagnosticCts?.Cancel();
        _diagnosticCts?.Dispose();
        _allCoreTuneCts?.Cancel();
        _allCoreTuneCts?.Dispose();
        _perCoreOcCts?.Cancel();
        _perCoreOcCts?.Dispose();
        _singleCoreOcCts?.Cancel();
        _singleCoreOcCts?.Dispose();
        DisposePureSuiteServices();
        DisposeEnthusiastLab();
        DisposeDramAndRadeonLabs();
        _telemetryService.Dispose();
        _smuBridge.Dispose();
        MarkWatchdogCleanExit();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
