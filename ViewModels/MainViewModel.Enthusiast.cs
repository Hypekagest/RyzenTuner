using System.Collections.ObjectModel;
using System.IO;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// Enthusiast Lab (v5.0.0) extension for MainViewModel:
/// - Mandatory Safety Disclaimer Gate
/// - Live BIOS/SMU Sync Reader (#1)
/// - Real CPPC Preferred Core Ranking + CCD0/CCD1 Hotspot Temps (#2)
/// - Asymmetric Per-CCD & Per-Core OC (#3)
/// - Zen 5 Curve Shaper 15-Point Live Matrix (#4)
/// - DCFR Light-Load / Idle C-State Transient Tester (#5)
/// - IPC Clock-Stretching Threshold Auto-Stop Guard (#6)
/// - App-Aware Auto Profile Switcher + Dual-CCD X3D Smart Parking (#7)
/// - ZenTimings-style RAM & Infinity Fabric Bottleneck Analyzer (#8)
/// - Stock vs Tuned Interactive V/F Curve + Clock Stretch Red-Zone (#9)
/// - Auto-Calibrazione VRM / LLC Advisor 10s Test (#10)
/// - Click-Through Gaming Micro-HUD Overlay (#11)
/// - Silicon Lottery Certificate PNG Exporter (#12)
/// - iGPU Curve Optimizer & Boost Tuner (#13)
/// </summary>
public sealed partial class MainViewModel
{
    private readonly Dictionary<int, ClockStretchingIpcDetector> _perCoreIpcDetectors = new();
    private double _autoTunerStockAllCoreOps;
    private readonly VrmLlcAdvisorService _vrmLlcAdvisor = new();
    private readonly FrametimeMonitorService _frametimeMonitor = new();
    private System.Windows.Threading.DispatcherTimer? _hudFpsTimer;
    private string _lastHudFpsText = "Idle (No 3D)";
    private string _lastHudFpsHex = "#8B95A5";
    private CpuCapabilityProfile _capabilities = new();
    private AppAwareProfileService? _appAwareService;
    private CancellationTokenSource? _vrmLlcCts;
    private int _enthusiastTickCounter;
    private int _cppcRefreshInFlight;
    private LiveHardwareSensors? _lastSensorsForEnthusiast;
    private string _x3dHealthSummary = "Analisi X3D Core Parking pronta.";
    private string _backupStatusText = "Esporta/importa in 1 click tutti i profili CPU, Profiles Table, DRAM/GPU AI e Impostazioni HUD (.zip).";

    // Disclaimer gate state
    private bool _disclaimerCheckboxChecked;

    // #1 Live BIOS / SMU Sync
    private BiosSmuSyncSnapshot _biosSync = new() { Summary = "Clicca 'Leggi BIOS/SMU Live' per confrontare i registri attuali della CPU." };

    // #2 CCD Hotspot temps
    private string _ccdHotspotDisplay = "CCD0: N/D";

    // #3 Asymmetric Per-CCD & Per-Core OC
    private int _asymmetricCcd0FreqMHz;
    private int _asymmetricCcd1FreqMHz;
    private double _asymmetricCcdVoltageV = 1.200;
    private int _singleCoreOcTargetIndex;
    private int _singleCoreOcFreqMHz;

    // #4 Zen 5 Curve Shaper 15-point Matrix
    public ObservableCollection<CurveShaperBandRow> CurveShaperBands { get; } = new();

    // #6 IPC Clock Stretching Guard status
    private string _ipcStretchGuardStatus = "Attivo: misura IPC reale a ogni step CO e ferma l'undervolt prima del Clock Stretching.";

    // #7 App-Aware Switcher state
    private string _appAwareStatusText = "Disattivo (rileva giochi/app e cambia profilo SMU automaticamente).";
    private string _customAppProcessInput = string.Empty;
    private string _customAppProfileChoice = "ALL (GAME)";
    public ObservableCollection<AppProfileRule> AppAwareRules { get; } = new();
    public IReadOnlyList<string> AppProfileChoices { get; } = new[] { "ALL (GAME)", "1T-4T", "5T-8T", "ALL (AVX2)", "CUSTOM #1" };

    // #8 RAM & IMC Timings Snapshot
    private MemoryTimingsSnapshot _memoryTimings = new();

    // #9 V/F Curve Points
    private List<VfCurvePoint> _vfCurvePoints = new();
    public event EventHandler<IReadOnlyList<VfCurvePoint>>? VfCurveUpdated;

    // #10 VRM / LLC Advisor state
    private bool _isVrmLlcRunning;
    private string _vrmLlcStatus = "Pronto: esegue un test controllato di 10s (Idle → Carico) per misurare il Vdroop reale e consigliare il livello LLC ideale nel BIOS.";
    private VrmLlcAdviceResult _vrmLlcResult = new()
    {
        CurrentLlcGrade = "Non calibrato",
        RecommendedBiosLlc = "Avvia Test 10s",
        ExpectedGainSummary = "Premi 'Avvia Auto-Calibrazione LLC (10s)' per analizzare i VRM della tua scheda madre."
    };

    // #11 Gaming Micro-HUD Overlay & Global Hotkeys events
    public event EventHandler<bool>? GamingOverlayToggled;
    public event EventHandler<HudTelemetrySnapshot>? GamingOverlayTelemetryUpdated;
    public event EventHandler<(string Text, string Hex)>? GamingOverlayFpsUpdated;
    public event EventHandler<HudOverlaySettings>? HudSettingsUpdated;
    public event EventHandler<bool>? GlobalHotkeysChanged;

    // #12 Silicon Certificate status
    private string _certificateStatusText = "Esporta una card PNG 1200×675 firmata Hypekagest con Silicon Score, mappa CO, impedenza VRM e hash SHA-256.";

    // #13 iGPU Curve Optimizer & Boost Tuner (conservative defaults: CO-only unless frequency explicitly set)
    private int _igpuCoMargin = -10;
    private int _igpuBoostFreqMHz = 0;
    private double _igpuVoltageV = 1.120;
    private string _igpuStatusText = "Per APU Ryzen 8000G / iGPU Radeon su Ryzen 7000/9000 (limiti conservativi: CO -30..0, max 2900 MHz @ 1.18V; 0 MHz = solo CO).";

    public bool IsEnthusiastView => ActiveNavIndex == 8;
    public bool IsGuideView => ActiveNavIndex == 9;
    public bool IsHudSettingsView => ActiveNavIndex == 12;

    public HudOverlaySettings HudSettings => _appSettings.HudSettings ??= new HudOverlaySettings();
    public IReadOnlyList<HudPosition> AvailableHudPositions { get; } = Enum.GetValues<HudPosition>();

