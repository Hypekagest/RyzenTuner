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
    private CpuCapabilityProfile _capabilities = new();
    private CancellationTokenSource? _vrmLlcCts;
    private int _enthusiastTickCounter;
    private int _cppcRefreshInFlight;
    private LiveHardwareSensors? _lastSensorsForEnthusiast;
    private string _backupStatusText = "Esporta/importa in 1 click tutti i profili CPU, Profiles Table, DRAM/GPU AI e Impostazioni (.zip).";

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

    // Global Hotkey event (Ctrl+Alt+S Emergency Stock Revert)
    public event EventHandler<bool>? GlobalHotkeysChanged;

    // #12 Silicon Certificate status
    private string _certificateStatusText = "Esporta una card PNG 1200×675 firmata Hypekagest con Silicon Score, mappa CO, impedenza VRM e hash SHA-256.";

    // #13 iGPU Curve Optimizer & Boost Tuner (conservative defaults: CO-only unless frequency explicitly set)
    private int _igpuCoMargin = -10;
    private int _igpuBoostFreqMHz = 0;
    private double _igpuVoltageV = 1.120;
    private string _igpuStatusText = "Per APU Ryzen 8000G / iGPU Radeon su Ryzen 7000/9000 (limiti conservativi: CO -30..0, max 2900 MHz @ 1.18V; 0 MHz = solo CO).";

    public bool IsEnthusiastView => ActiveNavIndex == 8;
    public bool IsSettingsView => ActiveNavIndex == 12;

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

    public string BackupStatusText { get => _backupStatusText; private set { _backupStatusText = value; OnPropertyChanged(); } }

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
            OnPropertyChanged(nameof(AsymmetricOcCardTitle));
        }
    }

    public bool ShowCurveShaperCard => _capabilities.SupportsCurveShaper15Pt;
    public bool ShowManualOcEnthusiastCard => _capabilities.SupportsManualOc;
    public bool ShowIgpuTunerCard => _capabilities.HasIntegratedRadeonGpu;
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

    public MemoryTimingsSnapshot MemoryTimings
    {
        get => _memoryTimings;
        private set { _memoryTimings = value; OnPropertyChanged(); }
    }

    public IReadOnlyList<VfCurvePoint> VfCurvePoints => _vfCurvePoints;

    public bool IsVrmLlcRunning
    {
        get => _isVrmLlcRunning;
        private set { _isVrmLlcRunning = value; OnPropertyChanged(); NotifyAllOperationGuardsChanged(); }
    }

    public bool CanStartVrmLlc => !IsAnyExclusiveOperationRunning;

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
            _appSettings.AutoCheckUpdatesOnStartup = restoredSettings.AutoCheckUpdatesOnStartup;
            _appSettings.GameCrashGuardEnabled = restoredSettings.GameCrashGuardEnabled;
            _appSettings.AutoWatchdogTelemetryEnabled = restoredSettings.AutoWatchdogTelemetryEnabled;
            _appSettings.MinimizeToTray = restoredSettings.MinimizeToTray;
            _appSettings.GlobalHotkeysEnabled = restoredSettings.GlobalHotkeysEnabled;
            _appSettings.TrayLowPowerModeEnabled = restoredSettings.TrayLowPowerModeEnabled;
            _appSettings.DeadManSwitchEnabled = restoredSettings.DeadManSwitchEnabled;
            _appSettings.SleepResumeGuardEnabled = restoredSettings.SleepResumeGuardEnabled;
            _appSettings.HypeBoostBridgeEnabled = restoredSettings.HypeBoostBridgeEnabled;
            _appSettings.EnableHypeBoostIpcServer = restoredSettings.EnableHypeBoostIpcServer;
            _appSettings.Am5McrEnabled = restoredSettings.Am5McrEnabled;
            _appSettings.Am5PdmEnabled = restoredSettings.Am5PdmEnabled;

            var reloaded = _profileService.LoadAllProfiles(Topology.PhysicalCores, Safety);
            Profiles.Clear();
            foreach (var p in reloaded) Profiles.Add(p);
            SelectedProfile = Profiles.FirstOrDefault(p => p.Name.Equals(_appSettings.LastActiveProfileName, StringComparison.OrdinalIgnoreCase))
                              ?? Profiles.FirstOrDefault();
            InitializeProfilesTable();
            RefreshAutoTunerProfileCards();

            _hypeBoostBridge.Enabled = _appSettings.HypeBoostBridgeEnabled;
            ApplyHypeBoostIpcServerState(_appSettings.EnableHypeBoostIpcServer);
            foreach (string prop in new[]
            {
                nameof(MinimizeToTray), nameof(GlobalHotkeysEnabled), nameof(TrayLowPowerModeEnabled),
                nameof(DeadManSwitchEnabled), nameof(SleepResumeGuardEnabled),
                nameof(HypeBoostBridgeEnabled), nameof(HypeBoostBridgeStatusText),
                nameof(EnableHypeBoostIpcServer), nameof(HypeBoostIpcStatusText),
                nameof(GameCrashGuardEnabled), nameof(AutoWatchdogTelemetryEnabled), nameof(Am5McrEnabled), nameof(Am5PdmEnabled),
                nameof(Am5NitroAdvice)
            })
            {
                OnPropertyChanged(prop);
            }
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
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.CpuTuning, "VRM/LLC Advisor", out var opLease, out string reject))
        {
            VrmLlcStatus = reject;
            return;
        }
        IsVrmLlcRunning = true;
        _vrmLlcCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_vrmLlcCts);
        using var leaseScope = opLease;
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
        // P2-04: NEVER fabricate a FleetPercentile from SiliconScore or force FleetTotalSamples >= 1 when zero remote observations exist!
        int realFleetCount = Math.Max(0, CloudFleetSamples);
        int percentile = realFleetCount > 0 ? Math.Clamp(SiliconScore, 5, 99) : 0;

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
            BenchmarkSingleCore = 0,
            BenchmarkMultiCore = 0,
            FleetPercentile = percentile,
            FleetTotalSamples = realFleetCount,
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
    /// Called every 1s from SampleTelemetry(): polls CPPC/CCD every 3s and refreshes V/F Curve when viewing Enthusiast Lab.
    /// </summary>
    private void TickEnthusiastTelemetry(LiveHardwareSensors sensors)
    {
        _lastSensorsForEnthusiast = sensors;
        _enthusiastTickCounter++;

        if (_smuBridge.LiveSmuWriteReady && (_enthusiastTickCounter % 3 == 0))
        {
            _ = RefreshCppcAndCcdHotspotsAsync();
        }

        if (IsRadeonGpuView && (_enthusiastTickCounter % 2 == 0))
        {
            SampleVramSpillover();
        }

        if (IsEnthusiastView && (_enthusiastTickCounter % 3 == 0))
        {
            RebuildVfCurve();
        }
    }

    /// <summary>
    /// P1-06: Pure non-blocking evaluation of pre-measured worker IPC throughput (zero blocking work on Dispatcher!).
    /// </summary>
    private bool EvaluatePreMeasuredIpcStretchOnCore(CoreTelemetry core, int testedCo, double preMeasuredOps, ref AdaptiveCoDecision decision)
    {
        if (!IpcClockStretchGuardEnabled || preMeasuredOps <= 0) return false;

        if (!_perCoreIpcDetectors.TryGetValue(core.CoreIndex, out var det))
        {
            det = new ClockStretchingIpcDetector();
            _perCoreIpcDetectors[core.CoreIndex] = det;
        }

        double effClk = core.EffectiveClockMHz > 500 ? core.EffectiveClockMHz : core.CurrentClockMHz;
        var probe = det.EvaluateStep(testedCo, preMeasuredOps, core.CurrentClockMHz, effClk);
        IpcStretchGuardStatus = probe.DiagnosticMessage;

        if (probe.StretchingDetected)
        {
            int safeBest = Safety.ClampCo(det.BestCoOffset);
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

        // P0-03 & P1-05: Capture OperationEpoch, track actual applied/partial zeroing, abort baseline if zeroing fails,
        // and ONLY restore saved CO offsets in finally if the captured OperationEpoch is STILL current!
        long sessionEpoch = _hwCoordinator.CurrentEpoch;
        var savedCo = targets.ToDictionary(c => c.CoreIndex, c => c.CurveOptimizerOffset);
        bool anyCoreZeroed = false;
        try
        {
            if (_smuBridge.LiveSmuWriteReady && Safety.SupportsCurveOptimizer)
            {
                var zeroMap = targets.ToDictionary(c => c.CoreIndex, _ => 0);
                var zeroRes = _smuBridge.ApplyPerCoreCurveOptimizer(zeroMap);
                anyCoreZeroed = zeroRes.Success || zeroRes.Status == HardwareApplyStatus.Partial || zeroRes.Status == HardwareApplyStatus.AppliedUnverified;
                if (!zeroRes.Success)
                {
                    AppendLog($"[Auto-Tuner CO • Anti-Stretch] Baseline CO=0 interrotta: azzeramento CO non completo ({zeroRes.Status}: {zeroRes.Message}).");
                    return;
                }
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
                    double baseOps = det.MeasureCoreIpcThroughput(core.LogicalIndices[0], 240, ct);
                    det.RecordStockBaseline(baseOps);
                    _perCoreIpcDetectors[core.CoreIndex] = det;
                }
                if (targets.Count > 1)
                {
                    _autoTunerStockAllCoreOps = ClockStretchingIpcDetector.MeasureAllCoreAvx2Throughput(Topology.LogicalProcessors, 1400, ct);
                }
            }, ct);
        }
        finally
        {
            // P0-03: NEVER restore stale CO offsets if EmergencyReset/Shutdown invalidated our OperationEpoch!
            if (anyCoreZeroed &&
                _hwCoordinator.IsEpochCurrent(sessionEpoch) &&
                _hwCoordinator.CurrentState is not (HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown) &&
                _smuBridge.LiveSmuWriteReady &&
                Safety.SupportsCurveOptimizer)
            {
                _smuBridge.ApplyPerCoreCurveOptimizer(savedCo);
            }
        }
        if (_autoTunerStockAllCoreOps > 0)
        {
            AppendLog($"[Auto-Tuner CO • Anti-Stretch] Baseline All-Core Stock (CO 0): {_autoTunerStockAllCoreOps / 1_000_000.0:F2} Mops/s.");
        }
    }

    private async Task<(bool Verified, string Summary)> VerifyAllCoreMultiThreadNoStretchAsync(List<CoreTelemetry> targets, CancellationToken ct)
    {
        if (!IpcClockStretchGuardEnabled || !_smuBridge.LiveSmuWriteReady || !Safety.SupportsCurveOptimizer ||
            targets.Count <= 1)
        {
            return (true, "Verifica MC non richiesta");
        }
        if (_autoTunerStockAllCoreOps <= 0)
        {
            return (false, "Baseline MC Stock (CO 0) assente: anti-stretch non verificato");
        }

        // P1-05: Loop up to 4 checks so even after a 3rd backoff, the final backed-off CO is ALWAYS re-verified!
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var coMap = targets.ToDictionary(c => c.CoreIndex, c => Safety.ClampCo(c.RecommendedCoOffset));
            var applyRes = _smuBridge.ApplyPerCoreCurveOptimizer(coMap);
            if (!applyRes.Success)
            {
                return (false, $"Scrittura CO fallita durante verifica MC ({applyRes.Status})");
            }

            DiagnosticStatus = $"🧪 Verifica finale Multi-Core Anti-Stretch (controllo {attempt}/4 vs Stock CO 0)...";
            double tunedOps = await Task.Run(() =>
                ClockStretchingIpcDetector.MeasureAllCoreAvx2Throughput(Topology.LogicalProcessors, 1400, ct), ct);
            if (tunedOps <= 0)
            {
                return (false, "Misura MC AVX2 non disponibile (0 ops)");
            }

            double deltaPct = ((tunedOps - _autoTunerStockAllCoreOps) / _autoTunerStockAllCoreOps) * 100.0;
            if (deltaPct >= -0.8)
            {
                string okMsg = $"OK ({deltaPct:+0.0;-0.0;0.0}% vs Stock CO 0)";
                AppendLog($"[Auto-Tuner CO • Verifica MC] {okMsg} (zero Clock Stretching!).");
                return (true, okMsg);
            }

            if (attempt >= 4)
            {
                string failMsg = $"Stretching MC persistente ({deltaPct:F1}% vs Stock dopo 3 arretramenti)";
                AppendLog($"[Auto-Tuner CO • Verifica MC] ⚠ {failMsg} — configurazione NON certificata.");
                return (false, failMsg);
            }

            // Multi-Core stretched below Stock! Back off all negative cores by +5 (towards 0) and RE-TEST on next loop!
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

            AppendLog($"[Auto-Tuner CO • Verifica MC] ⚠ Rilevato Clock Stretching Multi-Core ({deltaPct:F1}% vs Stock) → alzo CO di +5 e ritesto ({attempt}/3).");
            if (!backedOffAny)
            {
                return (false, $"Stretching MC ({deltaPct:F1}%) con CO già a 0");
            }
        }

        return (false, "Verifica MC incompleta");
    }

    private void DisposeEnthusiastLab()
    {
        _vrmLlcCts?.Cancel();
        _vrmLlcCts?.Dispose();
    }
}