    public HudPosition HudPositionSetting { get => HudSettings.Position; set { HudSettings.Position = value; SaveAndNotifyHudSettings(); } }
    public bool HudVerticalLayout { get => HudSettings.IsVerticalLayout; set { HudSettings.IsVerticalLayout = value; SaveAndNotifyHudSettings(); } }
    public int HudOpacityPercent { get => HudSettings.OpacityPercent; set { HudSettings.OpacityPercent = Math.Clamp(value, 40, 95); SaveAndNotifyHudSettings(); } }
    public int HudFontSize { get => HudSettings.FontSize; set { HudSettings.FontSize = Math.Clamp(value, 10, 15); SaveAndNotifyHudSettings(); } }
    public bool HudShowProfile { get => HudSettings.ShowProfile; set { HudSettings.ShowProfile = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowCpuClock { get => HudSettings.ShowCpuClock; set { HudSettings.ShowCpuClock = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowCpuLoad { get => HudSettings.ShowCpuLoad; set { HudSettings.ShowCpuLoad = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowCpuTemp { get => HudSettings.ShowCpuTemp; set { HudSettings.ShowCpuTemp = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowVdroop { get => HudSettings.ShowVdroop; set { HudSettings.ShowVdroop = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowCpuPower { get => HudSettings.ShowCpuPower; set { HudSettings.ShowCpuPower = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowLimiter { get => HudSettings.ShowLimiter; set { HudSettings.ShowLimiter = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowGpuClockVram { get => HudSettings.ShowGpuClockVram; set { HudSettings.ShowGpuClockVram = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowGpuTemp { get => HudSettings.ShowGpuTemp; set { HudSettings.ShowGpuTemp = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowGpuPowerFan { get => HudSettings.ShowGpuPowerFan; set { HudSettings.ShowGpuPowerFan = value; SaveAndNotifyHudSettings(); } }
    public bool HudShowFrametime { get => HudSettings.ShowFrametime; set { HudSettings.ShowFrametime = value; SaveAndNotifyHudSettings(); SyncHudFpsTimerState(); } }

    public bool MinimizeToTray
    {
        get => _appSettings.MinimizeToTray;
        set { if (_appSettings.MinimizeToTray != value) { _appSettings.MinimizeToTray = value; _settingsService.Save(_appSettings); OnPropertyChanged(); } }
    }

    public bool GlobalHotkeysEnabled
    {
        get => _appSettings.GlobalHotkeysEnabled;
        set
        {
            if (_appSettings.GlobalHotkeysEnabled != value)
            {
                _appSettings.GlobalHotkeysEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                GlobalHotkeysChanged?.Invoke(this, value);
            }
        }
    }

    public bool SyncGpuProfileWithGame
    {
        get => _appSettings.SyncGpuProfileWithGame;
        set { if (_appSettings.SyncGpuProfileWithGame != value) { _appSettings.SyncGpuProfileWithGame = value; _settingsService.Save(_appSettings); OnPropertyChanged(); } }
    }

    public string X3dHealthSummary { get => _x3dHealthSummary; private set { _x3dHealthSummary = value; OnPropertyChanged(); } }
    public string BackupStatusText { get => _backupStatusText; private set { _backupStatusText = value; OnPropertyChanged(); } }

    private void SaveAndNotifyHudSettings([System.Runtime.CompilerServices.CallerMemberName] string? propName = null)
    {
        _settingsService.Save(_appSettings);
        OnPropertyChanged(propName);
        HudSettingsUpdated?.Invoke(this, HudSettings);
    }

    public void ApplyHudPreset(string presetName)
    {
        var s = HudSettings;
        if (presetName == "RadeonVertical")
        {
            s.Position = HudPosition.TopRight;
            s.IsVerticalLayout = true;
            s.OpacityPercent = 84;
            s.FontSize = 11;
            s.ShowProfile = true; s.ShowCpuClock = true; s.ShowCpuLoad = true; s.ShowCpuTemp = true;
            s.ShowVdroop = true; s.ShowCpuPower = true; s.ShowLimiter = true;
            s.ShowGpuClockVram = true; s.ShowGpuTemp = true; s.ShowGpuPowerFan = true;
        }
        else if (presetName == "Minimal")
        {
            s.Position = HudPosition.TopLeft;
            s.IsVerticalLayout = false;
            s.OpacityPercent = 80;
            s.FontSize = 11;
            s.ShowProfile = false; s.ShowCpuClock = true; s.ShowCpuLoad = false; s.ShowCpuTemp = true;
            s.ShowVdroop = false; s.ShowCpuPower = false; s.ShowLimiter = false;
            s.ShowGpuClockVram = true; s.ShowGpuTemp = true; s.ShowGpuPowerFan = false;
        }
        else
        {
            s.Position = HudPosition.TopCenter;
            s.IsVerticalLayout = false;
            s.OpacityPercent = 86;
            s.FontSize = 11;
            s.ShowProfile = true; s.ShowCpuClock = true; s.ShowCpuLoad = true; s.ShowCpuTemp = true;
            s.ShowVdroop = true; s.ShowCpuPower = true; s.ShowLimiter = true;
            s.ShowGpuClockVram = true; s.ShowGpuTemp = true; s.ShowGpuPowerFan = true;
        }
        _settingsService.Save(_appSettings);
        foreach (string p in new[] { nameof(HudPositionSetting), nameof(HudVerticalLayout), nameof(HudOpacityPercent), nameof(HudFontSize), nameof(HudShowProfile), nameof(HudShowCpuClock), nameof(HudShowCpuLoad), nameof(HudShowCpuTemp), nameof(HudShowVdroop), nameof(HudShowCpuPower), nameof(HudShowLimiter), nameof(HudShowGpuClockVram), nameof(HudShowGpuTemp), nameof(HudShowGpuPowerFan), nameof(HudShowFrametime) })
            OnPropertyChanged(p);
        HudSettingsUpdated?.Invoke(this, HudSettings);
    }

    public CpuCapabilityProfile Capabilities
    {
        get => _capabilities;
        private set
        {
            _capabilities = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDualCcd));
            OnPropertyChanged(nameof(IsDualCcdX3d));
            OnPropertyChanged(nameof(ShowCurveShaperCard));
            OnPropertyChanged(nameof(ShowManualOcEnthusiastCard));
            OnPropertyChanged(nameof(ShowIgpuTunerCard));
            OnPropertyChanged(nameof(ShowX3dSmartParkingOption));
            OnPropertyChanged(nameof(AsymmetricOcCardTitle));
        }
    }

    public bool ShowCurveShaperCard => _capabilities.SupportsCurveShaper15Pt;
    public bool ShowManualOcEnthusiastCard => _capabilities.SupportsManualOc;
    public bool ShowIgpuTunerCard => _capabilities.HasIntegratedRadeonGpu;
    public bool ShowX3dSmartParkingOption => _capabilities.IsDualCcdX3d;
    public string AsymmetricOcCardTitle => _capabilities.AsymmetricOcCardTitle;

    public bool EnthusiastDisclaimerAccepted
    {
        get => _appSettings.EnthusiastLabDisclaimerAccepted;
        set
        {
            if (_appSettings.EnthusiastLabDisclaimerAccepted != value)
            {
                _appSettings.EnthusiastLabDisclaimerAccepted = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsEnthusiastLocked));
                OnPropertyChanged(nameof(IsEnthusiastUnlocked));
            }
        }
    }

    public bool IsEnthusiastLocked => !EnthusiastDisclaimerAccepted;
    public bool IsEnthusiastUnlocked => EnthusiastDisclaimerAccepted;

    public bool DisclaimerCheckboxChecked
    {
        get => _disclaimerCheckboxChecked;
        set { _disclaimerCheckboxChecked = value; OnPropertyChanged(); }
    }

    public BiosSmuSyncSnapshot BiosSync
    {
        get => _biosSync;
        private set { _biosSync = value; OnPropertyChanged(); }
    }

    public string CcdHotspotDisplay
    {
        get => _ccdHotspotDisplay;
        private set { if (_ccdHotspotDisplay != value) { _ccdHotspotDisplay = value; OnPropertyChanged(); } }
    }

    public bool HasDualCcd => _capabilities.HasDualCcd;
    public bool IsDualCcdX3d => _capabilities.IsDualCcdX3d;

    public int AsymmetricCcd0FreqMHz
    {
        get => _asymmetricCcd0FreqMHz;
        set { _asymmetricCcd0FreqMHz = Safety.ClampFrequencyMHz(value); OnPropertyChanged(); }
    }

    public int AsymmetricCcd1FreqMHz
    {
        get => _asymmetricCcd1FreqMHz;
        set { _asymmetricCcd1FreqMHz = Safety.ClampFrequencyMHz(value); OnPropertyChanged(); }
    }

    public double AsymmetricCcdVoltageV
    {
        get => _asymmetricCcdVoltageV;
        set { _asymmetricCcdVoltageV = Math.Round(Safety.ClampVoltage(value), 3); OnPropertyChanged(); }
    }

    public int SingleCoreOcTargetIndex
    {
        get => _singleCoreOcTargetIndex;
        set { _singleCoreOcTargetIndex = Math.Clamp(value, 0, Math.Max(0, Topology.PhysicalCores - 1)); OnPropertyChanged(); }
    }

    public int SingleCoreOcFreqMHz
    {
        get => _singleCoreOcFreqMHz;
        set { _singleCoreOcFreqMHz = Safety.ClampFrequencyMHz(value); OnPropertyChanged(); }
    }

    public bool IpcClockStretchGuardEnabled
    {
        get => _appSettings.IpcClockStretchGuardEnabled;
        set
        {
            if (_appSettings.IpcClockStretchGuardEnabled != value)
            {
                _appSettings.IpcClockStretchGuardEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                IpcStretchGuardStatus = value
                    ? "Attivo: misura IPC reale a ogni step CO e ferma l'undervolt prima del Clock Stretching."
                    : "Disattivo: l'Auto-Tuner si basa solo su WHEA e stabilità di calcolo.";
            }
        }
    }

    public string IpcStretchGuardStatus
    {
        get => _ipcStretchGuardStatus;
        private set { _ipcStretchGuardStatus = value; OnPropertyChanged(); }
    }

    public bool AppAwareSwitcherEnabled
    {
        get => _appSettings.AppAwareSwitcherEnabled;
        set
        {
            if (_appSettings.AppAwareSwitcherEnabled != value)
            {
                _appSettings.AppAwareSwitcherEnabled = value;
                _settingsService.Save(_appSettings);
                _appAwareService?.ResetState();
                OnPropertyChanged();
                AppAwareStatusText = value
                    ? "Monitoraggio attivo (ogni 2s): switch automatico tra Silent/Eco, ALL (GAME) e ALL (AVX2)."
                    : "Disattivo (rileva giochi/app e cambia profilo SMU automaticamente).";
                AppendLog($"[Enthusiast Lab] App-Aware Auto Profile Switcher {(value ? "ATTIVATO" : "DISATTIVATO")}.");
            }
        }
    }

    public bool X3dSmartParkingEnabled
    {
        get => _appSettings.X3dSmartParkingEnabled;
        set
        {
            if (_appSettings.X3dSmartParkingEnabled != value)
            {
                _appSettings.X3dSmartParkingEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }

    public string AppAwareStatusText
    {
        get => _appAwareStatusText;
        private set { _appAwareStatusText = value; OnPropertyChanged(); }
    }

    public string CustomAppProcessInput
    {
        get => _customAppProcessInput;
        set { _customAppProcessInput = value; OnPropertyChanged(); }
    }

    public string CustomAppProfileChoice
    {
        get => _customAppProfileChoice;
        set { _customAppProfileChoice = value; OnPropertyChanged(); }
    }

    public MemoryTimingsSnapshot MemoryTimings
    {
        get => _memoryTimings;
        private set { _memoryTimings = value; OnPropertyChanged(); }
    }

    public IReadOnlyList<VfCurvePoint> VfCurvePoints => _vfCurvePoints;

    public bool IsVrmLlcRunning
    {
        get => _isVrmLlcRunning;
        private set { _isVrmLlcRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanStartVrmLlc)); }
    }

    public bool CanStartVrmLlc => !IsVrmLlcRunning && !IsDiagnosticRunning && !IsAllCoreTuning && !IsPerCoreGamingOcRunning;

    public string VrmLlcStatus
    {
        get => _vrmLlcStatus;
        private set { _vrmLlcStatus = value; OnPropertyChanged(); }
    }

    public VrmLlcAdviceResult VrmLlcResult
    {
        get => _vrmLlcResult;
        private set { _vrmLlcResult = value; OnPropertyChanged(); }
    }

    public bool GamingOverlayEnabled
    {
        get => _appSettings.GamingOverlayEnabled;
        set
        {
            if (_appSettings.GamingOverlayEnabled != value)
            {
                _appSettings.GamingOverlayEnabled = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                GamingOverlayToggled?.Invoke(this, value);
                if (!value) _frametimeMonitor.Stop();
                SyncHudFpsTimerState();
                AppendLog($"[Enthusiast Lab] Gaming Micro-HUD Overlay {(value ? "ATTIVATO" : "DISATTIVATO")}.");
            }
        }
    }

    public string CertificateStatusText
    {
        get => _certificateStatusText;
        private set { _certificateStatusText = value; OnPropertyChanged(); }
    }

    public int IgpuCoMargin
    {
        get => _igpuCoMargin;
        set { _igpuCoMargin = Math.Clamp(value, -30, 0); OnPropertyChanged(); }
    }

    public int IgpuBoostFreqMHz
    {
        get => _igpuBoostFreqMHz;
        set { _igpuBoostFreqMHz = value <= 0 ? 0 : Math.Clamp(value, 600, 2900); OnPropertyChanged(); }
    }

    public double IgpuVoltageV
    {
        get => _igpuVoltageV;
        set { _igpuVoltageV = Math.Round(Math.Clamp(value, 0.850, 1.180), 3); OnPropertyChanged(); }
    }

    public string IgpuStatusText
    {
        get => _igpuStatusText;
        private set { _igpuStatusText = value; OnPropertyChanged(); }
    }

    private void InitializeEnthusiastLab()
    {
        bool? igpuLive = _smuBridge.LiveSmuWriteReady ? _smuBridge.ReadIgpuCurveOptimizer().HasValue : null;
        // On non-APU Zen 2/3 desktop chips, ReadIgpuCurveOptimizer returns null -> false
        Capabilities = CpuCapabilityProfile.Evaluate(Topology, igpuLive == true ? true : null);

        _asymmetricCcd0FreqMHz = Safety.DefaultAllCoreFreqMHz;
        _asymmetricCcd1FreqMHz = Math.Max(Safety.MinManualFreqMHz, Safety.DefaultAllCoreFreqMHz - 150);
        _asymmetricCcdVoltageV = Safety.DefaultAllCoreVoltageV;
        _singleCoreOcFreqMHz = Math.Min(Safety.HardMaxManualFreqMHz, Safety.DefaultAllCoreFreqMHz + 100);

        // Initialize Zen 5 15-point Curve Shaper Matrix (5 freq tiers x 3 temp bands)
        CurveShaperBands.Clear();
        CurveShaperBands.Add(new CurveShaperBandRow { FrequencyTierIndex = 0, BandName = "Min Freq (Idle)", BandHint = "Idle / C-State (mantieni 0 o positivo per zero crash)", LowTempMargin = 0, MedTempMargin = 0, HighTempMargin = 0 });
        CurveShaperBands.Add(new CurveShaperBandRow { FrequencyTierIndex = 1, BandName = "Low Freq", BandHint = "Carico leggero / desktop / browser", LowTempMargin = 0, MedTempMargin = -5, HighTempMargin = -5 });
        CurveShaperBands.Add(new CurveShaperBandRow { FrequencyTierIndex = 2, BandName = "Med Freq", BandHint = "All-Core pesante / AVX2 / rendering", LowTempMargin = -10, MedTempMargin = -15, HighTempMargin = -15 });
        CurveShaperBands.Add(new CurveShaperBandRow { FrequencyTierIndex = 3, BandName = "High Freq", BandHint = "Gaming 4T-8T (sweet-spot FPS)", LowTempMargin = -10, MedTempMargin = -15, HighTempMargin = -20 });
        CurveShaperBands.Add(new CurveShaperBandRow { FrequencyTierIndex = 4, BandName = "Max Freq (Boost)", BandHint = "Boost 1T-2T massimo (prudenza per zero WHEA)", LowTempMargin = -5, MedTempMargin = -10, HighTempMargin = -15 });

        _appAwareService = new AppAwareProfileService(Topology, _appSettings.CustomAppRules);
        AppAwareRules.Clear();
        foreach (var r in _appAwareService.Rules) AppAwareRules.Add(r);

        if (_appSettings.AppAwareSwitcherEnabled)
        {
            AppAwareStatusText = "Monitoraggio attivo (ogni 2s): switch automatico tra Silent/Eco, ALL (GAME) e ALL (AVX2).";
        }

        _hudFpsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _hudFpsTimer.Tick += (_, _) => TickFastHudFps();
        SyncHudFpsTimerState();

        // Initial live reads if PawnIO SMU is already connected
        if (_smuBridge.LiveSmuWriteReady)
        {
            RefreshBiosSmuSync();
            RefreshCppcAndCcdHotspots();
            RefreshMemoryTimings();
        }
        else
        {
            MemoryTimings = MemoryTimingsAnalyzer.Analyze(false, Safety.Generation >= RyzenGeneration.Zen4Raphael ? "DDR5" : "DDR4", "-", null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, "-", null, null, null, Safety.Generation);
        }

        RebuildVfCurve();
        AuditX3dHealth();
    }

    public bool UnlockEnthusiastLab()
    {
        if (!DisclaimerCheckboxChecked) return false;
        EnthusiastDisclaimerAccepted = true;
        AppendLog("[Enthusiast Lab] Disclaimer di sicurezza accettato — sezione Enthusiast sbloccata (limiti hardware RyzenSafetyEnvelope sempre attivi).");
        if (_smuBridge.LiveSmuWriteReady)
        {
            RefreshBiosSmuSync();
            RefreshCppcAndCcdHotspots();
            RefreshMemoryTimings();
        }
        RebuildVfCurve();
        return true;
    }

    public void LockEnthusiastLab()
    {
        DisclaimerCheckboxChecked = false;
        EnthusiastDisclaimerAccepted = false;
        if (GamingOverlayEnabled) GamingOverlayEnabled = false;
        if (AppAwareSwitcherEnabled) AppAwareSwitcherEnabled = false;
        AppendLog("[Enthusiast Lab] Sezione Enthusiast ribloccata in sicurezza.");
    }

    public void RefreshBiosSmuSync()
    {
        BiosSync = _smuBridge.ReadBiosSmuSync();
        if (BiosSync.IsLiveData)
        {
            foreach (var c in Cores)
            {
                if (BiosSync.LivePerCoreCo.TryGetValue(c.CoreIndex, out int liveCo))
                {
                    c.LiveBiosCoOffset = liveCo;
                }
            }
            AppendLog($"[BIOS/SMU Sync] {BiosSync.Summary}");
            LastSmuActionBanner = BiosSync.Summary;
        }
    }

    public void ImportLiveBiosCoToCurrentProfile()
    {
        RefreshBiosSmuSync();
        if (!BiosSync.IsLiveData || BiosSync.LivePerCoreCo.Count == 0 || SelectedProfile == null)
        {
            LastSmuActionBanner = "Nessun CO live leggibile dallo SMU (verifica PawnIO attivo).";
            return;
        }

        foreach (var c in Cores)
        {
            if (BiosSync.LivePerCoreCo.TryGetValue(c.CoreIndex, out int liveCo))
            {
                c.CurveOptimizerOffset = Safety.ClampCo(liveCo);
                SelectedProfile.PerCoreCoOffsets[c.CoreIndex] = c.CurveOptimizerOffset;
            }
        }
        SaveCurrentProfile();
        RebuildVfCurve();
        LastSmuActionBanner = "Curve Optimizer live importato dal BIOS/SMU nel profilo attivo!";
        AppendLog("[BIOS/SMU Sync] Offset Curve Optimizer live importati dal BIOS nel profilo corrente.");
    }

    public async Task RefreshCppcAndCcdHotspotsAsync()
    {
        if (Interlocked.CompareExchange(ref _cppcRefreshInFlight, 1, 0) != 0) return;
        try
        {
            var snap = await Task.Run(() => _smuBridge.ReadCppcAndCcdSnapshot());
            if (!snap.IsLiveData) return;
            ApplyCppcCcdSnapshot(snap);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _cppcRefreshInFlight, 0);
        }
    }

    public void RefreshCppcAndCcdHotspots()
    {
        var snap = _smuBridge.ReadCppcAndCcdSnapshot();
        if (!snap.IsLiveData) return;
        ApplyCppcCcdSnapshot(snap);
    }

    private void ApplyCppcCcdSnapshot(CppcCcdTelemetrySnapshot snap)
    {
        // Rank CPPC scores descending (Rank 1 = Gold Star ★, Rank 2 = Silver Star ☆)
        var ranked = snap.PerCoreCppcScore
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .Select((kv, idx) => (Core: kv.Key, Score: kv.Value, Rank: idx + 1))
            .ToDictionary(x => x.Core, x => (x.Score, x.Rank));

        foreach (var c in Cores)
        {
            if (ranked.TryGetValue(c.CoreIndex, out var r))
            {
                c.CppcScore = r.Score;
                c.CppcRank = r.Rank;
            }
            if (snap.PerCoreVidVolts.TryGetValue(c.CoreIndex, out double vid))
            {
                c.PerCoreVidVolts = vid;
            }
            // IMPORTANT: ZenStates-Core GetCoreClockMhz() reads MSR 0xC0010293 (static ACPI P0 base multiplier,
            // e.g. 3500 MHz on Ryzen 5 5600 in PBO2!), NOT the true effective boost clock!
            // Never overwrite c.EffectiveClockMHz with the static P0 base clock (that caused inverted fake Clock Stretching
            // that grew larger the higher the CPU boosted under CO!). Real APERF/MPERF effective clock is sampled in MainViewModel.cs.
        }

        if (snap.Ccd0TempC.HasValue && snap.Ccd1TempC.HasValue)
        {
            CcdHotspotDisplay = $"CCD0: {snap.Ccd0TempC:F1}°C  •  CCD1: {snap.Ccd1TempC:F1}°C";
        }
        else if (snap.Ccd0TempC.HasValue)
        {
            CcdHotspotDisplay = $"CCD0 Hotspot: {snap.Ccd0TempC:F1}°C";
        }
    }

    public void RefreshMemoryTimings()
    {
        MemoryTimings = _smuBridge.ReadMemoryTimingsRaw(_lastSensorsForEnthusiast);
        if (MemoryTimings.IsLiveData)
        {
            AppendLog($"[RAM Analyzer] {MemoryTimings.MemoryType} {MemoryTimings.PrimaryTimingsDisplay} | {MemoryTimings.SyncRatioLabel} | {MemoryTimings.GamingBottleneckGrade}");
            RefreshLiveAnchoredDramPresets(autoSelectSafe: !_hasLoadedLiveDramPresetsOnce);
        }
    }

    public void RebuildVfCurve()
    {
        int avgCo = Cores.Count > 0 ? (int)Math.Round(Cores.Average(c => c.CurveOptimizerOffset)) : 0;
        _vfCurvePoints = VfCurveAnalyzer.BuildCurve(
            Safety,
            avgCoOffset: avgCo,
            targetFreqMHz: ActiveManualFreqMHz,
            measuredVdroopMv: ProTelemetry.CurrentVdroopMv,
            currentClockStretchPct: ProTelemetry.ClockStretchPercent);
        OnPropertyChanged(nameof(VfCurvePoints));
        VfCurveUpdated?.Invoke(this, _vfCurvePoints);
    }

    public void ApplyCurveShaperPreset(string presetName)
    {
        if (CurveShaperBands.Count < 5) return;
        if (presetName == "Stock")
        {
            foreach (var b in CurveShaperBands) { b.LowTempMargin = 0; b.MedTempMargin = 0; b.HighTempMargin = 0; }
            LastSmuActionBanner = "Zen 5 Curve Shaper impostato a Stock (0 su tutti i 15 punti).";
        }
        else if (presetName == "AntiIdle")
        {
            // Eliminate random Zen 5 idle/low-load reboots (+5/+3 on Min/Low) while undervolting Med/High/Max!
            int[,] m = { { +5, +5, 0 }, { +3, 0, -5 }, { -10, -15, -15 }, { -10, -15, -20 }, { -5, -10, -15 } };
            for (int i = 0; i < 5; i++) { CurveShaperBands[i].LowTempMargin = m[i, 0]; CurveShaperBands[i].MedTempMargin = m[i, 1]; CurveShaperBands[i].HighTempMargin = m[i, 2]; }
            LastSmuActionBanner = "Zen 5 Curve Shaper: caricato preset '🛡 Anti-Idle Crash' (+5 Min/Low, -15/-20 High Gaming).";
        }
        else // GamingBoost
        {
            int[,] m = { { 0, 0, 0 }, { 0, -5, -5 }, { -15, -20, -20 }, { -15, -20, -25 }, { -10, -15, -20 } };
            for (int i = 0; i < 5; i++) { CurveShaperBands[i].LowTempMargin = m[i, 0]; CurveShaperBands[i].MedTempMargin = m[i, 1]; CurveShaperBands[i].HighTempMargin = m[i, 2]; }
            LastSmuActionBanner = "Zen 5 Curve Shaper: caricato preset '🎮 Gaming Max Boost' (spinge High/Max Freq per FPS massimi).";
        }
        // Force DataGrid refresh
        var snap = CurveShaperBands.ToList();
        CurveShaperBands.Clear();
        foreach (var b in snap) CurveShaperBands.Add(b);
        AppendLog($"[Zen 5 Curve Shaper] {LastSmuActionBanner}");
    }

    public X3dParkingHealthReport AuditX3dHealth()
    {
        var report = X3dAffinityOptimizerService.AuditHealth(Topology, PowerPlans);
        X3dHealthSummary = report.Summary;
        return report;
    }

    public int PinBackgroundAppsToCcd1Now()
    {
        int moved = X3dAffinityOptimizerService.PinBackgroundAppsToCcd1(Topology);
        string msg = moved > 0
            ? $"✓ X3D Affinity: spostati {moved} processi in background (Discord/OBS/Browser) su CCD1 → CCD0 (3D V-Cache) libero per i giochi!"
            : (Topology.CcdCount >= 2
                ? "Nessuna app background pesante rilevata da spostare su CCD1 in questo momento."
                : "La tua CPU è Single-CCD: tutte le app condividono già l'unico CCD.");
        X3dHealthSummary = msg;
        LastSmuActionBanner = msg;
        AppendLog($"[X3D Optimizer] {msg}");
        return moved;
    }

    public ProfileBackupSummary ExportFullBackupZip(string destinationZipPath)
    {
        SaveCurrentProfile();
        _profileService.SaveProfilesTable(ProfilesTable);
        var res = ProfileBackupService.ExportBackupZip(_profileService.ProfilesDirectory, destinationZipPath);
        BackupStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Backup] {res.Message}");
        return res;
    }

    public ProfileBackupSummary ImportFullBackupZip(string sourceZipPath)
    {
        var res = ProfileBackupService.ImportBackupZip(sourceZipPath, _profileService.ProfilesDirectory);
        BackupStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Backup] {res.Message}");
        if (res.Success)
        {
            // Reload restored _settings.json BEFORE setting SelectedProfile (whose setter persists _appSettings!)
            var restoredSettings = _settingsService.Load();
            _appSettings.LastActiveProfileName = restoredSettings.LastActiveProfileName;
            _appSettings.LastActiveMode = restoredSettings.LastActiveMode;
            _appSettings.AutoApplyOnStartup = restoredSettings.AutoApplyOnStartup;
            _appSettings.StartMinimizedOnStartup = restoredSettings.StartMinimizedOnStartup;
            _appSettings.HybridOcAutoStart = restoredSettings.HybridOcAutoStart;
            _appSettings.CloudFleetOptIn = restoredSettings.CloudFleetOptIn;
            _appSettings.IpcClockStretchGuardEnabled = restoredSettings.IpcClockStretchGuardEnabled;
            _appSettings.AppAwareSwitcherEnabled = restoredSettings.AppAwareSwitcherEnabled;
            _appSettings.X3dSmartParkingEnabled = restoredSettings.X3dSmartParkingEnabled;
            _appSettings.GamingOverlayEnabled = restoredSettings.GamingOverlayEnabled;
            _appSettings.AutoCheckUpdatesOnStartup = restoredSettings.AutoCheckUpdatesOnStartup;
            _appSettings.GameCrashGuardEnabled = restoredSettings.GameCrashGuardEnabled;
            _appSettings.AutoWatchdogTelemetryEnabled = restoredSettings.AutoWatchdogTelemetryEnabled;
            _appSettings.MinimizeToTray = restoredSettings.MinimizeToTray;
            _appSettings.GlobalHotkeysEnabled = restoredSettings.GlobalHotkeysEnabled;
            _appSettings.SyncGpuProfileWithGame = restoredSettings.SyncGpuProfileWithGame;
            _appSettings.Am5McrEnabled = restoredSettings.Am5McrEnabled;
            _appSettings.Am5PdmEnabled = restoredSettings.Am5PdmEnabled;
            _appSettings.HudSettings = restoredSettings.HudSettings ?? new HudOverlaySettings();
            _appSettings.CustomAppRules = restoredSettings.CustomAppRules ?? new List<AppProfileRule>();

            var reloaded = _profileService.LoadAllProfiles(Topology.PhysicalCores, Safety);
            Profiles.Clear();
            foreach (var p in reloaded) Profiles.Add(p);
            SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(_appSettings.LastActiveProfileName, StringComparison.OrdinalIgnoreCase))
                              ?? Profiles.FirstOrDefault();
            InitializeProfilesTable();
            RefreshAutoTunerProfileCards();

            foreach (string prop in new[]
            {
                nameof(MinimizeToTray), nameof(GlobalHotkeysEnabled), nameof(SyncGpuProfileWithGame),
                nameof(AppAwareSwitcherEnabled), nameof(X3dSmartParkingEnabled), nameof(GamingOverlayEnabled),
                nameof(GameCrashGuardEnabled), nameof(AutoWatchdogTelemetryEnabled), nameof(Am5McrEnabled), nameof(Am5PdmEnabled),
                nameof(Am5NitroAdvice), nameof(HudPositionSetting), nameof(HudVerticalLayout), nameof(HudOpacityPercent),
                nameof(HudFontSize), nameof(HudShowProfile), nameof(HudShowCpuClock), nameof(HudShowCpuLoad), nameof(HudShowCpuTemp),
                nameof(HudShowVdroop), nameof(HudShowCpuPower), nameof(HudShowLimiter), nameof(HudShowGpuClockVram),
                nameof(HudShowGpuTemp), nameof(HudShowGpuPowerFan), nameof(HudShowFrametime)
            })
            {
                OnPropertyChanged(prop);
            }
            HudSettingsUpdated?.Invoke(this, HudSettings);
            GlobalHotkeysChanged?.Invoke(this, GlobalHotkeysEnabled);
        }
        return res;
    }

    public SmuApplyResult ApplyCurveShaperLive()
    {
        var res = _smuBridge.ApplyCurveShaperMatrix(CurveShaperBands);
        LastSmuActionBanner = res.Message;
        AppendLog($"[Zen 5 Curve Shaper] {res.Message}");
        return res;
    }

    public void ReadCurveShaperLive()
    {
        var raw = _smuBridge.ReadCurveShaperMargins();
        if (raw == null || raw.Length < 3)
        {
            LastSmuActionBanner = Safety.SupportsCurveShaper
                ? "Lettura Curve Shaper non disponibile (verifica PawnIO e AGESA Ryzen 9000)."
                : $"Curve Shaper 15-punti richiede Ryzen 9000 (Zen 5). CPU rilevata: {Safety.Codename}.";
            return;
        }

        for (int b = 0; b < CurveShaperBands.Count && (b * 3 + 2) < raw.Length; b++)
        {
            CurveShaperBands[b].LowTempMargin = raw[b * 3];
            CurveShaperBands[b].MedTempMargin = raw[b * 3 + 1];
            CurveShaperBands[b].HighTempMargin = raw[b * 3 + 2];
        }
        LastSmuActionBanner = "Matrice Zen 5 Curve Shaper 15-punti letta dallo SMU!";
        AppendLog("[Zen 5 Curve Shaper] Letti 15 punti dallo SMU.");
    }

    public SmuApplyResult ApplyAsymmetricCcdOcLive()
    {
        var r0 = _smuBridge.ApplyAsymmetricCcdOc(0, AsymmetricCcd0FreqMHz, AsymmetricCcdVoltageV);
        string msg = r0.Message;
        bool ok = r0.Success;

        if (Topology.CcdCount >= 2)
        {
            if (r0.Success)
            {
                var r1 = _smuBridge.ApplyAsymmetricCcdOc(1, AsymmetricCcd1FreqMHz, AsymmetricCcdVoltageV);
                msg += $" | {r1.Message}";
                ok = r0.Success && r1.Success;
                if (!ok && _smuBridge.LiveSmuWriteReady)
                {
                    _smuBridge.RevertToSafeStock();
                    msg += " | Rollback sicuro a PBO Stock eseguito per evitare CCD asimmetrico parziale.";
                }
            }
            else
            {
                ok = false;
            }
        }

        LastSmuActionBanner = msg;
        AppendLog($"[OC Asimmetrico CCD] {msg}");
        RebuildVfCurve();
        return new SmuApplyResult { Success = ok, SimulatedOnly = r0.SimulatedOnly, Message = msg };
    }

    public SmuApplyResult ApplySingleCoreOcLive()
    {
        var res = _smuBridge.ApplySingleCoreOc(SingleCoreOcTargetIndex, SingleCoreOcFreqMHz, AsymmetricCcdVoltageV);
        LastSmuActionBanner = res.Message;
        AppendLog($"[OC Per-Core] {res.Message}");
        return res;
    }

    public async Task StartDcfrIdleTransientDiagnosticAsync()
    {
        SelectedWorkload = WorkloadMode.IdleTransientDcfr;
        SecondsPerCore = Math.Clamp(SecondsPerCore, 15, 45);
        DiagnosticPasses = 1;
        AppendLog("[DCFR Light-Load] Avvio test transitori Idle/C-State per-core (rilevamento crash WHEA-18 a basso carico)...");
        await StartDiagnosticAsync(singleCoreOnly: false);
    }

    public async Task StartVrmLlcCalibrationAsync()
    {
        if (!CanStartVrmLlc) return;
        IsVrmLlcRunning = true;
        _vrmLlcCts = new CancellationTokenSource();
        AppendLog("[VRM/LLC Advisor] Avvio calibrazione automatica 10s (Idle → Multi-Core Load)...");

        try
        {
            VrmLlcResult = await _vrmLlcAdvisor.RunCalibrationAsync(
                readSensors: () => _smuBridge.ReadLiveSensors(),
                logicalThreads: Topology.LogicalProcessors,
                onProgress: msg => VrmLlcStatus = msg,
                ct: _vrmLlcCts.Token);

            VrmLlcStatus = VrmLlcResult.Success
                ? $"Calibrazione completata: {VrmLlcResult.CurrentLlcGrade} (Vdroop -{VrmLlcResult.MeasuredVdroopMv:F1} mV)."
                : VrmLlcResult.CurrentLlcGrade;
            LastSmuActionBanner = $"VRM/LLC Advisor: {VrmLlcResult.RecommendedBiosLlc}";
            AppendLog($"[VRM/LLC Advisor] {VrmLlcResult.CurrentLlcGrade} — {VrmLlcResult.RecommendedBiosLlc}");
            RebuildVfCurve();
        }
        catch (OperationCanceledException)
        {
            VrmLlcStatus = "Calibrazione VRM/LLC annullata.";
        }
        finally
        {
            IsVrmLlcRunning = false;
            _vrmLlcCts?.Dispose();
            _vrmLlcCts = null;
        }
    }

    public void AddCustomAppRule()
    {
        string raw = (CustomAppProcessInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^4];

        var rule = new AppProfileRule
        {
            ProcessName = raw,
            DisplayName = raw,
            TargetProfileRowName = CustomAppProfileChoice,
            PinToX3dCcd0 = CustomAppProfileChoice.Contains("GAME", StringComparison.OrdinalIgnoreCase) || CustomAppProfileChoice == "1T-4T",
            Enabled = true
        };

        _appAwareService?.Rules.Insert(0, rule);
        AppAwareRules.Insert(0, rule);
        _appSettings.CustomAppRules.Add(rule);
        _settingsService.Save(_appSettings);
        CustomAppProcessInput = string.Empty;
        AppendLog($"[App-Aware] Aggiunta regola: {rule.ProcessName}.exe → {rule.TargetProfileRowName}.");
    }

    public SmuApplyResult ApplyIgpuTuningLive()
    {
        var res = _smuBridge.ApplySafeIgpuTuning(IgpuCoMargin, IgpuBoostFreqMHz, IgpuVoltageV);
        IgpuStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[iGPU Tuner] {res.Message}");
        return res;
    }

    public string ExportSiliconCertificatePng(string outputPath)
    {
        var goldCore = Cores.OrderBy(c => c.CppcRank > 0 ? c.CppcRank : 999).FirstOrDefault();
        string goldLabel = goldCore != null && goldCore.CppcScore > 0
            ? $"Core #{goldCore.CoreIndex} (CPPC {goldCore.CppcScore})"
            : (goldCore != null ? $"Core #{goldCore.CoreIndex}" : "-");

        var gameRow = ProfilesTable.FirstOrDefault(r => r.Name.Equals("ALL (GAME)", StringComparison.OrdinalIgnoreCase));
        var coMap = Cores.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset);
        int percentile = Math.Clamp(SiliconScore, 5, 99);

        var certData = new SiliconCertificateData
        {
            CpuName = Topology.ProcessorName,
            Architecture = Safety.Codename,
            SiliconScore = SiliconScore,
            SiliconGrade = SiliconTierLabel,
            CppcGoldCoreLabel = goldLabel,
            PerCoreCo = coMap,
            GamingTargetFreqMHz = gameRow?.TargetFreqMHz ?? ActiveManualFreqMHz,
            VrmImpedanceMilliohm = ProTelemetry.VrmImpedanceMilliohm ?? VrmLlcResult.VrmImpedanceMilliohm,
            PeakVdroopMv = Math.Max(ProTelemetry.PeakVdroopMv, VrmLlcResult.MeasuredVdroopMv),
            BenchmarkSingleCore = LatestSingleCoreScore,
            BenchmarkMultiCore = LatestMultiCoreScore,
            FleetPercentile = percentile,
            FleetTotalSamples = Math.Max(1, CloudFleetSamples),
            RamSummary = MemoryTimings.Tcl > 0 ? $"{MemoryTimings.EffectiveMtps:F0} {MemoryTimings.SpeedUnit} CL{MemoryTimings.Tcl}" : MemoryTimings.SyncRatioLabel,
            IssuedAtUtc = DateTime.UtcNow
        };

        string hash = SiliconCertificateService.ExportCertificatePng(certData, outputPath);
        CertificateStatusText = $"Certificato salvato ({Path.GetFileName(outputPath)}) • Digest SHA-256: {hash}";
        LastSmuActionBanner = $"Silicon Lottery Certificate esportato: {outputPath}";
        AppendLog($"[Silicon Certificate] Esportato PNG '{outputPath}' (SHA-256: {hash}).");
        return hash;
    }

    /// <summary>
    /// Called every 1s from SampleTelemetry(): updates Gaming Overlay, polls CPPC/CCD every 3s,
    /// polls App-Aware Process Switcher every 2s, and refreshes V/F Curve when viewing Enthusiast Lab.
    /// </summary>
    private void TickEnthusiastTelemetry(LiveHardwareSensors sensors)
    {
        _lastSensorsForEnthusiast = sensors;
        _enthusiastTickCounter++;

        if (_smuBridge.LiveSmuWriteReady && (_enthusiastTickCounter % 3 == 0))
        {
            _ = RefreshCppcAndCcdHotspotsAsync();
        }

        if (AppAwareSwitcherEnabled && _appAwareService != null && (_enthusiastTickCounter % 2 == 0) &&
            !IsDiagnosticRunning && !IsAllCoreTuning && !IsPerCoreGamingOcRunning)
        {
            var swEvent = _appAwareService.PollOnce(X3dSmartParkingEnabled);
            if (swEvent != null)
            {
                AppAwareStatusText = swEvent.DetailMessage;
                AppendLog(swEvent.DetailMessage);

                if (swEvent.TargetProfileRowName == "SILENT_ECO")
                {
                    ActiveMode = OperatingMode.StockEco;
                    _smuBridge.ApplyPboLimits(Math.Max(65, Safety.DefaultPptW - 20), Math.Max(45, Safety.DefaultTdcA - 15), Math.Max(70, Safety.DefaultEdcA - 20), 75, 1);
                }
                else
                {
                    var row = ProfilesTable.FirstOrDefault(r => r.Name.Equals(swEvent.TargetProfileRowName, StringComparison.OrdinalIgnoreCase));
                    if (row != null)
                    {
                        ActivateProfileTableRow(row);
                    }
                    // Coordinated CPU + GPU Game Auto-Switch (AMD Radeon or NVIDIA GeForce)!
                    if (swEvent.IsGameDetected && SyncGpuProfileWithGame)
                    {
                        if (IsRadeonGpuSupported && _radeonBridge != null)
                        {
                            var gpuRes = _radeonBridge.ApplyProfileLive(RadeonProfile);
                            AppendLog($"[App-Aware GPU Sync] Applicato profilo Radeon per '{swEvent.ActiveAppName}': {gpuRes.Message}");
                        }
                        else if (IsNvidiaGpuSupported && _nvidiaBridge != null)
                        {
                            var nvRes = _nvidiaBridge.ApplyProfileLive(NvidiaProfile);
                            AppendLog($"[App-Aware GPU Sync] Applicato profilo NVIDIA per '{swEvent.ActiveAppName}': {nvRes.Message}");
                        }
                    }
                    if (swEvent.IsGameDetected && X3dSmartParkingEnabled && IsDualCcdX3d)
                    {
                        X3dAffinityOptimizerService.PinBackgroundAppsToCcd1(Topology);
                    }
                }
            }
        }

        if (GamingOverlayEnabled)
        {
            string activeRowName = ProfilesTable.FirstOrDefault(r => r.IsActive)?.Name ?? ActiveProfileDisplay;
            bool hasGpu = HasAnyLiveGpuTelemetry;
            var liveGpu = GetUnifiedLiveGpuTelemetry();
            string gpuTempStr = IsRadeonGpuSupported
                ? $"{liveGpu.EdgeTempC:F0}° / {liveGpu.HotspotTempC:F0}°C"
                : $"{liveGpu.EdgeTempC:F0}°C";
            string gpuFanStr = liveGpu.FanRpm > 0 ? $"{liveGpu.FanRpm} RPM" : $"{liveGpu.FanPercent}%";

            GamingOverlayTelemetryUpdated?.Invoke(this, new HudTelemetrySnapshot
            {
                Profile = activeRowName,
                CpuClock = $"{PeakClockMHz:F0} MHz",
                CpuLoad = $"{AverageLoadPercent:F0}%",
                CpuTemp = LiveTempDisplay,
                Vdroop = ProTelemetry.VdroopDisplay,
                VdroopHex = ProTelemetry.VdroopColorHex,
                CpuPower = LivePowerDisplay,
                Limiter = ProTelemetry.ActiveLimiterLabel,
                LimiterHex = ProTelemetry.ActiveLimiterColorHex,
                HasGpuData = hasGpu,
                GpuClockVram = hasGpu ? $"{liveGpu.CoreClockMHz} / {liveGpu.MemoryClockMHz} MHz" : "N/D",
                GpuTemp = hasGpu ? gpuTempStr : "N/D",
                GpuPowerFan = hasGpu ? $"{liveGpu.BoardPowerWatts:F0}W • {gpuFanStr}" : "N/D",
                FrametimeText = HudSettings.ShowFrametime ? _lastHudFpsText : "-",
                FrametimeHex = _lastHudFpsHex
            });
        }

        if (IsEnthusiastView && (_enthusiastTickCounter % 3 == 0))
        {
            RebuildVfCurve();
        }

        TickFpsAdvisor(sensors);
    }

    /// <summary>
    /// Feature #6 hook inside Auto-Tuner CO (v5.1.31 Performance-First):
    /// Uses a dedicated PER-CORE detector (with Stock CO=0 AVX2 baseline!) to stop deeper
    /// undervolts the instant real AVX2 IPC or Effective Clock drops — rolling back to the exact peak-IPC CO!
    /// </summary>
    private bool CheckIpcClockStretchRegressionOnCore(CoreTelemetry core, int testedCo, ref AdaptiveCoDecision decision)
    {
        if (!IpcClockStretchGuardEnabled || core.LogicalIndices.Count == 0) return false;

        if (!_perCoreIpcDetectors.TryGetValue(core.CoreIndex, out var det))
        {
            det = new ClockStretchingIpcDetector();
            _perCoreIpcDetectors[core.CoreIndex] = det;
        }

        double ops = det.MeasureCoreIpcThroughput(core.LogicalIndices[0], 240);
        double effClk = core.EffectiveClockMHz > 500 ? core.EffectiveClockMHz : core.CurrentClockMHz;
        var probe = det.EvaluateStep(testedCo, ops, core.CurrentClockMHz, effClk);
        IpcStretchGuardStatus = probe.DiagnosticMessage;

        if (probe.StretchingDetected)
        {
            int safeBest = Safety.ClampCo(det.BestCoOffset);
            // If even testedCo == bestCo (e.g. hardware effective-clock ratio stretched on first step), back off +5 towards 0!
            if (safeBest == testedCo && testedCo < 0)
            {
                safeBest = Safety.ClampCo(Math.Min(0, testedCo + 5));
            }
            decision = new AdaptiveCoDecision
            {
                NextTestOffset = safeBest,
                RecommendedFinalOffset = safeBest,
                Converged = true,
                QualityBadge = $"🏆 Picco IPC (CO {safeBest})",
                Explanation = probe.DiagnosticMessage
            };
            AppendLog($"[IPC Stretch Guard | Core #{core.CoreIndex}] {probe.DiagnosticMessage}");
            return true;
        }

        return false;
    }

    private async Task CaptureAutoTunerStockIpcBaselinesAsync(List<CoreTelemetry> targets, CancellationToken ct)
    {
        _perCoreIpcDetectors.Clear();
        _autoTunerStockAllCoreOps = 0;
        if (!IpcClockStretchGuardEnabled || targets.Count == 0) return;

        // Apply CO=0 temporarily if SMU live write is available so we measure TRUE Stock CO=0 AVX2 baselines!
        var savedCo = targets.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset);
        if (_smuBridge.LiveSmuWriteReady && Safety.SupportsCurveOptimizer)
        {
            var zeroMap = targets.ToDictionary(c => c.CoreIndex, _ => 0);
            _smuBridge.ApplyPerCoreCurveOptimizer(zeroMap);
        }

        DiagnosticStatus = "📏 Fase 0: misurazione baseline AVX2 Stock (CO 0) per prevenire Clock Stretching...";
        AppendLog("[Auto-Tuner CO • Anti-Stretch] Acquisizione baseline reale AVX2 a CO 0 per ogni core...");

        await Task.Run(() =>
        {
            foreach (var core in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (core.LogicalIndices.Count == 0) continue;
                var det = new ClockStretchingIpcDetector();
                double baseOps = det.MeasureCoreIpcThroughput(core.LogicalIndices[0], 240);
                det.RecordStockBaseline(baseOps);
                _perCoreIpcDetectors[core.CoreIndex] = det;
            }
            if (targets.Count > 1)
            {
                _autoTunerStockAllCoreOps = ClockStretchingIpcDetector.MeasureAllCoreAvx2Throughput(Topology.LogicalProcessors, 1400, ct);
            }
        }, ct);

        // Restore starting CO offsets before stress sweep begins
        if (_smuBridge.LiveSmuWriteReady && Safety.SupportsCurveOptimizer)
        {
            _smuBridge.ApplyPerCoreCurveOptimizer(savedCo);
        }
        if (_autoTunerStockAllCoreOps > 0)
        {
            AppendLog($"[Auto-Tuner CO • Anti-Stretch] Baseline All-Core Stock (CO 0): {_autoTunerStockAllCoreOps / 1_000_000.0:F2} Mops/s.");
        }
    }

    private async Task VerifyAllCoreMultiThreadNoStretchAsync(List<CoreTelemetry> targets, CancellationToken ct)
    {
        if (!IpcClockStretchGuardEnabled || !_smuBridge.LiveSmuWriteReady || !Safety.SupportsCurveOptimizer ||
            targets.Count <= 1 || _autoTunerStockAllCoreOps <= 0)
        {
            return;
        }

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var coMap = targets.ToDictionary(c => c.CoreIndex, c => Safety.ClampCo(c.RecommendedCoOffset));
            _smuBridge.ApplyPerCoreCurveOptimizer(coMap);

            DiagnosticStatus = $"🧪 Verifica finale Multi-Core Anti-Stretch (controllo {attempt}/3 vs Stock CO 0)...";
            double tunedOps = await Task.Run(() =>
                ClockStretchingIpcDetector.MeasureAllCoreAvx2Throughput(Topology.LogicalProcessors, 1400, ct), ct);
            if (tunedOps <= 0) return;

            double deltaPct = ((tunedOps - _autoTunerStockAllCoreOps) / _autoTunerStockAllCoreOps) * 100.0;
            if (deltaPct >= -0.8)
            {
                AppendLog($"[Auto-Tuner CO • Verifica MC] OK! Prestazioni Multi-Core {deltaPct:+0.0;-0.0;0.0}% vs Stock CO 0 (zero Clock Stretching!).");
                return;
            }

            // Multi-Core stretched below Stock! Back off all negative cores by +5 (towards 0) and re-verify!
            bool backedOffAny = false;
            foreach (var c in targets)
            {
                if (c.RecommendedCoOffset < 0)
                {
                    int next = Safety.ClampCo(Math.Min(0, c.RecommendedCoOffset + 5));
                    if (next != c.RecommendedCoOffset)
                    {
                        c.RecommendedCoOffset = next;
                        c.CurveOptimizerOffset = next;
                        c.QualityBadge = $"🏆 Anti-Stretch (CO {next})";
                        backedOffAny = true;
                    }
                }
            }

            AppendLog($"[Auto-Tuner CO • Verifica MC] ⚠ Rilevato Clock Stretching Multi-Core ({deltaPct:F1}% vs Stock) → alzo automaticamente tutti i CO negativi di +5 (tentativo {attempt}/3).");
            if (!backedOffAny) return;
        }
    }

    private void SyncHudFpsTimerState()
    {
        if (_hudFpsTimer == null) return;
        bool shouldRun = GamingOverlayEnabled && HudSettings.ShowFrametime;
        if (shouldRun && !_hudFpsTimer.IsEnabled) _hudFpsTimer.Start();
        else if (!shouldRun && _hudFpsTimer.IsEnabled) _hudFpsTimer.Stop();
    }

    private void TickFastHudFps()
    {
        if (!GamingOverlayEnabled || !HudSettings.ShowFrametime) return;
        bool hasGpu = IsRadeonGpuSupported && RadeonTelemetry.IsLiveData;
        int? driverFps = hasGpu && RadeonTelemetry.CurrentFps >= 5 ? RadeonTelemetry.CurrentFps : null;
        var ft = _frametimeMonitor.Sample(driverFps);
        _lastFrametimeSnapshot = ft;
        _lastHudFpsHex = !ft.IsLive
            ? "#8B95A5"
            : (ft.StutterPercent >= 8.0 ? "#E05D66" : (ft.StutterPercent >= 2.5 ? "#E5A93C" : "#43C481"));
        _lastHudFpsText = ft.IsLive
            ? $"{ft.AverageFps:F0} FPS ({ft.AverageFrametimeMs:F1}ms • 1%L {ft.OnePercentLowFps:F0})"
            : ft.StatusBadge;
        GamingOverlayFpsUpdated?.Invoke(this, (_lastHudFpsText, _lastHudFpsHex));
    }

    private void DisposeEnthusiastLab()
    {
        _hudFpsTimer?.Stop();
        _vrmLlcCts?.Cancel();
        _vrmLlcCts?.Dispose();
        _frametimeMonitor.Dispose();
    }
}
