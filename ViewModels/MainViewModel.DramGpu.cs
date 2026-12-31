using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.0 Standalone Sections:
/// 1) DRAM OC Lab (DDR4 / DDR5, XMP / EXPO, Web Community Presets, Online SGD ML &amp; Stability/Latency Bench)
/// 2) AMD Radeon GPU Lab (Exclusively RX 6000 / 7000 / 9000 — RDNA 2 / 3 / 4, ADL Overdrive8, Hotspot ΔT Paste Health, VRAM ECC Cliff Detector, RDNA ML &amp; Adrenalin XML Export)
/// 3) Visual Screenshot Gallery Loader for the In-App Guida Completa
/// </summary>
public sealed partial class MainViewModel
{
    private DramMlEngine? _dramMlEngine;
    private readonly DramStabilityEngine _dramStabilityEngine = new();
    private CancellationTokenSource? _dramTestCts;

    private RadeonGpuBridge? _radeonBridge;
    private RadeonMlEngine? _radeonMlEngine;
    private readonly RadeonStressAutoTuner _radeonStressTuner = new();
    private readonly GameCrashGuardService _crashGuard = new();
    private CancellationTokenSource? _radeonTestCts;
    private int _radeonTickCounter;
    private string _gameCrashGuardStatus = "🛡 Attivo in background: monitora TDR 4101 (GPU) e WHEA 18/19 (CPU) durante i giochi e stabilizza automaticamente il profilo.";

    public bool GameCrashGuardEnabled
    {
        get => _appSettings.GameCrashGuardEnabled;
        set
        {
            if (_appSettings.GameCrashGuardEnabled != value)
            {
                _appSettings.GameCrashGuardEnabled = value;
                _settingsService.Save(_appSettings);
                if (value) _crashGuard.ArmBaselineNow();
                OnPropertyChanged();
                GameCrashGuardStatus = value
                    ? "🛡 Attivo in background: auto-stabilizza GPU (+15 mV, -25 MHz) e CPU (CO +4) in caso di crash in gioco."
                    : "Game Crash Guard disattivato.";
            }
        }
    }

    public string GameCrashGuardStatus { get => _gameCrashGuardStatus; private set { _gameCrashGuardStatus = value; OnPropertyChanged(); } }

    // --- DRAM STICK / SPD IDENTITY ---
    private DramStickIdentity _dramStickIdentity = new();

    // --- RADEON STRESS & AUTO-TUNER STATE ---
    private GpuStressToolKind _selectedGpuToolKind = GpuStressToolKind.UnigineSuperposition;
    private string _gpuToolExecutablePath = string.Empty;
    private int _gpuStressDurationSec = 30;
    private bool _isRadeonTestRunning;
    private string _radeonTestStatus = "Seleziona Superposition, FurMark 2 o Heaven (auto-rilevati o download 1-click): il test applica le impostazioni LIVE e addestra la Radeon AI automaticamente!";

    // Navigation flags
    public bool IsDramOcView => ActiveNavIndex == 10;
    public bool IsRadeonGpuView => ActiveNavIndex == 11;

    // --- DRAM OC LAB STATE ---
    private bool _dramDisclaimerChecked;
    private bool _showAllDramPlatforms;
    private DramOcPreset? _selectedDramPreset;
    private DramMlPrediction _dramMlPrediction = new();
    private string _dramBiosSheetPreview = string.Empty;
    private string _dramRyzenMasterSheetPreview = string.Empty;
    private bool _dramSheetUseRyzenMasterView = true;
    private bool _isDramTestRunning;
    private int _dramTestDurationSec = 10;
    private string _dramTestStatus = "Pronto: esegue un test stabilità + misura Banda (GB/s) e Latenza reale (ns) fuori dalla cache L3 per addestrare la DRAM AI.";
    private DramStabilityTestResult? _lastDramTestResult;

    public ObservableCollection<DramOcPreset> DramPresets { get; } = new();

    public bool DramDisclaimerAccepted
    {
        get => _appSettings.DramLabDisclaimerAccepted;
        set
        {
            if (_appSettings.DramLabDisclaimerAccepted != value)
            {
                _appSettings.DramLabDisclaimerAccepted = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsDramLocked));
                OnPropertyChanged(nameof(IsDramUnlocked));
            }
        }
    }

    public bool IsDramLocked => !DramDisclaimerAccepted;
    public bool IsDramUnlocked => DramDisclaimerAccepted;
    public bool DramDisclaimerChecked { get => _dramDisclaimerChecked; set { _dramDisclaimerChecked = value; OnPropertyChanged(); } }

    public bool ShowAllDramPlatforms
    {
        get => _showAllDramPlatforms;
        set { if (_showAllDramPlatforms != value) { _showAllDramPlatforms = value; OnPropertyChanged(); ReloadDramPresetsList(); } }
    }

    public DramOcPreset? SelectedDramPreset
    {
        get => _selectedDramPreset;
        set
        {
            if (_selectedDramPreset != value)
            {
                _selectedDramPreset = value;
                OnPropertyChanged();
                if (value != null && !_hasManualDramEdits)
                {
                    LoadManualEditorFromPreset(value, markEdited: false);
                }
                RefreshDramMlAndBiosPreview();
            }
        }
    }

    // --- v5.1.4 FULL MANUAL BIOS DRAM TIMING EDITOR (SIDE-BY-SIDE WITH RECOMMENDED PRESET) ---
    private bool _hasManualDramEdits;
    private int _manualDramSpeedMtps = 3600;
    private int _manualDramFclkMHz = 1800;
    private bool _manualDramUclk1To1 = true;
    private bool _manualDramGdm = true;
    private string _manualDramCommandRate = "1T";
    private int _manualDramTcl = 16;
    private int _manualDramTrcdrd = 19;
    private int _manualDramTrcdwr = 19;
    private int _manualDramTrp = 19;
    private int _manualDramTras = 36;
    private int _manualDramTrc = 56;
    private int _manualDramTrfc = 480;
    private int _manualDramTrefi = 0;
    private int _manualDramTrrds = 4;
    private int _manualDramTrrdl = 6;
    private int _manualDramTfaw = 16;
    private int _manualDramTwtrs = 4;
    private int _manualDramTwtrl = 12;
    private int _manualDramTwr = 16;
    private int _manualDramTrtp = 8;
    private int _manualDramTrdrdScl = 4;
    private int _manualDramTwrwrScl = 4;
    private int _manualDramTcke = 0;
    private int _manualDramTrdrdSd = 5;
    private int _manualDramTrdrdDd = 5;
    private int _manualDramTwrwrSd = 7;
    private int _manualDramTwrwrDd = 7;
    private bool _manualDramBgsEnabled = false;
    private bool _manualDramBgsAltEnabled = true;
    private bool _manualDramPdmEnabled = false;
    private string _manualDramProcOdt = "Auto";
    private bool _hasLoadedLiveDramPresetsOnce;
    private double _manualDramVdimm = 1.38;
    private double _manualDramVddq = 1.38;
    private double _manualDramVsoc = 1.10;
    private double _manualDramVddio = 1.05;

    public IReadOnlyList<string> AvailableCommandRates { get; } = new[] { "1T", "2T" };
    public IReadOnlyList<string> AvailableProcOdtOptions { get; } = new[] { "Auto", "34.3 Ω", "36.9 Ω", "40 Ω", "43.6 Ω", "48 Ω", "53.3 Ω", "60 Ω" };
    public bool HasManualDramEdits { get => _hasManualDramEdits; private set { _hasManualDramEdits = value; OnPropertyChanged(); OnPropertyChanged(nameof(ManualDramModeBadge)); } }
    public string ManualDramModeBadge => _hasManualDramEdits
        ? "✏ Timing Personalizzati Attivi (Scheda BIOS e AI calcolate sui tuoi valori manuali)"
        : "✓ Allineato al Preset Consigliato (modifica qualsiasi campo come nel BIOS)";

    private bool IsActiveDramDdr5 => Capabilities.IsDdr5Platform;
    private double MaxSafeManualVdimm => IsActiveDramDdr5 ? DramPresetLibrary.HardSafeDailyDdr5VdimmV : DramPresetLibrary.HardSafeDailyDdr4VdimmV;
    private double MaxSafeManualVsoc => IsActiveDramDdr5
        ? (Safety.IsX3D ? DramPresetLibrary.HardSafeDailyAm5X3dVsocV : DramPresetLibrary.HardSafeDailyAm5VsocV)
        : DramPresetLibrary.HardSafeDailyAm4VsocV;

    public int ManualDramSpeedMtps { get => _manualDramSpeedMtps; set { _manualDramSpeedMtps = Math.Clamp(value, IsActiveDramDdr5 ? 4800 : 2133, IsActiveDramDdr5 ? 8000 : 4200); OnManualDramChanged(); } }
    public int ManualDramFclkMHz { get => _manualDramFclkMHz; set { _manualDramFclkMHz = Math.Clamp(value, 1000, IsActiveDramDdr5 ? 2200 : 2000); OnManualDramChanged(); } }
    public bool ManualDramUclk1To1 { get => _manualDramUclk1To1; set { _manualDramUclk1To1 = value; OnManualDramChanged(); } }
    public bool ManualDramGdm { get => _manualDramGdm; set { _manualDramGdm = value; OnManualDramChanged(); } }
    public string ManualDramCommandRate { get => _manualDramCommandRate; set { _manualDramCommandRate = value == "2T" ? "2T" : "1T"; OnManualDramChanged(); } }
    public int ManualDramTcl { get => _manualDramTcl; set { _manualDramTcl = Math.Clamp(value, 10, 60); OnManualDramChanged(); } }
    public int ManualDramTrcdrd { get => _manualDramTrcdrd; set { _manualDramTrcdrd = Math.Clamp(value, 10, 64); OnManualDramChanged(); } }
    public int ManualDramTrcdwr { get => _manualDramTrcdwr; set { _manualDramTrcdwr = Math.Clamp(value, 8, 64); OnManualDramChanged(); } }
    public int ManualDramTrp { get => _manualDramTrp; set { _manualDramTrp = Math.Clamp(value, 10, 64); OnManualDramChanged(); } }
    public int ManualDramTras { get => _manualDramTras; set { _manualDramTras = Math.Clamp(value, 20, 120); OnManualDramChanged(); } }
    public int ManualDramTrc { get => _manualDramTrc; set { _manualDramTrc = Math.Clamp(value, 30, 180); OnManualDramChanged(); } }
    public int ManualDramTrfc { get => _manualDramTrfc; set { _manualDramTrfc = Math.Clamp(value, 180, 1200); OnManualDramChanged(); } }
    public int ManualDramTrefi { get => _manualDramTrefi; set { _manualDramTrefi = Math.Clamp(value, 0, 65535); OnManualDramChanged(); } }

    // --- v5.1.20 AM5 DDR5 NITRO MODE + MCR/PDM SAFETY ADVISOR + THERMAL tREFI ---
    private double _estimatedRamTempC = 44.0;
    public bool Am5McrEnabled
    {
        get => _appSettings.Am5McrEnabled;
        set { if (_appSettings.Am5McrEnabled != value) { _appSettings.Am5McrEnabled = value; _settingsService.Save(_appSettings); OnPropertyChanged(); OnPropertyChanged(nameof(Am5NitroAdvice)); } }
    }
    public bool Am5PdmEnabled
    {
        get => _appSettings.Am5PdmEnabled;
        set { if (_appSettings.Am5PdmEnabled != value) { _appSettings.Am5PdmEnabled = value; _settingsService.Save(_appSettings); OnPropertyChanged(); OnPropertyChanged(nameof(Am5NitroAdvice)); } }
    }
    public double EstimatedRamTempC
    {
        get => _estimatedRamTempC;
        set { _estimatedRamTempC = Math.Clamp(value, 25.0, 70.0); OnPropertyChanged(); OnPropertyChanged(nameof(Am5NitroAdvice)); }
    }
    public Am5Ddr5NitroAdvice Am5NitroAdvice => Am5Ddr5NitroAdvisor.Evaluate(
        Topology.Generation,
        DramStick.DetectedDieType,
        ManualDramSpeedMtps,
        Am5McrEnabled,
        Am5PdmEnabled,
        EstimatedRamTempC);

    public void ApplyRecommendedTrefiToEditor()
    {
        var adv = Am5NitroAdvice;
        if (!adv.IsAm5Ddr5 || adv.RecommendedTrefi <= 0) return;
        ManualDramTrefi = adv.RecommendedTrefi;
        LastSmuActionBanner = $"✓ tREFI impostato a {adv.RecommendedTrefi} (sicuro per {EstimatedRamTempC:F0}°C RAM) • {adv.RecommendedNitroPreset}";
        AppendLog($"[AM5 DDR5 Nitro] {LastSmuActionBanner}");
    }
    public int ManualDramTrrds { get => _manualDramTrrds; set { _manualDramTrrds = Math.Clamp(value, 4, 16); OnManualDramChanged(); } }
    public int ManualDramTrrdl { get => _manualDramTrrdl; set { _manualDramTrrdl = Math.Clamp(value, 4, 24); OnManualDramChanged(); } }
    public int ManualDramTfaw { get => _manualDramTfaw; set { _manualDramTfaw = Math.Clamp(value, 16, 64); OnManualDramChanged(); } }
    public int ManualDramTwtrs { get => _manualDramTwtrs; set { _manualDramTwtrs = Math.Clamp(value, 2, 16); OnManualDramChanged(); } }
    public int ManualDramTwtrl { get => _manualDramTwtrl; set { _manualDramTwtrl = Math.Clamp(value, 6, 32); OnManualDramChanged(); } }
    public int ManualDramTwr { get => _manualDramTwr; set { _manualDramTwr = Math.Clamp(value, 10, 96); OnManualDramChanged(); } }
    public int ManualDramTrtp { get => _manualDramTrtp; set { _manualDramTrtp = Math.Clamp(value, 4, 24); OnManualDramChanged(); } }
    public int ManualDramTrdrdScl { get => _manualDramTrdrdScl; set { _manualDramTrdrdScl = Math.Clamp(value, 2, 12); OnManualDramChanged(); } }
    public int ManualDramTwrwrScl { get => _manualDramTwrwrScl; set { _manualDramTwrwrScl = Math.Clamp(value, 2, 12); OnManualDramChanged(); } }
    public int ManualDramTcke { get => _manualDramTcke; set { _manualDramTcke = Math.Clamp(value, 0, 16); OnManualDramChanged(); } }
    public int ManualDramTrdrdSd { get => _manualDramTrdrdSd; set { _manualDramTrdrdSd = Math.Clamp(value, 2, 16); OnManualDramChanged(); } }
    public int ManualDramTrdrdDd { get => _manualDramTrdrdDd; set { _manualDramTrdrdDd = Math.Clamp(value, 2, 16); OnManualDramChanged(); } }
    public int ManualDramTwrwrSd { get => _manualDramTwrwrSd; set { _manualDramTwrwrSd = Math.Clamp(value, 2, 16); OnManualDramChanged(); } }
    public int ManualDramTwrwrDd { get => _manualDramTwrwrDd; set { _manualDramTwrwrDd = Math.Clamp(value, 2, 16); OnManualDramChanged(); } }
    public bool ManualDramBgsEnabled { get => _manualDramBgsEnabled; set { _manualDramBgsEnabled = value; OnManualDramChanged(); } }
    public bool ManualDramBgsAltEnabled { get => _manualDramBgsAltEnabled; set { _manualDramBgsAltEnabled = value; OnManualDramChanged(); } }
    public bool ManualDramPdmEnabled { get => _manualDramPdmEnabled; set { _manualDramPdmEnabled = value; OnManualDramChanged(); } }
    public string ManualDramProcOdt { get => _manualDramProcOdt; set { _manualDramProcOdt = string.IsNullOrWhiteSpace(value) ? "40 Ω" : value; OnManualDramChanged(); } }
    public double ManualDramVdimm { get => _manualDramVdimm; set { _manualDramVdimm = Math.Round(Math.Clamp(value, 1.10, MaxSafeManualVdimm), 2); OnManualDramChanged(); } }
    public double ManualDramVddq { get => _manualDramVddq; set { _manualDramVddq = Math.Round(Math.Clamp(value, 1.10, MaxSafeManualVdimm), 2); OnManualDramChanged(); } }
    public double ManualDramVsoc { get => _manualDramVsoc; set { _manualDramVsoc = Math.Round(Math.Clamp(value, 0.90, MaxSafeManualVsoc), 2); OnManualDramChanged(); } }
    public double ManualDramVddio { get => _manualDramVddio; set { _manualDramVddio = Math.Round(Math.Clamp(value, 0.90, MaxSafeManualVdimm), 2); OnManualDramChanged(); } }

    private void OnManualDramChanged([System.Runtime.CompilerServices.CallerMemberName] string? prop = null)
    {
        HasManualDramEdits = true;
        OnPropertyChanged(prop);
        RefreshDramMlAndBiosPreview();
    }

    public void CopySelectedPresetToManualEditor()
    {
        if (SelectedDramPreset == null) return;
        LoadManualEditorFromPreset(SelectedDramPreset, markEdited: false);
        RefreshDramMlAndBiosPreview();
        LastSmuActionBanner = $"Preset '{SelectedDramPreset.Name}' copiato nell'Editor Timing BIOS manuale!";
    }

    private void LoadManualEditorFromPreset(DramOcPreset p, bool markEdited)
    {
        _manualDramSpeedMtps = p.TargetSpeedMtps;
        _manualDramFclkMHz = p.TargetFclkMHz;
        _manualDramUclk1To1 = p.ForceUclk1To1;
        _manualDramGdm = p.GearDownMode;
        _manualDramCommandRate = (p.CommandRate ?? "1T").Contains("2T", StringComparison.OrdinalIgnoreCase) ? "2T" : "1T";
        _manualDramTcl = p.Tcl;
        _manualDramTrcdrd = p.Trcdrd;
        _manualDramTrcdwr = p.Trcdwr;
        _manualDramTrp = p.Trp;
        _manualDramTras = p.Tras;
        _manualDramTrc = p.Trc;
        _manualDramTrfc = p.Trfc;
        _manualDramTrefi = p.Trefi;
        _manualDramTrrds = p.Trrds;
        _manualDramTrrdl = p.Trrdl;
        _manualDramTfaw = p.Tfaw;
        _manualDramTwtrs = p.Twtrs;
        _manualDramTwtrl = p.Twtrl;
        _manualDramTwr = p.Twr;
        _manualDramTrtp = p.Trtp;
        _manualDramTrdrdScl = p.TrdrdScl;
        _manualDramTwrwrScl = p.TwrwrScl;
        _manualDramTcke = p.Tcke;
        _manualDramTrdrdSd = p.TrdrdSd;
        _manualDramTrdrdDd = p.TrdrdDd;
        _manualDramTwrwrSd = p.TwrwrSd;
        _manualDramTwrwrDd = p.TwrwrDd;
        _manualDramBgsEnabled = p.BankGroupSwapEnabled;
        _manualDramBgsAltEnabled = p.BankGroupSwapAltEnabled;
        _manualDramPdmEnabled = p.PowerDownModeEnabled;
        _manualDramProcOdt = string.IsNullOrWhiteSpace(p.ProcOdtOhms) ? "Auto" : p.ProcOdtOhms;
        _manualDramVdimm = Math.Clamp(p.VdimmVolts, 1.10, MaxSafeManualVdimm);
        _manualDramVddq = Math.Clamp(p.VddqVolts, 1.10, MaxSafeManualVdimm);
        _manualDramVsoc = Math.Clamp(p.VsocVolts, 0.90, MaxSafeManualVsoc);
        _manualDramVddio = Math.Clamp(p.VddioVolts, 0.90, MaxSafeManualVdimm);
        HasManualDramEdits = markEdited;

        foreach (string prop in new[]
        {
            nameof(ManualDramSpeedMtps), nameof(ManualDramFclkMHz), nameof(ManualDramUclk1To1),
            nameof(ManualDramGdm), nameof(ManualDramCommandRate),
            nameof(ManualDramTcl), nameof(ManualDramTrcdrd), nameof(ManualDramTrcdwr),
            nameof(ManualDramTrp), nameof(ManualDramTras), nameof(ManualDramTrc),
            nameof(ManualDramTrfc), nameof(ManualDramTrefi),
            nameof(ManualDramTrrds), nameof(ManualDramTrrdl), nameof(ManualDramTfaw),
            nameof(ManualDramTwtrs), nameof(ManualDramTwtrl), nameof(ManualDramTwr),
            nameof(ManualDramTrtp), nameof(ManualDramTrdrdScl), nameof(ManualDramTwrwrScl),
            nameof(ManualDramTcke), nameof(ManualDramTrdrdSd), nameof(ManualDramTrdrdDd),
            nameof(ManualDramTwrwrSd), nameof(ManualDramTwrwrDd),
            nameof(ManualDramBgsEnabled), nameof(ManualDramBgsAltEnabled), nameof(ManualDramPdmEnabled), nameof(ManualDramProcOdt),
            nameof(ManualDramVdimm), nameof(ManualDramVddq), nameof(ManualDramVsoc), nameof(ManualDramVddio)
        })
        {
            OnPropertyChanged(prop);
        }
    }

    public DramOcPreset BuildActiveDramConfigPreset()
    {
        var basePreset = SelectedDramPreset;
        bool isDdr5 = basePreset?.IsDdr5 ?? Capabilities.IsDdr5Platform;
        var raw = new DramOcPreset
        {
            Id = _hasManualDramEdits ? "manual_custom_bios" : (basePreset?.Id ?? "manual_custom_bios"),
            Name = _hasManualDramEdits
                ? $"Custom Manuale ({(isDdr5 ? "DDR5" : "DDR4")} {_manualDramSpeedMtps} CL{_manualDramTcl})"
                : (basePreset?.Name ?? "Custom Manuale"),
            SourceBadge = _hasManualDramEdits ? "Manuale Utente" : (basePreset?.SourceBadge ?? "Preset"),
            IsDdr5 = isDdr5,
            DieType = basePreset?.DieType ?? DramDieType.AutoDetect,
            TierLabel = _hasManualDramEdits ? "Custom BIOS" : (basePreset?.TierLabel ?? "Daily"),
            TargetSpeedMtps = _manualDramSpeedMtps,
            TargetFclkMHz = _manualDramFclkMHz,
            ForceUclk1To1 = _manualDramUclk1To1,
            GearDownMode = _manualDramGdm,
            CommandRate = _manualDramCommandRate,
            Tcl = _manualDramTcl,
            Trcdrd = _manualDramTrcdrd,
            Trcdwr = _manualDramTrcdwr,
            Trp = _manualDramTrp,
            Tras = _manualDramTras,
            Trc = _manualDramTrc,
            Trfc = _manualDramTrfc,
            Trefi = _manualDramTrefi,
            Trrds = _manualDramTrrds,
            Trrdl = _manualDramTrrdl,
            Tfaw = _manualDramTfaw,
            Twtrs = _manualDramTwtrs,
            Twtrl = _manualDramTwtrl,
            Twr = _manualDramTwr,
            Trtp = _manualDramTrtp,
            TrdrdScl = _manualDramTrdrdScl,
            TwrwrScl = _manualDramTwrwrScl,
            Tcke = _manualDramTcke,
            TrdrdSd = _manualDramTrdrdSd,
            TrdrdDd = _manualDramTrdrdDd,
            TwrwrSd = _manualDramTwrwrSd,
            TwrwrDd = _manualDramTwrwrDd,
            BankGroupSwapEnabled = _manualDramBgsEnabled,
            BankGroupSwapAltEnabled = _manualDramBgsAltEnabled,
            PowerDownModeEnabled = _manualDramPdmEnabled,
            ProcOdtOhms = _manualDramProcOdt,
            KeepRiskySubtimingsAuto = (basePreset?.KeepRiskySubtimingsAuto ?? true) && string.Equals(_manualDramProcOdt, "Auto", StringComparison.OrdinalIgnoreCase) && _manualDramTcke <= 0,
            KeepAuxVoltagesAuto = basePreset?.KeepAuxVoltagesAuto ?? true,
            VdimmVolts = _manualDramVdimm,
            VddqVolts = _manualDramVddq,
            VsocVolts = _manualDramVsoc,
            VddioVolts = _manualDramVddio,
            Notes = _hasManualDramEdits
                ? $"Timing personalizzati manualmente dall'utente (base: {basePreset?.Name ?? "Custom"}). Tensioni protette entro limiti sicuri daily."
                : (basePreset?.Notes ?? string.Empty)
        };
        // P2-06: Apply the exact same unified platform clamping rules shared by Catalog, Guide and ML!
        return DramPresetLibrary.NormalizeAndClampPreset(raw, Topology);
    }

    public DramMlPrediction DramMlPrediction { get => _dramMlPrediction; private set { _dramMlPrediction = value; OnPropertyChanged(); } }
    public string DramBiosSheetPreview { get => _dramBiosSheetPreview; private set { _dramBiosSheetPreview = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveDramSheetPreview)); } }
    public string DramRyzenMasterSheetPreview { get => _dramRyzenMasterSheetPreview; private set { _dramRyzenMasterSheetPreview = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveDramSheetPreview)); } }
    public bool DramSheetUseRyzenMasterView
    {
        get => _dramSheetUseRyzenMasterView;
        set
        {
            if (_dramSheetUseRyzenMasterView != value)
            {
                _dramSheetUseRyzenMasterView = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DramSheetUseBiosView));
                OnPropertyChanged(nameof(ActiveDramSheetPreview));
                OnPropertyChanged(nameof(ActiveDramSheetHeader));
            }
        }
    }
    public bool DramSheetUseBiosView => !_dramSheetUseRyzenMasterView;
    public string ActiveDramSheetPreview => _dramSheetUseRyzenMasterView ? _dramRyzenMasterSheetPreview : _dramBiosSheetPreview;
    public string ActiveDramSheetHeader => _dramSheetUseRyzenMasterView
        ? "SCHEDA 1:1 CON I NOMI ESATTI DI AMD RYZEN MASTER (TUNING → RAM → ADVANCED MODE)"
        : "SCHEDA TIMING DRAM & TENSIONI SICURE PRONTA PER IL BIOS / UEFI (AGGIORNATA IN TEMPO REALE)";

    public IReadOnlyList<DramPresetLibrary.RyzenMasterDramEntry> GetActiveRyzenMasterEntries()
        => DramPresetLibrary.BuildRyzenMasterEntries(BuildActiveDramConfigPreset(), Topology, MemoryTimings);
    public bool IsDramTestRunning { get => _isDramTestRunning; private set { _isDramTestRunning = value; OnPropertyChanged(); NotifyAllOperationGuardsChanged(); } }
    public bool CanRunDramTest => !IsAnyExclusiveOperationRunning;
    public int DramTestDurationSec { get => _dramTestDurationSec; set { _dramTestDurationSec = Math.Clamp(value, 5, 60); OnPropertyChanged(); } }
    public string DramTestStatus { get => _dramTestStatus; private set { _dramTestStatus = value; OnPropertyChanged(); } }
    public DramStabilityTestResult? LastDramTestResult { get => _lastDramTestResult; private set { _lastDramTestResult = value; OnPropertyChanged(); } }
    public DramStickIdentity DramStick { get => _dramStickIdentity; private set { _dramStickIdentity = value; OnPropertyChanged(); } }

    public IReadOnlyList<GpuStressToolOption> AvailableGpuStressTools => RadeonStressAutoTuner.SupportedTools;

    public GpuStressToolKind SelectedGpuToolKind
    {
        get => _selectedGpuToolKind;
        set
        {
            if (_selectedGpuToolKind != value)
            {
                _selectedGpuToolKind = value;
                OnPropertyChanged();
                AutoDetectSelectedGpuToolPath();
            }
        }
    }

    public string GpuToolExecutablePath
    {
        get => _gpuToolExecutablePath;
        set { _gpuToolExecutablePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(GpuToolDetectedBadge)); }
    }

    public string GpuToolDetectedBadge => !string.IsNullOrWhiteSpace(_gpuToolExecutablePath) && File.Exists(_gpuToolExecutablePath)
        ? $"✓ Trovato: {Path.GetFileName(_gpuToolExecutablePath)}"
        : "Non trovato — clicca 'Scarica (1-Click)' o 'Sfoglia .exe'";

    public int GpuStressDurationSec
    {
        get => _gpuStressDurationSec;
        set { _gpuStressDurationSec = Math.Clamp(value, 15, 300); OnPropertyChanged(); }
    }

    public bool IsRadeonTestRunning
    {
        get => _isRadeonTestRunning;
        private set { _isRadeonTestRunning = value; OnPropertyChanged(); NotifyAllOperationGuardsChanged(); }
    }

    public bool CanRunRadeonTest => IsRadeonGpuSupported && !IsAnyExclusiveOperationRunning;
    public string RadeonTestStatus { get => _radeonTestStatus; private set { _radeonTestStatus = value; OnPropertyChanged(); } }

    // --- AMD RADEON GPU LAB STATE (EXCLUSIVELY RX 6000 / 7000 / 9000) ---
    private bool _radeonDisclaimerChecked;
    private RadeonGpuInfo _radeonGpu = new();
    private RadeonGpuLiveTelemetry _radeonTelemetry = new();
    private RadeonDriverReadback _radeonDriverReadback = new();
    private RadeonTuningProfile _radeonProfile = new();
    private string _radeonStatusText = "In attesa di inizializzazione modulo AMD Radeon RX 6000–9000.";
    private string _radeonAdrenalinXmlPreview = string.Empty;

    public event EventHandler? RadeonFanCurveChanged;

    public RadeonDriverReadback RadeonDriverReadback
    {
        get => _radeonDriverReadback;
        private set
        {
            _radeonDriverReadback = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RadeonSliderMinCoreLo));
            OnPropertyChanged(nameof(RadeonSliderMinCoreHi));
            OnPropertyChanged(nameof(RadeonSliderMaxCoreLo));
            OnPropertyChanged(nameof(RadeonSliderMaxCoreHi));
            OnPropertyChanged(nameof(RadeonSliderVoltLo));
            OnPropertyChanged(nameof(RadeonSliderVoltHi));
            OnPropertyChanged(nameof(RadeonSliderVramLo));
            OnPropertyChanged(nameof(RadeonSliderVramHi));
            OnPropertyChanged(nameof(RadeonSliderPowerLo));
            OnPropertyChanged(nameof(RadeonSliderPowerHi));
            OnPropertyChanged(nameof(RadeonSliderFanSpeedLo));
            OnPropertyChanged(nameof(RadeonSliderFanSpeedHi));
        }
    }

    // Dynamic hardware-accurate slider limits (100% RDNA 4 offset-safe & mathematically guaranteed Lo <= Hi!)
    public int RadeonSliderMinCoreLo
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return 500;
            return Math.Min(_radeonDriverReadback.HwMinCoreLo, _radeonDriverReadback.HwMinCoreHi);
        }
    }
    public int RadeonSliderMinCoreHi
    {
        get
        {
            if (_radeonDriverReadback.UsesCoreClockOffsetMHz)
                return Math.Max(RadeonSliderMinCoreLo, Math.Max(_radeonDriverReadback.HwMinCoreLo, _radeonDriverReadback.HwMinCoreHi));
            return Math.Max(RadeonSliderMinCoreLo + 100, RadeonMaxClockMHz - 100);
        }
    }
    public int RadeonSliderMaxCoreLo
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.MinCoreClockMHz;
            if (_radeonDriverReadback.UsesCoreClockOffsetMHz)
            {
                int lo = Math.Max(Math.Min(_radeonDriverReadback.HwMaxCoreLo, _radeonDriverReadback.HwMaxCoreHi), -300);
                int hi = Math.Min(Math.Max(_radeonDriverReadback.HwMaxCoreLo, _radeonDriverReadback.HwMaxCoreHi), 300);
                return lo <= hi ? lo : -200;
            }
            int absLo = Math.Max(_radeonDriverReadback.HwMaxCoreLo, _radeonGpu.Safety.MinCoreClockMHz);
            int absHi = Math.Min(_radeonDriverReadback.HwMaxCoreHi, _radeonGpu.Safety.HardMaxCoreClockMHz);
            return absLo <= absHi ? absLo : _radeonGpu.Safety.MinCoreClockMHz;
        }
    }
    public int RadeonSliderMaxCoreHi
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.HardMaxCoreClockMHz;
            if (_radeonDriverReadback.UsesCoreClockOffsetMHz)
            {
                int lo = Math.Max(Math.Min(_radeonDriverReadback.HwMaxCoreLo, _radeonDriverReadback.HwMaxCoreHi), -300);
                int hi = Math.Min(Math.Max(_radeonDriverReadback.HwMaxCoreLo, _radeonDriverReadback.HwMaxCoreHi), 300);
                return lo <= hi ? hi : 200;
            }
            int absLo = Math.Max(_radeonDriverReadback.HwMaxCoreLo, _radeonGpu.Safety.MinCoreClockMHz);
            int absHi = Math.Min(_radeonDriverReadback.HwMaxCoreHi, _radeonGpu.Safety.HardMaxCoreClockMHz);
            return absLo <= absHi ? absHi : _radeonGpu.Safety.HardMaxCoreClockMHz;
        }
    }
    public int RadeonSliderVoltLo
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.MinSafeVoltageMv;
            if (_radeonGpu.Safety.UsesVoltageOffsetMv && !_radeonDriverReadback.UsesVoltageOffsetMvFromHw)
                return _radeonGpu.Safety.MinSafeVoltageMv;
            int lo = Math.Max(Math.Min(_radeonDriverReadback.HwVoltageLo, _radeonDriverReadback.HwVoltageHi), _radeonGpu.Safety.MinSafeVoltageMv);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwVoltageLo, _radeonDriverReadback.HwVoltageHi), _radeonGpu.Safety.MaxSafeVoltageMv);
            return lo <= hi ? lo : _radeonGpu.Safety.MinSafeVoltageMv;
        }
    }
    public int RadeonSliderVoltHi
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.MaxSafeVoltageMv;
            if (_radeonGpu.Safety.UsesVoltageOffsetMv && !_radeonDriverReadback.UsesVoltageOffsetMvFromHw)
                return _radeonGpu.Safety.MaxSafeVoltageMv;
            int lo = Math.Max(Math.Min(_radeonDriverReadback.HwVoltageLo, _radeonDriverReadback.HwVoltageHi), _radeonGpu.Safety.MinSafeVoltageMv);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwVoltageLo, _radeonDriverReadback.HwVoltageHi), _radeonGpu.Safety.MaxSafeVoltageMv);
            return lo <= hi ? hi : _radeonGpu.Safety.MaxSafeVoltageMv;
        }
    }
    public int RadeonSliderVramLo
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return 1500;
            int lo = Math.Min(_radeonDriverReadback.HwVramLo, _radeonDriverReadback.HwVramHi);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwVramLo, _radeonDriverReadback.HwVramHi), _radeonGpu.Safety.HardMaxVramClockMHz);
            return lo <= hi ? lo : Math.Min(1500, _radeonGpu.Safety.HardMaxVramClockMHz);
        }
    }
    public int RadeonSliderVramHi
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.HardMaxVramClockMHz;
            int lo = Math.Min(_radeonDriverReadback.HwVramLo, _radeonDriverReadback.HwVramHi);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwVramLo, _radeonDriverReadback.HwVramHi), _radeonGpu.Safety.HardMaxVramClockMHz);
            return lo <= hi ? hi : _radeonGpu.Safety.HardMaxVramClockMHz;
        }
    }
    public int RadeonSliderPowerLo
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.MinPowerLimitPct;
            int lo = Math.Max(Math.Min(_radeonDriverReadback.HwPowerLimitLo, _radeonDriverReadback.HwPowerLimitHi), _radeonGpu.Safety.MinPowerLimitPct);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwPowerLimitLo, _radeonDriverReadback.HwPowerLimitHi), _radeonGpu.Safety.MaxPowerLimitPct);
            return lo <= hi ? lo : _radeonGpu.Safety.MinPowerLimitPct;
        }
    }
    public int RadeonSliderPowerHi
    {
        get
        {
            if (!_radeonDriverReadback.IsAvailable) return _radeonGpu.Safety.MaxPowerLimitPct;
            int lo = Math.Max(Math.Min(_radeonDriverReadback.HwPowerLimitLo, _radeonDriverReadback.HwPowerLimitHi), _radeonGpu.Safety.MinPowerLimitPct);
            int hi = Math.Min(Math.Max(_radeonDriverReadback.HwPowerLimitLo, _radeonDriverReadback.HwPowerLimitHi), _radeonGpu.Safety.MaxPowerLimitPct);
            return lo <= hi ? hi : _radeonGpu.Safety.MaxPowerLimitPct;
        }
    }
    public int RadeonSliderFanSpeedLo => _radeonDriverReadback.IsAvailable ? Math.Min(_radeonDriverReadback.HwFanSpeedLo, _radeonDriverReadback.HwFanSpeedHi) : 20;
    public int RadeonSliderFanSpeedHi => _radeonDriverReadback.IsAvailable ? Math.Max(_radeonDriverReadback.HwFanSpeedLo, _radeonDriverReadback.HwFanSpeedHi) : 100;

    public bool RadeonDisclaimerAccepted
    {
        get => _appSettings.RadeonLabDisclaimerAccepted;
        set
        {
            if (_appSettings.RadeonLabDisclaimerAccepted != value)
            {
                _appSettings.RadeonLabDisclaimerAccepted = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsRadeonLocked));
                OnPropertyChanged(nameof(IsRadeonUnlocked));
            }
        }
    }

    public bool IsRadeonLocked => !RadeonDisclaimerAccepted;
    public bool IsRadeonUnlocked => RadeonDisclaimerAccepted;
    public bool RadeonDisclaimerChecked { get => _radeonDisclaimerChecked; set { _radeonDisclaimerChecked = value; OnPropertyChanged(); } }

    public RadeonGpuInfo RadeonGpu { get => _radeonGpu; private set { _radeonGpu = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsRadeonGpuSupported)); OnPropertyChanged(nameof(IsRadeonGpuUnsupported)); OnPropertyChanged(nameof(RadeonVoltageLabel)); } }
    public bool IsRadeonGpuSupported => _radeonGpu.Safety.IsSupported;
    public bool IsRadeonGpuUnsupported => !_radeonGpu.Safety.IsSupported;
    public string RadeonVoltageLabel => _radeonGpu.Safety.UsesVoltageOffsetMv
        ? "Voltage Offset RDNA 4 (-mV)"
        : "Core Voltage Target (mV)";

    // --- NAMED GPU PROFILES (AMD RADEON — PERSISTED ATOMICALLY IN _gpu_radeon_profiles.json) ---
    private GpuProfileStoreService? _gpuProfileStore;
    private bool _suppressGpuPersist;
    private RadeonTuningProfile? _selectedRadeonSavedProfile;
    private string _newRadeonProfileName = "Gaming Custom";

    public ObservableCollection<RadeonTuningProfile> RadeonSavedProfiles { get; } = new();

    public RadeonTuningProfile? SelectedRadeonSavedProfile
    {
        get => _selectedRadeonSavedProfile;
        set
        {
            if (_selectedRadeonSavedProfile != value)
            {
                _selectedRadeonSavedProfile = value;
                OnPropertyChanged();
                if (value != null && !_suppressGpuPersist)
                {
                    LoadRadeonProfileIntoEditor(value, persistActive: true);
                }
            }
        }
    }

    public string NewRadeonProfileName
    {
        get => _newRadeonProfileName;
        set { _newRadeonProfileName = value; OnPropertyChanged(); }
    }

    public string RadeonVoltageTargetDisplay => RadeonDriverReadback.IsAvailable
        ? $"Target {RadeonDriverReadback.CoreVoltageMv} mV"
        : $"Target {RadeonVoltageMv} mV";

    public string RadeonVoltageLiveSubText => RadeonTelemetry.IsLiveData && RadeonTelemetry.CoreVoltageMv > 0
        ? (Loc.IsEnglish ? $"Live PMFW: {RadeonTelemetry.CoreVoltageMv} mV (V/F curve)" : $"Live PMFW: {RadeonTelemetry.CoreVoltageMv} mV (curva V/F)")
        : (Loc.IsEnglish ? "Dynamic RDNA V/F curve" : "Curva V/F dinamica RDNA");

    public RadeonGpuLiveTelemetry RadeonTelemetry
    {
        get => _radeonTelemetry;
        private set
        {
            _radeonTelemetry = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RadeonVoltageLiveSubText));
        }
    }
    public RadeonTuningProfile RadeonProfile { get => _radeonProfile; private set { _radeonProfile = value; OnPropertyChanged(); OnPropertyChanged(nameof(RadeonVoltageTargetDisplay)); RefreshRadeonXmlPreview(); } }
    public string RadeonStatusText { get => _radeonStatusText; private set { _radeonStatusText = value; OnPropertyChanged(); } }
    public string RadeonAdrenalinXmlPreview { get => _radeonAdrenalinXmlPreview; private set { _radeonAdrenalinXmlPreview = value; OnPropertyChanged(); } }
    public int RadeonMlSamples => (_radeonMlEngine?.State.LocalSamples ?? 0) + (_radeonMlEngine?.State.FleetSamples ?? 0);
    public string RadeonLearnedLimitsSummary => (_radeonMlEngine != null && IsRadeonGpuSupported)
        ? _radeonMlEngine.GetLearnedLimitsSummary(RadeonGpu)
        : "AI pronta.";

    // Editable Radeon tuning properties (strictly clamped via SafeClamp so inverted driver ranges can NEVER throw!)
    public int RadeonMinClockMHz { get => _radeonProfile.MinCoreClockMHz; set { int nv = RadeonGpuBridge.SafeClamp(value, RadeonSliderMinCoreLo, RadeonSliderMinCoreHi); if (_radeonProfile.MinCoreClockMHz == nv) return; _radeonProfile.MinCoreClockMHz = nv; OnPropertyChanged(); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public int RadeonMaxClockMHz { get => _radeonProfile.MaxCoreClockMHz; set { int nv = RadeonGpuBridge.SafeClamp(value, RadeonSliderMaxCoreLo, RadeonSliderMaxCoreHi); if (_radeonProfile.MaxCoreClockMHz == nv) return; _radeonProfile.MaxCoreClockMHz = nv; if (!_radeonDriverReadback.UsesCoreClockOffsetMHz && _radeonProfile.MinCoreClockMHz > _radeonProfile.MaxCoreClockMHz - 100) { _radeonProfile.MinCoreClockMHz = Math.Max(RadeonSliderMinCoreLo, _radeonProfile.MaxCoreClockMHz - 100); OnPropertyChanged(nameof(RadeonMinClockMHz)); } OnPropertyChanged(); OnPropertyChanged(nameof(RadeonSliderMinCoreHi)); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public int RadeonVoltageMv { get => _radeonProfile.CoreVoltageOrOffsetMv; set { int nv = RadeonGpuBridge.SafeClamp(value, RadeonSliderVoltLo, RadeonSliderVoltHi); if (_radeonProfile.CoreVoltageOrOffsetMv == nv) return; _radeonProfile.CoreVoltageOrOffsetMv = nv; OnPropertyChanged(); OnPropertyChanged(nameof(RadeonVoltageTargetDisplay)); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public int RadeonVramClockMHz { get => _radeonProfile.VramClockMHz; set { int nv = RadeonGpuBridge.SafeClamp(value, RadeonSliderVramLo, RadeonSliderVramHi); if (_radeonProfile.VramClockMHz == nv) return; _radeonProfile.VramClockMHz = nv; OnPropertyChanged(); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public bool RadeonVramFastTiming { get => _radeonProfile.VramFastTiming; set { if (_radeonProfile.VramFastTiming == value) return; _radeonProfile.VramFastTiming = value; OnPropertyChanged(); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public int RadeonPowerLimitPct { get => _radeonProfile.PowerLimitPercent; set { int nv = RadeonGpuBridge.SafeClamp(value, RadeonSliderPowerLo, RadeonSliderPowerHi); if (_radeonProfile.PowerLimitPercent == nv) return; _radeonProfile.PowerLimitPercent = nv; OnPropertyChanged(); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public bool RadeonZeroRpm { get => _radeonProfile.ZeroRpmEnabled; set { if (_radeonProfile.ZeroRpmEnabled == value) return; _radeonProfile.ZeroRpmEnabled = value; OnPropertyChanged(); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public int RadeonMaxFanPct { get => _radeonProfile.MaxFanSpeedPercent; set { int nv = Math.Clamp(value, 55, 100); if (_radeonProfile.MaxFanSpeedPercent == nv) return; _radeonProfile.MaxFanSpeedPercent = nv; _radeonProfile.FanSpeedsPct[4] = _radeonProfile.MaxFanSpeedPercent; OnPropertyChanged(); OnPropertyChanged(nameof(FanSpeed5)); RadeonFanCurveChanged?.Invoke(this, EventArgs.Empty); RefreshRadeonXmlPreview(); PersistRadeonProfile(); } }
    public bool RadeonCustomFanCurveEnabled { get => _radeonProfile.CustomFanCurveEnabled; set { if (_radeonProfile.CustomFanCurveEnabled == value) return; _radeonProfile.CustomFanCurveEnabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(RadeonFanModeSummary)); RadeonFanCurveChanged?.Invoke(this, EventArgs.Empty); PersistRadeonProfile(); } }
    public bool RadeonFixedFanEnabled
    {
        get => _radeonProfile.FixedFanSpeedEnabled;
        set
        {
            if (_radeonProfile.FixedFanSpeedEnabled != value)
            {
                _radeonProfile.FixedFanSpeedEnabled = value;
                if (value) _radeonProfile.ZeroRpmEnabled = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RadeonZeroRpm));
                OnPropertyChanged(nameof(RadeonFanModeSummary));
                RadeonFanCurveChanged?.Invoke(this, EventArgs.Empty);
                RefreshRadeonXmlPreview();
                PersistRadeonProfile();
            }
        }
    }

    public int RadeonFixedFanPercent
    {
        get => _radeonProfile.FixedFanSpeedPercent;
        set
        {
            int clamped = RadeonGpuBridge.SafeClamp(value, RadeonSliderFanSpeedLo, RadeonSliderFanSpeedHi);
            if (_radeonProfile.FixedFanSpeedPercent == clamped) return;
            _radeonProfile.FixedFanSpeedPercent = clamped;
            if (!_suppressGpuPersist && !_radeonProfile.FixedFanSpeedEnabled)
            {
                _radeonProfile.FixedFanSpeedEnabled = true;
                _radeonProfile.ZeroRpmEnabled = false;
                OnPropertyChanged(nameof(RadeonFixedFanEnabled));
                OnPropertyChanged(nameof(RadeonZeroRpm));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(RadeonFanModeSummary));
            RadeonFanCurveChanged?.Invoke(this, EventArgs.Empty);
            RefreshRadeonXmlPreview();
            PersistRadeonProfile();
        }
    }

    public string RadeonFanModeSummary => _radeonProfile.FixedFanSpeedEnabled
        ? (Loc.IsEnglish
            ? $"🔒 Fixed Fan Speed: {_radeonProfile.FixedFanSpeedPercent}% (Zero-RPM disabled) — click 'Apply Live'"
            : $"🔒 Velocità Ventola Fissa: {_radeonProfile.FixedFanSpeedPercent}% (Zero-RPM disattivato) — premi 'Applica Live'")
        : (Loc.IsEnglish
            ? $"📈 Interactive 5-Point Fan Curve (drag handles on graph): P1 {_radeonProfile.FanTempsC[0]}°/{_radeonProfile.FanSpeedsPct[0]}% • P2 {_radeonProfile.FanTempsC[1]}°/{_radeonProfile.FanSpeedsPct[1]}% • P3 {_radeonProfile.FanTempsC[2]}°/{_radeonProfile.FanSpeedsPct[2]}% • P4 {_radeonProfile.FanTempsC[3]}°/{_radeonProfile.FanSpeedsPct[3]}% • P5 {_radeonProfile.FanTempsC[4]}°/{_radeonProfile.FanSpeedsPct[4]}%"
            : $"📈 Curva Interattiva 5 Punti (trascina i pallini sul grafico): P1 {_radeonProfile.FanTempsC[0]}°/{_radeonProfile.FanSpeedsPct[0]}% • P2 {_radeonProfile.FanTempsC[1]}°/{_radeonProfile.FanSpeedsPct[1]}% • P3 {_radeonProfile.FanTempsC[2]}°/{_radeonProfile.FanSpeedsPct[2]}% • P4 {_radeonProfile.FanTempsC[3]}°/{_radeonProfile.FanSpeedsPct[3]}% • P5 {_radeonProfile.FanTempsC[4]}°/{_radeonProfile.FanSpeedsPct[4]}%");

    // Public point setter called smoothly by direct-drag on the interactive Fan Curve Canvas!
    public void SetFanCurvePoint(int idx, int tempC, int speedPct)
    {
        if (idx < 0 || idx > 4) return;
        if (_radeonProfile.FixedFanSpeedEnabled)
        {
            _radeonProfile.FixedFanSpeedEnabled = false;
            OnPropertyChanged(nameof(RadeonFixedFanEnabled));
        }
        _radeonProfile.CustomFanCurveEnabled = true;
        OnPropertyChanged(nameof(RadeonCustomFanCurveEnabled));
        SetFanPoint(idx, tempC, speedPct);
    }

    // 5-Point Custom Fan Curve Properties (Temp °C x Fan Speed %)
    public int FanTemp1 { get => _radeonProfile.FanTempsC[0]; set { SetFanPoint(0, value, _radeonProfile.FanSpeedsPct[0]); } }
    public int FanTemp2 { get => _radeonProfile.FanTempsC[1]; set { SetFanPoint(1, value, _radeonProfile.FanSpeedsPct[1]); } }
    public int FanTemp3 { get => _radeonProfile.FanTempsC[2]; set { SetFanPoint(2, value, _radeonProfile.FanSpeedsPct[2]); } }
    public int FanTemp4 { get => _radeonProfile.FanTempsC[3]; set { SetFanPoint(3, value, _radeonProfile.FanSpeedsPct[3]); } }
    public int FanTemp5 { get => _radeonProfile.FanTempsC[4]; set { SetFanPoint(4, value, _radeonProfile.FanSpeedsPct[4]); } }
    public int FanSpeed1 { get => _radeonProfile.FanSpeedsPct[0]; set { SetFanPoint(0, _radeonProfile.FanTempsC[0], value); } }
    public int FanSpeed2 { get => _radeonProfile.FanSpeedsPct[1]; set { SetFanPoint(1, _radeonProfile.FanTempsC[1], value); } }
    public int FanSpeed3 { get => _radeonProfile.FanSpeedsPct[2]; set { SetFanPoint(2, _radeonProfile.FanTempsC[2], value); } }
    public int FanSpeed4 { get => _radeonProfile.FanSpeedsPct[3]; set { SetFanPoint(3, _radeonProfile.FanTempsC[3], value); } }
    public int FanSpeed5 { get => _radeonProfile.FanSpeedsPct[4]; set { SetFanPoint(4, _radeonProfile.FanTempsC[4], value); } }

    private void SetFanPoint(int idx, int tempC, int speedPct)
    {
        int loT = idx == 0 ? 25 : _radeonProfile.FanTempsC[idx - 1] + 2;
        int hiT = idx == 4 ? 98 : _radeonProfile.FanTempsC[idx + 1] - 2;
        _radeonProfile.FanTempsC[idx] = Math.Clamp(tempC, loT, Math.Max(loT, hiT));

        int loS = idx == 0 ? RadeonSliderFanSpeedLo : _radeonProfile.FanSpeedsPct[idx - 1];
        int hiS = idx == 4 ? RadeonSliderFanSpeedHi : _radeonProfile.FanSpeedsPct[idx + 1];
        _radeonProfile.FanSpeedsPct[idx] = Math.Clamp(speedPct, loS, Math.Max(loS, hiS));
        _radeonProfile.MaxFanSpeedPercent = _radeonProfile.FanSpeedsPct[4];

        RaiseFanCurvePropsChanged();
        PersistRadeonProfile();
    }

    public void ApplyRadeonFanPreset(string preset)
    {
        _radeonProfile.FixedFanSpeedEnabled = false;
        _radeonProfile.CustomFanCurveEnabled = true;
        if (preset == "Silenziosa")
        {
            _radeonProfile.ZeroRpmEnabled = true;
            _radeonProfile.FanTempsC = new[] { 40, 55, 70, 82, 92 };
            _radeonProfile.FanSpeedsPct = new[] { Math.Max(RadeonSliderFanSpeedLo, 25), 32, 42, 55, 68 };
        }
        else if (preset == "Gaming")
        {
            _radeonProfile.ZeroRpmEnabled = false;
            _radeonProfile.FanTempsC = new[] { 30, 45, 60, 72, 82 };
            _radeonProfile.FanSpeedsPct = new[] { Math.Max(RadeonSliderFanSpeedLo, 35), 48, 64, 80, 95 };
        }
        else // Bilanciata
        {
            _radeonProfile.ZeroRpmEnabled = true;
            _radeonProfile.FanTempsC = new[] { 35, 50, 65, 78, 88 };
            _radeonProfile.FanSpeedsPct = new[] { Math.Max(RadeonSliderFanSpeedLo, 28), 38, 52, 68, 82 };
        }
        _radeonProfile.MaxFanSpeedPercent = _radeonProfile.FanSpeedsPct[4];
        OnPropertyChanged(nameof(RadeonFixedFanEnabled));
        OnPropertyChanged(nameof(RadeonZeroRpm));
        OnPropertyChanged(nameof(RadeonCustomFanCurveEnabled));
        RaiseFanCurvePropsChanged();
        PersistRadeonProfile();
        RadeonStatusText = $"Curva ventole '{preset}' caricata e salvata (trascina i punti sul grafico o clicca 'Applica Live (ADLX)').";
    }

    private void RaiseFanCurvePropsChanged()
    {
        foreach (string p in new[] { nameof(FanTemp1), nameof(FanTemp2), nameof(FanTemp3), nameof(FanTemp4), nameof(FanTemp5), nameof(FanSpeed1), nameof(FanSpeed2), nameof(FanSpeed3), nameof(FanSpeed4), nameof(FanSpeed5), nameof(RadeonMaxFanPct), nameof(RadeonFanModeSummary) })
            OnPropertyChanged(p);
        RadeonFanCurveChanged?.Invoke(this, EventArgs.Empty);
        RefreshRadeonXmlPreview();
    }

    private void InitializeDramAndRadeonLabs()
    {
        _dramMlEngine = new DramMlEngine(_profileService.ProfilesDirectory);
        ReloadDramPresetsList();
        DetectPhysicalRamStickAndRecommendPreset(autoSelectPreset: true);

        _radeonBridge = new RadeonGpuBridge();
        _radeonMlEngine = new RadeonMlEngine(_profileService.ProfilesDirectory);
        _gpuProfileStore = new GpuProfileStoreService(_profileService.ProfilesDirectory);
        _suppressGpuPersist = true;
        try
        {
            RadeonGpu = _radeonBridge.DetectedGpu;
            RadeonTelemetry = _radeonBridge.ReadLiveTelemetry();
            RadeonDriverReadback = _radeonBridge.ReadDriverReadback();

            // Load named GPU profiles store (migrating any legacy SavedRadeonProfile cleanly)
            var store = _gpuProfileStore.LoadRadeonStore();
            bool hadDriverCrash = false;
            bool restoredSavedGpu = false;

            DateTime checkSince = _appSettings.LastRadeonProfileSavedUtc ?? DateTime.UtcNow.AddMinutes(-15);
            if (checkSince < DateTime.UtcNow.AddMinutes(-15)) checkSince = DateTime.UtcNow.AddMinutes(-15);
            if (_appSettings.SavedRadeonProfile != null || store.Profiles.Count > 0)
            {
                hadDriverCrash = RadeonStressAutoTuner.HasRecentDisplayTdr4101(checkSince);
            }

            if (store.Profiles.Count == 0)
            {
                var basePersonal = _appSettings.SavedRadeonProfile != null
                    ? CloneRadeonProfile(_appSettings.SavedRadeonProfile)
                    : _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu, RadeonDriverReadback);
                basePersonal.Name = "🎮 Profilo Personale";

                var quietProf = CloneRadeonProfile(basePersonal);
                quietProf.Name = "🌿 Silenzioso & Fresco";
                quietProf.PowerLimitPercent = Math.Max(RadeonSliderPowerLo, -5);
                quietProf.ZeroRpmEnabled = true;
                quietProf.CustomFanCurveEnabled = true;
                quietProf.FixedFanSpeedEnabled = false;
                quietProf.FanTempsC = new[] { 40, 55, 70, 82, 92 };
                quietProf.FanSpeedsPct = new[] { Math.Max(RadeonSliderFanSpeedLo, 25), 32, 42, 55, 68 };
                quietProf.MaxFanSpeedPercent = 68;

                var gamingProf = CloneRadeonProfile(basePersonal);
                gamingProf.Name = "🔥 Gaming Performance";
                gamingProf.ZeroRpmEnabled = false;
                gamingProf.CustomFanCurveEnabled = true;
                gamingProf.FixedFanSpeedEnabled = false;
                gamingProf.FanTempsC = new[] { 30, 45, 60, 72, 82 };
                gamingProf.FanSpeedsPct = new[] { Math.Max(RadeonSliderFanSpeedLo, 35), 48, 64, 80, 95 };
                gamingProf.MaxFanSpeedPercent = 95;

                store.Profiles.Add(basePersonal);
                store.Profiles.Add(quietProf);
                store.Profiles.Add(gamingProf);
                store.ActiveProfileName = basePersonal.Name;
                _gpuProfileStore.SaveRadeonStore(store);
            }

            RadeonSavedProfiles.Clear();
            foreach (var p in store.Profiles) RadeonSavedProfiles.Add(CloneRadeonProfile(p));

            var activeSaved = RadeonSavedProfiles.FirstOrDefault(p => p.Name.Equals(store.ActiveProfileName, StringComparison.OrdinalIgnoreCase))
                              ?? RadeonSavedProfiles.FirstOrDefault();

            if (hadDriverCrash)
            {
                _appSettings.SavedRadeonProfile = null;
                _appSettings.LastRadeonProfileSavedUtc = null;
                _settingsService.Save(_appSettings);
                RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu, RadeonDriverReadback);
                AppendLog("[Radeon GPU Lab] ⚠ Rilevato crash driver GPU (TDR 4101) nella sessione precedente: impostazioni GPU riportate a default per sicurezza.");
            }
            else if (activeSaved != null)
            {
                _selectedRadeonSavedProfile = activeSaved;
                OnPropertyChanged(nameof(SelectedRadeonSavedProfile));
                RadeonProfile = CloneRadeonProfile(activeSaved);
                restoredSavedGpu = true;
            }
            else if (_appSettings.SavedRadeonProfile != null)
            {
                RadeonProfile = CloneRadeonProfile(_appSettings.SavedRadeonProfile);
                restoredSavedGpu = true;
            }
            else
            {
                RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu, RadeonDriverReadback);
            }

            _crashGuard.ArmBaselineNow();
            // Clamp initial sliders cleanly inside real ADLX VBIOS limits (100% RDNA 4 offset-safe)!
            if (RadeonDriverReadback.IsAvailable)
            {
                RadeonProfile.VramClockMHz = RadeonGpuBridge.SafeClamp(RadeonProfile.VramClockMHz, RadeonSliderVramLo, RadeonSliderVramHi);
                RadeonProfile.CoreVoltageOrOffsetMv = RadeonGpuBridge.SafeClamp(RadeonProfile.CoreVoltageOrOffsetMv, RadeonSliderVoltLo, RadeonSliderVoltHi);
                RadeonProfile.MaxCoreClockMHz = RadeonGpuBridge.SafeClamp(RadeonProfile.MaxCoreClockMHz, RadeonSliderMaxCoreLo, RadeonSliderMaxCoreHi);
                RadeonProfile.MinCoreClockMHz = RadeonGpuBridge.SafeClamp(RadeonProfile.MinCoreClockMHz, RadeonSliderMinCoreLo, RadeonSliderMinCoreHi);
                RadeonProfile.PowerLimitPercent = RadeonGpuBridge.SafeClamp(RadeonProfile.PowerLimitPercent, RadeonSliderPowerLo, RadeonSliderPowerHi);
            }
            RadeonStatusText = hadDriverCrash
                ? "⚠ Crash driver GPU (TDR 4101) rilevato: impostazioni riportate a default di sicurezza."
                : (restoredSavedGpu
                    ? $"✓ Profilo GPU '{RadeonProfile.Name}' caricato (Core {RadeonProfile.MinCoreClockMHz}–{RadeonProfile.MaxCoreClockMHz} MHz @ {RadeonProfile.CoreVoltageOrOffsetMv} mV • VRAM {RadeonProfile.VramClockMHz} MHz • Zero-RPM {(RadeonProfile.ZeroRpmEnabled ? "ON" : "OFF")})."
                    : (RadeonDriverReadback.IsAvailable ? RadeonDriverReadback.Summary : RadeonGpu.CompatibilityNotice));
            AutoDetectSelectedGpuToolPath();
            RaiseRadeonProfileChanged();
        }
        catch (Exception ex)
        {
            _watchdog.Record("GPU_INIT", $"Radeon init fallback: {ex.GetType().Name}: {ex.Message}");
            RadeonProfile = new RadeonTuningProfile { Name = "Fallback Safe", MinCoreClockMHz = 0, MaxCoreClockMHz = 0, CoreVoltageOrOffsetMv = 0 };
            RadeonStatusText = $"⚠ Avvio GPU in modalità sicura (fallback): {ex.Message}";
            AppendLog($"[Radeon GPU Lab] {RadeonStatusText}");
        }
        finally
        {
            _suppressGpuPersist = false;
        }

        AppendLog($"[DRAM OC Lab] Caricati {DramPresets.Count} preset {(Capabilities.IsDdr5Platform ? "DDR5 (AM5 • VDIMM ≤ 1.40V)" : "DDR4 (AM4 • VDIMM ≤ 1.42V)")}.");
        if (DramStick.IsDetected) AppendLog($"[DRAM SPD] {DramStick.Summary}");
        AppendLog($"[Radeon GPU Lab] {RadeonGpu.CompatibilityNotice}");
        InitializeNvidiaCompareAndLoc();
        InitializeVramMonitor();
    }

    public void DetectPhysicalRamStickAndRecommendPreset(bool autoSelectPreset = true)
    {
        DramStick = _smuBridge.ReadDramStickIdentity(MemoryTimings);
        RefreshLiveAnchoredDramPresets(autoSelectSafe: autoSelectPreset && !_hasManualDramEdits);

        if (!_hasLoadedLiveDramPresetsOnce && DramStick.IsDetected && autoSelectPreset && !string.IsNullOrWhiteSpace(DramStick.RecommendedPresetId))
        {
            var match = DramPresets.FirstOrDefault(p => p.Id.Equals(DramStick.RecommendedPresetId, StringComparison.OrdinalIgnoreCase))
                     ?? DramPresetLibrary.GetAllPresets().FirstOrDefault(p => p.Id.Equals(DramStick.RecommendedPresetId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                if (!DramPresets.Any(p => p.Id == match.Id)) DramPresets.Insert(0, match);
                SelectedDramPreset = match;
            }
        }
        RefreshDramMlAndBiosPreview();
    }

    public void RefreshLiveAnchoredDramPresets(bool autoSelectSafe = false)
    {
        if (_dramMlEngine == null) return;
        var livePresets = DramPresetLibrary.BuildLiveAnchoredPresets(MemoryTimings, DramStick, Topology);
        if (livePresets.Count == 0) return;

        bool wasSelectedLive = SelectedDramPreset != null &&
                               (SelectedDramPreset.Id == "live_kit_safe_subtimings" || SelectedDramPreset.Id == "live_kit_balanced_gaming");
        string? prevId = SelectedDramPreset?.Id;

        for (int i = DramPresets.Count - 1; i >= 0; i--)
        {
            if (DramPresets[i].Id == "live_kit_safe_subtimings" || DramPresets[i].Id == "live_kit_balanced_gaming")
            {
                DramPresets.RemoveAt(i);
            }
        }

        for (int i = livePresets.Count - 1; i >= 0; i--)
        {
            DramPresets.Insert(0, livePresets[i]);
        }

        _hasLoadedLiveDramPresetsOnce = true;

        if (autoSelectSafe && !_hasManualDramEdits)
        {
            SelectedDramPreset = livePresets[0];
        }
        else if (wasSelectedLive && !string.IsNullOrWhiteSpace(prevId))
        {
            SelectedDramPreset = DramPresets.FirstOrDefault(p => p.Id == prevId) ?? livePresets[0];
        }
        else
        {
            RefreshDramMlAndBiosPreview();
        }
    }

    public void RecalculateDramFromLiveKit()
    {
        RefreshMemoryTimings();
        DramStick = _smuBridge.ReadDramStickIdentity(MemoryTimings);
        var livePresets = DramPresetLibrary.BuildLiveAnchoredPresets(MemoryTimings, DramStick, Topology);
        if (livePresets.Count == 0)
        {
            LastSmuActionBanner = "⚠ Timing IMC live non ancora disponibili (verifica PawnIO/SMU): selezionato il preset sicuro standard.";
            return;
        }
        HasManualDramEdits = false;
        RefreshLiveAnchoredDramPresets(autoSelectSafe: true);
        LoadManualEditorFromPreset(livePresets[0], markEdited: false);
        RefreshDramMlAndBiosPreview();
        LastSmuActionBanner = $"✓ Timing ricalcolati LIVE sul tuo kit ({MemoryTimings.SpeedDisplay} CL{MemoryTimings.Tcl}-{MemoryTimings.Trcdrd}-{MemoryTimings.Trp}-{MemoryTimings.Tras}, tRFC {MemoryTimings.Trfc} → {livePresets[0].Trfc}).";
        AppendLog($"[DRAM OC Lab] {LastSmuActionBanner}");
    }

    private void AutoDetectSelectedGpuToolPath()
    {
        string? detected = RadeonStressAutoTuner.AutoDetectExecutable(SelectedGpuToolKind);
        if (!string.IsNullOrEmpty(detected))
        {
            GpuToolExecutablePath = detected;
        }
        else if (SelectedGpuToolKind != GpuStressToolKind.CustomExecutable)
        {
            // Also check other supported tools automatically so user gets instant ready-to-run if any is installed
            foreach (var fallbackKind in new[] { GpuStressToolKind.UnigineSuperposition, GpuStressToolKind.FurMark2, GpuStressToolKind.UnigineHeaven })
            {
                string? fb = RadeonStressAutoTuner.AutoDetectExecutable(fallbackKind);
                if (!string.IsNullOrEmpty(fb))
                {
                    _selectedGpuToolKind = fallbackKind;
                    OnPropertyChanged(nameof(SelectedGpuToolKind));
                    GpuToolExecutablePath = fb;
                    return;
                }
            }
            GpuToolExecutablePath = string.Empty;
        }
    }

    public string GetSelectedGpuToolDownloadUrl()
    {
        var opt = RadeonStressAutoTuner.SupportedTools.FirstOrDefault(t => t.Kind == SelectedGpuToolKind);
        return opt?.OfficialDownloadUrl ?? "https://benchmark.unigine.com/superposition";
    }

    public void SyncRadeonFromDriverLive()
    {
        if (_radeonBridge == null || !IsRadeonGpuSupported) return;
        var rb = _radeonBridge.ReadDriverReadback();
        RadeonDriverReadback = rb;
        if (!rb.IsAvailable) return;

        _suppressGpuPersist = true;
        try
        {
            _radeonProfile.MinCoreClockMHz = rb.MinCoreClockMHz;
            _radeonProfile.MaxCoreClockMHz = rb.MaxCoreClockMHz;
            _radeonProfile.CoreVoltageOrOffsetMv = rb.CoreVoltageMv;
            _radeonProfile.VramClockMHz = rb.VramClockMHz;
            _radeonProfile.VramFastTiming = rb.VramFastTiming;
            _radeonProfile.PowerLimitPercent = rb.PowerLimitPercent;
            _radeonProfile.ZeroRpmEnabled = rb.ZeroRpmEnabled;
            if (rb.FanCurvePoints.Count >= 5)
            {
                for (int i = 0; i < 5; i++)
                {
                    _radeonProfile.FanTempsC[i] = rb.FanCurvePoints[i].TempC;
                    _radeonProfile.FanSpeedsPct[i] = rb.FanCurvePoints[i].FanPercent;
                }
                _radeonProfile.MaxFanSpeedPercent = _radeonProfile.FanSpeedsPct[4];
            }
            RaiseRadeonProfileChanged();
        }
        finally
        {
            _suppressGpuPersist = false;
        }
        PersistRadeonProfile();
        RadeonStatusText = "✓ Slider sincronizzati dai valori LIVE letti dal driver AMD ADLX e salvati nel profilo attivo.";
    }

    public SmuApplyResult ApplyRadeonProfileLive()
    {
        if (_radeonBridge == null || !IsRadeonGpuSupported)
        {
            return new SmuApplyResult { Success = false, Message = "Nessuna GPU AMD Radeon RX 6000–9000 supportata." };
        }
        var res = _radeonBridge.ApplyProfileLive(RadeonProfile);
        if (!res.Success)
        {
            _watchdog.RecordIssue("ERROR", "GPU_ADLX", "GPU_ADLX:APPLY_FAILED", $"ADLX Apply failed on {RadeonGpu.AdapterName}: {res.Message}", minIntervalSeconds: 30);
        }
        RadeonDriverReadback = _radeonBridge.LastDriverReadback;
        _crashGuard.ArmBaselineNow();
        PersistRadeonProfile();
        if (res.Success) RecordVerifiedRadeonSnapshot();
        RefreshPendingHardwareDiffs();
        RadeonStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Radeon GPU Lab] {res.Message}");
        return res;
    }

    public SmuApplyResult ResetRadeonToStockLive()
    {
        if (_radeonBridge == null || !IsRadeonGpuSupported)
        {
            return new SmuApplyResult { Success = false, Message = "Nessuna GPU AMD supportata." };
        }
        var res = _radeonBridge.ResetGpuToStockLive();
        RadeonDriverReadback = _radeonBridge.LastDriverReadback;
        if (RadeonDriverReadback.IsAvailable) SyncRadeonFromDriverLive();
        _appSettings.SavedRadeonProfile = null;
        _appSettings.LastRadeonProfileSavedUtc = null;
        _settingsService.Save(_appSettings);
        RadeonStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Radeon GPU Lab] {res.Message}");
        return res;
    }

    public void LoadRadeonProfileIntoEditor(RadeonTuningProfile prof, bool persistActive)
    {
        _suppressGpuPersist = true;
        try
        {
            RadeonProfile = CloneRadeonProfile(prof);
            RaiseRadeonProfileChanged();
            RadeonStatusText = $"✓ Profilo GPU '{prof.Name}' caricato (Core {RadeonProfile.MinCoreClockMHz}–{RadeonProfile.MaxCoreClockMHz} MHz @ {RadeonProfile.CoreVoltageOrOffsetMv} mV • Zero-RPM {(RadeonProfile.ZeroRpmEnabled ? "ON" : "OFF")}). Clicca 'Applica Live' per attivarlo sul driver.";
        }
        finally
        {
            _suppressGpuPersist = false;
        }
        if (persistActive) PersistRadeonProfile();
    }

    public void SaveCurrentRadeonProfileExplicit()
    {
        PersistRadeonProfile();
        RadeonStatusText = $"💾 Profilo GPU '{RadeonProfile.Name}' salvato su disco (Core {RadeonProfile.MinCoreClockMHz}–{RadeonProfile.MaxCoreClockMHz} MHz @ {RadeonProfile.CoreVoltageOrOffsetMv} mV • VRAM {RadeonProfile.VramClockMHz} MHz • Zero-RPM {(RadeonProfile.ZeroRpmEnabled ? "ON" : "OFF")}).";
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon GPU Lab] {RadeonStatusText}");
    }

    public void CreateNewRadeonSavedProfile(string? name)
    {
        string clean = string.IsNullOrWhiteSpace(name) ? $"GPU Profile {RadeonSavedProfiles.Count + 1}" : name.Trim();
        int idx = 2;
        string unique = clean;
        while (RadeonSavedProfiles.Any(p => p.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)))
        {
            unique = $"{clean} {idx++}";
        }

        var copy = CloneRadeonProfile(RadeonProfile);
        copy.Name = unique;
        RadeonProfile.Name = unique;
        _suppressGpuPersist = true;
        try
        {
            RadeonSavedProfiles.Add(copy);
            _selectedRadeonSavedProfile = copy;
            OnPropertyChanged(nameof(SelectedRadeonSavedProfile));
        }
        finally
        {
            _suppressGpuPersist = false;
        }
        PersistRadeonProfile();
        RadeonStatusText = $"✓ Nuovo profilo GPU '{unique}' creato e salvato!";
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon GPU Lab] {RadeonStatusText}");
    }

    public void DeleteSelectedRadeonSavedProfile()
    {
        if (SelectedRadeonSavedProfile == null || RadeonSavedProfiles.Count <= 1) return;
        string removedName = SelectedRadeonSavedProfile.Name;
        _suppressGpuPersist = true;
        try
        {
            RadeonSavedProfiles.Remove(SelectedRadeonSavedProfile);
            _selectedRadeonSavedProfile = RadeonSavedProfiles.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedRadeonSavedProfile));
            if (_selectedRadeonSavedProfile != null)
            {
                RadeonProfile = CloneRadeonProfile(_selectedRadeonSavedProfile);
                RaiseRadeonProfileChanged();
            }
        }
        finally
        {
            _suppressGpuPersist = false;
        }
        PersistRadeonProfile();
        RadeonStatusText = $"🗑 Profilo GPU '{removedName}' eliminato.";
    }

    private void PersistRadeonProfile()
    {
        if (_suppressGpuPersist || _isInitializing || _appSettings == null || _settingsService == null || _radeonProfile == null) return;
        RefreshPendingHardwareDiffs();
        var snap = CloneRadeonProfile(_radeonProfile);
        if (string.IsNullOrWhiteSpace(snap.Name)) snap.Name = "🎮 Profilo Personale";

        // Sync active profile back into the named GPU profiles list and write atomically to _gpu_radeon_profiles.json!
        if (_selectedRadeonSavedProfile != null)
        {
            int idx = RadeonSavedProfiles.IndexOf(_selectedRadeonSavedProfile);
            snap.Name = _selectedRadeonSavedProfile.Name;
            _radeonProfile.Name = snap.Name;
            if (idx >= 0)
            {
                _suppressGpuPersist = true;
                try
                {
                    RadeonSavedProfiles[idx] = CloneRadeonProfile(snap);
                    _selectedRadeonSavedProfile = RadeonSavedProfiles[idx];
                    OnPropertyChanged(nameof(SelectedRadeonSavedProfile));
                }
                finally { _suppressGpuPersist = false; }
            }
        }
        _gpuProfileStore?.SaveRadeonStore(new RadeonGpuProfileStore
        {
            ActiveProfileName = snap.Name,
            Profiles = RadeonSavedProfiles.Select(CloneRadeonProfile).ToList()
        });

        _appSettings.SavedRadeonProfile = snap;
        _appSettings.SavedRadeonGpuName = RadeonGpu?.AdapterName ?? string.Empty;
        _appSettings.LastRadeonProfileSavedUtc = DateTime.UtcNow;
        _settingsService.Save(_appSettings);
    }

    private void ResetRadeonProfileAfterSystemOrDriverCrash(string reason)
    {
        _appSettings.SavedRadeonProfile = null;
        _appSettings.LastRadeonProfileSavedUtc = null;
        _settingsService.Save(_appSettings);

        if (_radeonBridge != null && IsRadeonGpuSupported)
        {
            _radeonBridge.ResetGpuToStockLive();
            RadeonDriverReadback = _radeonBridge.LastDriverReadback;
            if (_radeonMlEngine != null)
            {
                RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu, RadeonDriverReadback);
            }
            RaiseRadeonProfileChanged();
            RadeonStatusText = $"⚠ {reason}: impostazioni GPU riportate a default di sicurezza.";
            AppendLog($"[Radeon GPU Lab] {RadeonStatusText}");
        }
    }

    private static RadeonTuningProfile CloneRadeonProfile(RadeonTuningProfile src) => new()
    {
        Name = src.Name,
        MinCoreClockMHz = src.MinCoreClockMHz,
        MaxCoreClockMHz = src.MaxCoreClockMHz,
        CoreVoltageOrOffsetMv = src.CoreVoltageOrOffsetMv,
        VramClockMHz = src.VramClockMHz,
        VramFastTiming = src.VramFastTiming,
        PowerLimitPercent = src.PowerLimitPercent,
        ZeroRpmEnabled = src.ZeroRpmEnabled,
        MaxFanSpeedPercent = src.MaxFanSpeedPercent,
        CustomFanCurveEnabled = src.CustomFanCurveEnabled,
        FixedFanSpeedEnabled = src.FixedFanSpeedEnabled,
        FixedFanSpeedPercent = src.FixedFanSpeedPercent,
        FanTempsC = (src.FanTempsC is { Length: 5 }) ? (int[])src.FanTempsC.Clone() : new[] { 35, 50, 65, 78, 88 },
        FanSpeedsPct = (src.FanSpeedsPct is { Length: 5 }) ? (int[])src.FanSpeedsPct.Clone() : new[] { 28, 38, 52, 68, 82 },
        UpdatedAtUtc = DateTime.UtcNow
    };

    public async Task RunRadeonLiveStressAndTrainAiAsync()
    {
        if (_radeonBridge == null || _radeonMlEngine == null || !CanRunRadeonTest) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.GpuTuning, "Radeon Live Stress", out var opLease, out string reject))
        {
            RadeonTestStatus = reject;
            return;
        }
        IsRadeonTestRunning = true;
        _radeonTestCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_radeonTestCts);
        using var leaseScope = opLease;
        AppendLog($"[Radeon GPU Lab] Avvio applicazione LIVE + test stabilità GPU ({GpuStressDurationSec}s) con addestramento AI automatico...");

        try
        {
            var res = await _radeonStressTuner.RunExternalGpuStressAsync(
                _radeonBridge,
                _radeonMlEngine,
                RadeonProfile,
                SelectedGpuToolKind,
                GpuToolExecutablePath,
                GpuStressDurationSec,
                msg => RadeonTestStatus = msg,
                _radeonTestCts.Token);

            RadeonTestStatus = res.Summary;
            RadeonStatusText = res.Summary;
            LastSmuActionBanner = res.Summary;
            OnPropertyChanged(nameof(RadeonMlSamples));
            OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));
            AppendLog($"[Radeon GPU Lab] {res.Summary}");
        }
        catch (OperationCanceledException)
        {
            RadeonTestStatus = "Test GPU annullato.";
        }
        finally
        {
            IsRadeonTestRunning = false;
            _radeonTestCts?.Dispose();
            _radeonTestCts = null;
        }
    }

    /// <summary>
    /// Fully automated RDNA 2/3/4 Undervolt Auto-Tuner:
    /// steps voltage down by -15 mV while stable via external GPU benchmark, auto-detects
    /// TDR 4101 / thermal abort / crash, backs off +20 mV, confirms stability, and trains Radeon AI automatically!
    /// </summary>
    public async Task RunRadeonAutoUndervoltTunerAsync()
    {
        if (_radeonBridge == null || _radeonMlEngine == null || !CanRunRadeonTest) return;
        if (string.IsNullOrWhiteSpace(GpuToolExecutablePath) || !File.Exists(GpuToolExecutablePath))
        {
            RadeonTestStatus = "Seleziona o scarica prima un tool esterno (Unigine Superposition, FurMark 2 o Heaven) per avviare l'Auto-Tuner GPU!";
            return;
        }

        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.GpuTuning, "Radeon Undervolt Auto-Tuner", out var opLease, out string reject))
        {
            RadeonTestStatus = reject;
            return;
        }

        IsRadeonTestRunning = true;
        _radeonTestCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_radeonTestCts);
        using var leaseScope = opLease;
        var env = RadeonGpu.Safety;
        // P1-12: Work strictly on CLONED trial profiles so user's saved profile is NEVER mutated mid-sweep!
        var origSnapshot = CloneRadeonProfile(RadeonProfile);
        int origVolt = origSnapshot.CoreVoltageOrOffsetMv;
        int? bestStableVolt = null; // NEVER assume initial voltage is certified before a real pass!
        int currentVolt = origVolt;
        int stepSec = Math.Clamp(GpuStressDurationSec, 20, 60);
        bool committedFinal = false;

        RadeonTuningProfile BuildVoltTrial(int mv)
        {
            var t = CloneRadeonProfile(origSnapshot);
            t.CoreVoltageOrOffsetMv = mv;
            return t;
        }

        AppendLog($"[Radeon Auto-Tuner] Avvio ricerca automatica undervolt su {RadeonGpu.AdapterName} (partenza {currentVolt} mV, step -15 mV su cloni sicuri)...");

        try
        {
            bool hitInstability = false;
            for (int step = 0; step < 6; step++)
            {
                _radeonTestCts.Token.ThrowIfCancellationRequested();
                RadeonTestStatus = $"Auto-Tuner GPU Step {step + 1}: test LIVE a {currentVolt} mV ({stepSec}s)...";

                var res = await _radeonStressTuner.RunExternalGpuStressAsync(
                    _radeonBridge,
                    _radeonMlEngine,
                    BuildVoltTrial(currentVolt),
                    SelectedGpuToolKind,
                    GpuToolExecutablePath,
                    stepSec,
                    msg => RadeonTestStatus = $"[Step {step + 1} @ {currentVolt} mV] {msg}",
                    _radeonTestCts.Token);

                OnPropertyChanged(nameof(RadeonMlSamples));
                OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));

                if (res.ToolFailedToLaunch)
                {
                    RadeonTestStatus = res.Summary;
                    RadeonStatusText = res.Summary;
                    AppendLog($"[Radeon Auto-Tuner] {res.Summary}");
                    return;
                }

                if (res.Passed)
                {
                    bestStableVolt = currentVolt;
                    int nextVolt = currentVolt - 15;
                    if (nextVolt < env.MinSafeVoltageMv)
                    {
                        break;
                    }
                    currentVolt = nextVolt;
                }
                else
                {
                    hitInstability = true;
                    break;
                }
            }

            if (!bestStableVolt.HasValue)
            {
                RadeonTestStatus = $"⚠ Auto-Tuner GPU inconcludente: nessuno step ha superato la verifica (fallito già a {currentVolt} mV) — ripristino profilo iniziale {origVolt} mV.";
                AppendLog($"[Radeon Auto-Tuner] {RadeonTestStatus}");
                return;
            }

            // P1-12: Re-test the final candidate with +30 mV Gaming margin BEFORE committing & persisting!
            int gamingSafeVolt = RadeonGpuBridge.SafeClamp(bestStableVolt.Value + 30, RadeonSliderVoltLo, RadeonSliderVoltHi);
            var finalTrial = BuildVoltTrial(gamingSafeVolt);
            RadeonTestStatus = $"🧪 Verifica finale candidato +{30} mV ({gamingSafeVolt} mV)...";
            var verifyFinal = await _radeonStressTuner.RunExternalGpuStressAsync(
                _radeonBridge,
                _radeonMlEngine,
                finalTrial,
                SelectedGpuToolKind,
                GpuToolExecutablePath,
                Math.Clamp(stepSec / 2, 15, 30),
                msg => RadeonTestStatus = $"[Verifica Finale @ {gamingSafeVolt} mV] {msg}",
                _radeonTestCts.Token);

            if (!verifyFinal.Passed)
            {
                RadeonTestStatus = $"⚠ Verifica finale a {gamingSafeVolt} mV non superata ({verifyFinal.Summary}) — profilo originale conservato.";
                AppendLog($"[Radeon Auto-Tuner] {RadeonTestStatus}");
                return;
            }

            var applySafe = _radeonBridge.ApplyProfileLive(finalTrial);
            RadeonDriverReadback = _radeonBridge.LastDriverReadback;
            if (!applySafe.Success)
            {
                RadeonTestStatus = $"⚠ Candidato {gamingSafeVolt} mV superato, ma applicazione ADLX finale non verificata ({applySafe.Message}) — profilo originale conservato.";
                AppendLog($"[Radeon Auto-Tuner] {RadeonTestStatus}");
                return;
            }

            // Commit & persist ONLY after final candidate passed AND ADLX confirmed!
            RadeonVoltageMv = gamingSafeVolt;
            committedFinal = true;
            _crashGuard.ArmBaselineNow();
            RadeonTestStatus = hitInstability
                ? $"🛡 Instabilità trovata a {currentVolt} mV → margine Gaming (+30 mV) verificato e applicato LIVE a {gamingSafeVolt} mV!"
                : $"✓ Auto-Tuner completato: candidato finale {gamingSafeVolt} mV verificato e applicato LIVE!";
            AppendLog($"[Radeon Auto-Tuner] {RadeonTestStatus}");
        }
        catch (OperationCanceledException)
        {
            RadeonTestStatus = "Auto-Tuner GPU annullato — ripristino stato originale in corso.";
        }
        finally
        {
            if (!committedFinal && _hwCoordinator.CurrentState is not (HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown))
            {
                var restoreRes = _radeonBridge.ApplyProfileLive(origSnapshot);
                RadeonDriverReadback = _radeonBridge.LastDriverReadback;
                if (!restoreRes.Success)
                {
                    RadeonTestStatus += $" [⚠ Ripristino profilo GPU originale non verificato: {restoreRes.Message}]";
                    AppendLog($"[Radeon Auto-Tuner] ⚠ Ripristino profilo originale fallito: {restoreRes.Message}");
                }
            }
            IsRadeonTestRunning = false;
            _radeonTestCts?.Dispose();
            _radeonTestCts = null;
        }
    }

    public void UnlockDramLab()
    {
        if (!DramDisclaimerChecked) return;
        DramDisclaimerAccepted = true;
        AppendLog("[DRAM OC Lab] Disclaimer accettato — sezione DRAM OC sbloccata.");
    }

    public void LockDramLab()
    {
        DramDisclaimerChecked = false;
        DramDisclaimerAccepted = false;
    }

    public void UnlockRadeonLab()
    {
        if (!RadeonDisclaimerChecked) return;
        RadeonDisclaimerAccepted = true;
        AppendLog("[Radeon GPU Lab] Disclaimer accettato — sezione AMD Radeon RX 6000–9000 sbloccata.");
    }

    public void LockRadeonLab()
    {
        RadeonDisclaimerChecked = false;
        RadeonDisclaimerAccepted = false;
    }

    private void ReloadDramPresetsList()
    {
        DramPresets.Clear();
        var livePresets = DramPresetLibrary.BuildLiveAnchoredPresets(MemoryTimings, DramStick, Topology);
        foreach (var lp in livePresets) DramPresets.Add(lp);
        if (livePresets.Count > 0) _hasLoadedLiveDramPresetsOnce = true;

        var list = ShowAllDramPlatforms
            ? DramPresetLibrary.GetAllPresets()
            : DramPresetLibrary.GetPresetsForPlatform(Capabilities.IsDdr5Platform);

        foreach (var p in list) DramPresets.Add(p);
        SelectedDramPreset = DramPresets.FirstOrDefault();
    }

    public void RefreshDramMlAndBiosPreview()
    {
        if (_dramMlEngine == null) return;
        var activeCfg = BuildActiveDramConfigPreset();
        DramMlPrediction = _dramMlEngine.Predict(activeCfg, MemoryTimings);
        DramBiosSheetPreview = DramPresetLibrary.GenerateDramBiosSheet(activeCfg, Topology, DramStick, MemoryTimings);
        DramRyzenMasterSheetPreview = DramPresetLibrary.GenerateRyzenMasterSheet(activeCfg, Topology, DramStick, MemoryTimings);
    }

    public void SelectAiCalibratedDramPreset()
    {
        if (_dramMlEngine == null) return;

        // Always solve from the ORIGINAL non-AI base preset (never stack AI-on-AI!)
        DramOcPreset sourcePreset = BuildActiveDramConfigPreset();
        if (DramMlEngine.IsAiCalibratedPreset(SelectedDramPreset))
        {
            string baseId = DramMlEngine.StripAiSuffixFromId(SelectedDramPreset!.Id);
            var original = DramPresets.FirstOrDefault(p => p.Id.Equals(baseId, StringComparison.OrdinalIgnoreCase))
                        ?? DramPresetLibrary.GetAllPresets().FirstOrDefault(p => p.Id.Equals(baseId, StringComparison.OrdinalIgnoreCase));
            if (original != null)
            {
                sourcePreset = original;
            }
            else
            {
                LastSmuActionBanner = $"✓ Profilo già alla predizione ottimale DRAM AI ({DramMlPrediction.PredictedStabilityPercent:F0}% stabilità).";
                return;
            }
        }

        var prediction = _dramMlEngine.Predict(sourcePreset, MemoryTimings);
        var aiPreset = prediction.RecommendedPreset;
        DramMlPrediction = prediction;

        // If the base preset itself is ALREADY optimal (no changes needed), just confirm without creating a duplicate!
        if (!DramMlEngine.IsAiCalibratedPreset(aiPreset))
        {
            HasManualDramEdits = false;
            LoadManualEditorFromPreset(aiPreset, markEdited: false);
            RefreshDramMlAndBiosPreview();
            LastSmuActionBanner = $"✓ Il preset '{aiPreset.Name}' è già ottimale secondo la DRAM AI ({prediction.PredictedStabilityPercent:F0}% stabilità).";
            return;
        }

        // Replace any existing AI-calibrated entry for this preset in-place (NEVER duplicate or stack!)
        int existingIdx = -1;
        for (int i = 0; i < DramPresets.Count; i++)
        {
            if (DramPresets[i].Id.Equals(aiPreset.Id, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0)
        {
            DramPresets[existingIdx] = aiPreset;
        }
        else
        {
            // Keep at most one AI optimal slot cleanly at the top (remove stale AI entries from other clicks if same base)
            DramPresets.Insert(0, aiPreset);
        }

        HasManualDramEdits = false;
        _selectedDramPreset = aiPreset;
        OnPropertyChanged(nameof(SelectedDramPreset));
        LoadManualEditorFromPreset(aiPreset, markEdited: false);
        RefreshDramMlAndBiosPreview();
        LastSmuActionBanner = $"✓ Predizione ottimale DRAM AI applicata: {aiPreset.CompactSummary} ({prediction.PredictedStabilityPercent:F0}% stabilità).";
        AppendLog($"[DRAM AI] Predizione ottimale unica: {aiPreset.CompactSummary}");
    }

    public async Task RunDramStabilityTestAsync()
    {
        if (!CanRunDramTest) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.MemoryTesting, "DRAM Stability Test", out var opLease, out string reject))
        {
            DramTestStatus = reject;
            return;
        }
        IsDramTestRunning = true;
        _dramTestCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_dramTestCts);
        using var leaseScope = opLease;
        AppendLog($"[DRAM OC Lab] Avvio test stabilità + benchmark banda/latenza DRAM ({DramTestDurationSec}s)...");

        // P1-24: Capture immutable DRAM preset snapshot AT TEST START so mid-test editor changes NEVER contaminate ML!
        var testedDramSnapshot = BuildActiveDramConfigPreset();

        try
        {
            var statusProg = new Progress<string>(msg => DramTestStatus = msg);
            var res = await _dramStabilityEngine.RunQuickVerifyAndBenchmarkAsync(
                DramTestDurationSec,
                msg => ((IProgress<string>)statusProg).Report(msg),
                _dramTestCts.Token,
                l3CacheMb: Topology.L3CacheMBTotal);

            LastDramTestResult = res;
            DramTestStatus = res.Summary;
            LastSmuActionBanner = res.Summary;
            AppendLog($"[DRAM OC Lab] {res.Summary}");

            if (_dramMlEngine != null && !_dramTestCts.IsCancellationRequested && res.PassesCompleted > 0)
            {
                _dramMlEngine.ObserveStabilityTest(testedDramSnapshot, res);
                RefreshDramMlAndBiosPreview();
            }
        }
        catch (OperationCanceledException)
        {
            DramTestStatus = "Test stabilità DRAM annullato.";
        }
        finally
        {
            IsDramTestRunning = false;
            _dramTestCts?.Dispose();
            _dramTestCts = null;
        }
    }

    public void ExportDramProfileJson(string path)
    {
        var activeCfg = BuildActiveDramConfigPreset();
        File.WriteAllText(path, JsonSerializer.Serialize(activeCfg, new JsonSerializerOptions { WriteIndented = true }));
        LastSmuActionBanner = $"Profilo DRAM salvato in {Path.GetFileName(path)}";
        AppendLog($"[DRAM OC Lab] Profilo esportato: {path}");
    }

    public (string JsonPath, string SheetPath, DramOcPreset SavedPreset) SaveActiveDramProfileAndSheet()
    {
        var cfg = BuildActiveDramConfigPreset();
        string dir = _profileService.ProfilesDirectory;
        Directory.CreateDirectory(dir);
        string jsonPath = Path.Combine(dir, "dram_profile_active.json");
        string sheetPath = Path.Combine(dir, "RyzenTuner_DRAM_BIOS_Sheet.txt");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(sheetPath, DramPresetLibrary.GenerateDramBiosSheet(cfg, Topology, DramStick, MemoryTimings));
        LastSmuActionBanner = $"✓ Profilo DRAM salvato ({cfg.TargetSpeedMtps} CL{cfg.Tcl}-{cfg.Trcdrd}-{cfg.Trp}-{cfg.Tras} @ {cfg.VdimmVolts:F2}V).";
        AppendLog($"[DRAM OC Lab] {LastSmuActionBanner}");
        return (jsonPath, sheetPath, cfg);
    }

    public (bool Success, string Message) RebootDirectlyToUefiBios()
    {
        try
        {
            SaveActiveDramProfileAndSheet();
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = SecurityHelper.ShutdownExePath,
                Arguments = "/r /fw /t 2 /c \"RyzenTuner: riavvio diretto nel BIOS UEFI per applicare i timing DRAM\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
            return (true, "Riavvio diretto nel BIOS UEFI avviato (2 secondi)...");
        }
        catch (Exception ex)
        {
            return (false, $"Impossibile avviare il riavvio UEFI (servono privilegi Amministratore): {ex.Message}");
        }
    }

    public void ApplyRadeonAiSweetSpot()
    {
        if (_radeonMlEngine == null || !IsRadeonGpuSupported) return;
        RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu, RadeonDriverReadback);
        RaiseRadeonProfileChanged();
        PersistRadeonProfile();
        RadeonStatusText = $"Profilo Gaming-Safe RDNA AI generato per {RadeonGpu.AdapterName}: Core {RadeonMinClockMHz}–{RadeonMaxClockMHz} MHz @ {RadeonVoltageMv} mV, VRAM {RadeonVramClockMHz} MHz (Fast Timing {(RadeonVramFastTiming ? "ON" : "OFF")}), PL {RadeonPowerLimitPct:+#;-#;0}% • {RadeonLearnedLimitsSummary}";
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon AI] {RadeonStatusText}");
    }

    public void RecordRadeonStabilityOutcome(bool stable)
    {
        if (_radeonMlEngine == null || !IsRadeonGpuSupported) return;
        double hot = RadeonTelemetry.HotspotTempC > 10 ? RadeonTelemetry.HotspotTempC : 75.0;
        _radeonMlEngine.ObserveGpuTest(RadeonGpu, RadeonProfile, stable, hot, RadeonDriverReadback);
        OnPropertyChanged(nameof(RadeonMlSamples));
        OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));

        if (!stable && _radeonBridge != null)
        {
            var (healed, details) = GameCrashGuardService.HealGpuProfileAfterTdr(RadeonProfile, RadeonGpu.Safety, RadeonDriverReadback);
            RadeonProfile = healed;
            _radeonBridge.ApplyProfileLive(healed);
            RadeonDriverReadback = _radeonBridge.LastDriverReadback;
            _crashGuard.ArmBaselineNow();
            RaiseRadeonProfileChanged();
            RadeonStatusText = $"✓ Crash memorizzato dalla Radeon AI! Limiti aggiornati ({RadeonLearnedLimitsSummary}) → Profilo ammorbidito: {details}";
        }
        else
        {
            RadeonStatusText = stable
                ? $"Feedback STABILE registrato nella Radeon AI ({RadeonLearnedLimitsSummary})!"
                : $"Feedback INSTABILE registrato nella Radeon AI ({RadeonLearnedLimitsSummary}).";
        }
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon AI] {RadeonStatusText}");
    }

    public void ResetRadeonLearnedLimits()
    {
        if (_radeonMlEngine == null || !IsRadeonGpuSupported) return;
        _radeonMlEngine.ResetLearnedLimits(RadeonGpu);
        OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));
        RadeonStatusText = $"Memoria crash AI azzerata per {RadeonGpu.AdapterName}. Limiti conservativi universali ripristinati.";
        AppendLog($"[Radeon AI] {RadeonStatusText}");
    }

    public void ExportRadeonAdrenalinXml(string path)
    {
        if (!IsRadeonGpuSupported) return;
        string xml = RadeonGpuBridge.ExportAdrenalinXml(RadeonProfile, RadeonGpu);
        File.WriteAllText(path, xml);
        RadeonStatusText = $"Profilo AMD Adrenalin (.xml) esportato in {Path.GetFileName(path)} — importalo in AMD Software: Adrenalin → Prestazioni → Ottimizzazione!";
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon GPU Lab] Esportato profilo Adrenalin XML: {path}");
    }

    private void RefreshRadeonXmlPreview()
    {
        if (!IsRadeonGpuSupported)
        {
            RadeonAdrenalinXmlPreview = "<!-- Modulo limitato esclusivamente a GPU AMD Radeon RX 6000 (RDNA 2), RX 7000 (RDNA 3) e RX 9000 (RDNA 4). -->";
            return;
        }
        RadeonAdrenalinXmlPreview = RadeonGpuBridge.ExportAdrenalinXml(RadeonProfile, RadeonGpu);
    }

    private void RaiseRadeonProfileChanged()
    {
        OnPropertyChanged(nameof(RadeonMinClockMHz));
        OnPropertyChanged(nameof(RadeonMaxClockMHz));
        OnPropertyChanged(nameof(RadeonVoltageMv));
        OnPropertyChanged(nameof(RadeonVramClockMHz));
        OnPropertyChanged(nameof(RadeonVramFastTiming));
        OnPropertyChanged(nameof(RadeonPowerLimitPct));
        OnPropertyChanged(nameof(RadeonZeroRpm));
        OnPropertyChanged(nameof(RadeonMaxFanPct));
        OnPropertyChanged(nameof(RadeonCustomFanCurveEnabled));
        OnPropertyChanged(nameof(RadeonFixedFanEnabled));
        OnPropertyChanged(nameof(RadeonFixedFanPercent));
        OnPropertyChanged(nameof(RadeonSliderMinCoreHi));
        RaiseFanCurvePropsChanged();
    }

    private void ApplyPrePolledGpuAndCrashGuard(
        RadeonGpuLiveTelemetry? polledRadeon,
        NvidiaGpuLiveTelemetry? polledNvidia,
        CrashGuardHealEvent? gpuHeal,
        int? failingCoreIdx)
    {
        _radeonTickCounter++;
        if (polledRadeon != null) RadeonTelemetry = polledRadeon;
        if (polledNvidia != null) NvidiaTelemetry = polledNvidia;

        if (gpuHeal?.HealedGpu == true && gpuHeal.HealedGpuProfile != null)
        {
            ResetRadeonProfileAfterSystemOrDriverCrash("Crash driver GPU (TDR 4101) in gioco");
            OnPropertyChanged(nameof(RadeonMlSamples));
            OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));
            GameCrashGuardStatus = gpuHeal.Summary + " • Impostazioni GPU salvate resettate a default.";
            LastSmuActionBanner = GameCrashGuardStatus;
            AppendLog(GameCrashGuardStatus);
            _watchdog.RecordIssue("ERROR", "GPU_TDR", "GPU_TDR:4101_RESET_DEFAULT", $"{RadeonGpu.AdapterName}: {GameCrashGuardStatus}", minIntervalSeconds: 30);
        }

        if (failingCoreIdx.HasValue)
        {
            HandleCrashGuardWheaCore(failingCoreIdx.Value);
        }
    }

    private void TickRadeonTelemetry()
    {
        _radeonTickCounter++;
        if (_radeonBridge != null && IsRadeonGpuSupported && (IsRadeonGpuView || IsEasyMode || _radeonTickCounter % 5 == 0))
        {
            RadeonTelemetry = _radeonBridge.ReadLiveTelemetry();
        }
        TickNvidiaTelemetry();

        // Universal Background Game Crash Guard (polls every 4 ticks when no exclusive operation is active via Coordinator — P0-04)
        if (GameCrashGuardEnabled && _radeonTickCounter % 4 == 0 && !_hwCoordinator.IsBusy && _hwCoordinator.CanRunBackgroundAutomation)
        {
            if (_radeonBridge != null && _radeonMlEngine != null && IsRadeonGpuSupported)
            {
                var gpuHeal = _crashGuard.PollGpuTdrAndHeal(_radeonBridge, _radeonMlEngine, RadeonProfile, RadeonTelemetry.HotspotTempC);
                if (gpuHeal != null)
                {
                    // P1-17: Single unified recovery per TDR event — clear saved profile & align UI without double-applying conflicting profiles!
                    _appSettings.SavedRadeonProfile = null;
                    _appSettings.LastRadeonProfileSavedUtc = null;
                    _settingsService.Save(_appSettings);
                    RadeonDriverReadback = _radeonBridge.LastDriverReadback;
                    if (RadeonDriverReadback.IsAvailable) SyncRadeonFromDriverLive();
                    OnPropertyChanged(nameof(RadeonMlSamples));
                    OnPropertyChanged(nameof(RadeonLearnedLimitsSummary));
                    GameCrashGuardStatus = gpuHeal.Summary + (gpuHeal.HealedGpu ? " • Profilo GPU salvato messo in quarantena/azzerato." : "");
                    LastSmuActionBanner = GameCrashGuardStatus;
                    AppendLog(GameCrashGuardStatus);
                    _watchdog.RecordIssue("ERROR", "GPU_TDR", "GPU_TDR:4101_RECOVERY", $"{RadeonGpu.AdapterName}: {GameCrashGuardStatus}", minIntervalSeconds: 30);
                }
            }

            int? failingCoreIdx = _crashGuard.PollNewCpuWheaCore(_wheaService, Topology);
            if (failingCoreIdx.HasValue)
            {
                HandleCrashGuardWheaCore(failingCoreIdx.Value);
            }
        }
    }

    private void HandleCrashGuardWheaCore(int failingCoreIdx)
    {
        string coreTag = failingCoreIdx >= 0 ? $"CORE_{failingCoreIdx}" : "UNMAPPED_BUS_OR_OC";
        _watchdog.RecordIssue("ERROR", "CPU_WHEA", $"CPU_WHEA:{coreTag}", $"WHEA detected ({coreTag}, mode={ActiveMode}) on {Safety.Codename}", minIntervalSeconds: 30);

        // P0-06: NEVER automatically increase voltage after a WHEA event, and NEVER modify unrelated profiles
        // or guess a core when failingCoreIdx < 0 (unmapped PCIe/RAM/bus WHEA)!
        if (failingCoreIdx < 0)
        {
            if (ActiveMode == OperatingMode.ManualAllCoreOc || HybridOcEnabled)
            {
                RevertToSafeStockInternal("GameCrashGuard:UnmappedWHEA");
            }
            string unmappedMsg = "🛡 Game Crash Guard: rilevato evento WHEA senza core identificato (possibile RAM/FCLK/PCIe). Nessun aumento automatico di tensione eseguito; OC manuale sospeso e riportato a Stock sicuro.";
            GameCrashGuardStatus = unmappedMsg;
            LastSmuActionBanner = unmappedMsg;
            AppendLog(unmappedMsg);
            return;
        }

        if (ActiveMode == OperatingMode.ManualAllCoreOc && Safety.SupportsManualAllCoreOc)
        {
            int oldFreq = ActiveManualFreqMHz;
            ActiveManualFreqMHz = Safety.ClampFrequencyMHz(oldFreq - 25);
            SaveCurrentProfile();
            if (_smuBridge.LiveSmuWriteReady)
            {
                _smuBridge.ApplySafeAllCoreOc(ActiveManualFreqMHz, ActiveManualVoltageV);
            }
            string msg = $"🛡 Game Crash Guard: WHEA su Core #{failingCoreIdx} durante Manual OC! Ridotta solo la frequenza {oldFreq} → {ActiveManualFreqMHz} MHz (tensione mantenuta invariata a {ActiveManualVoltageV:F3}V; rivalida prima di confermare).";
            GameCrashGuardStatus = msg;
            LastSmuActionBanner = msg;
            AppendLog(msg);
        }
        else if (failingCoreIdx >= 0)
        {
            var targetCore = Cores.FirstOrDefault(c => c.CoreIndex == failingCoreIdx);
            if (targetCore != null && targetCore.CurveOptimizerOffset < 0)
            {
                int oldCo = targetCore.CurveOptimizerOffset;
                int newCo = GameCrashGuardService.HealCpuCoreCoAfterWhea(oldCo, Safety);
                if (newCo != oldCo)
                {
                    targetCore.CurveOptimizerOffset = newCo;
                    targetCore.RecommendedCoOffset = newCo;
                    if (SelectedProfile != null) SelectedProfile.PerCoreCoOffsets[targetCore.CoreIndex] = newCo;
                    SaveCurrentProfile();
                    _mlEngine.ObserveCoreTest(Topology, targetCore.CoreIndex, oldCo, (int)Math.Round(targetCore.CurrentClockMHz), Safety.DefaultAllCoreVoltageV, false, true);
                    HealProfilesTableAfterCrash(isManualFreqCrash: false, crashedFreqMHz: 0, isIdleCoCrash: false, specificWheaCoreIndex: targetCore.CoreIndex);
                    if (_smuBridge.LiveSmuWriteReady)
                    {
                        _smuBridge.ApplyPerCoreCurveOptimizer(new Dictionary<int, int> { [targetCore.CoreIndex] = newCo });
                    }
                    string msg = $"🛡 Game Crash Guard: WHEA su Core #{targetCore.CoreIndex}! CO auto-stabilizzato {oldCo} → {newCo} (+4) e RyzenPilot AI aggiornata.";
                    GameCrashGuardStatus = msg;
                    LastSmuActionBanner = msg;
                    AppendLog(msg);
                }
            }
        }
        else
        {
            string msg = "🛡 Game Crash Guard: rilevato errore WHEA di sistema (PCIe/Bus/Memoria, nessun core specifico) — Core #0 preservato.";
            GameCrashGuardStatus = msg;
            AppendLog(msg);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // VRAM SPILLOVER MONITOR (PDH/DXGI) & PERFORMANCE-FIRST VRAM AUTO-TUNER (GPU LAB)
    // ═══════════════════════════════════════════════════════════════════════════════

    private VramSpilloverMonitorService? _vramSpilloverMonitor;
    private CancellationTokenSource? _vramEccCts;
    private VramSpilloverSnapshot _vramSpillover = new();
    private bool _isVramEccTuning;
    private string _vramEccStatus = "Pronto: avvia un benchmark 3D / gioco (es. Superposition), poi avvia il VRAM Performance-First Tuner (misura FPS ADLX + Hotspot/Core Clock e si ferma prima di errori ECC o throttling).";

    public VramSpilloverSnapshot VramSpillover
    {
        get => _vramSpillover;
        private set { _vramSpillover = value; OnPropertyChanged(); }
    }

    public bool IsVramEccTuning
    {
        get => _isVramEccTuning;
        private set { _isVramEccTuning = value; OnPropertyChanged(); NotifyAllOperationGuardsChanged(); }
    }

    public bool CanStartVramEccTuning => !IsAnyExclusiveOperationRunning && (IsRadeonGpuSupported || IsNvidiaGpuSupported);

    public string VramEccStatus
    {
        get => _vramEccStatus;
        private set { _vramEccStatus = value; OnPropertyChanged(); }
    }

    private void InitializeVramMonitor()
    {
        string? prefGpu = IsRadeonGpuSupported ? RadeonGpu.AdapterName : (IsNvidiaGpuSupported ? NvidiaGpu.AdapterName : null);
        _vramSpilloverMonitor = new VramSpilloverMonitorService(prefGpu);
        SampleVramSpillover();
    }

    private void SampleVramSpillover()
    {
        if (_vramSpilloverMonitor == null) return;
        var unifiedGpu = GetUnifiedLiveGpuTelemetry();
        double totalVramGB = IsRadeonGpuSupported ? RadeonGpu.VramTotalGB : (IsNvidiaGpuSupported ? NvidiaGpu.VramTotalGB : 0);
        VramSpillover = _vramSpilloverMonitor.Sample(unifiedGpu.VramUsedMB, totalVramGB, 0);
    }

    public async Task RunVramAntiEccAutoTunerAsync()
    {
        if (!CanStartVramEccTuning) return;
        if (!_hwCoordinator.TryBeginOperation(HardwareOperationState.GpuTuning, "VRAM Performance Auto-Tuner", out var opLease, out string reject))
        {
            VramEccStatus = reject;
            return;
        }

        _vramEccCts?.Cancel();
        _vramEccCts?.Dispose();
        _vramEccCts = new CancellationTokenSource();
        using var ctsReg = _hwCoordinator.RegisterCancellable(_vramEccCts);
        using var leaseScope = opLease;
        var ct = _vramEccCts.Token;
        IsVramEccTuning = true;

        try
        {
            VramEccStatus = "📏 Fase 0: rilevamento carico 3D live (FPS driver ADLX + Core Clock + Hotspot) per baseline VRAM Stock...";
            double SampleLive3DFps(out int coreClkOut, out double hotspotOut)
            {
                var gpu = GetUnifiedLiveGpuTelemetry();
                coreClkOut = gpu.CoreClockMHz;
                hotspotOut = gpu.HotspotTempC > 10 ? gpu.HotspotTempC : gpu.EdgeTempC;
                return gpu.CurrentFps >= 12 ? gpu.CurrentFps : 0;
            }

            async Task<(double AvgFps, int AvgCoreClk, double PeakHotspot)> MeasureStepFpsAsync(int seconds)
            {
                var fpsList = new List<double>();
                var clkList = new List<int>();
                double peakHot = 0;
                await Task.Delay(2000, ct);
                for (int s = 0; s < seconds; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(1000, ct);
                    double f = SampleLive3DFps(out int clk, out double hot);
                    if (f >= 12)
                    {
                        fpsList.Add(f);
                        if (clk > 200) clkList.Add(clk);
                        if (hot > peakHot) peakHot = hot;
                    }
                }
                return fpsList.Count >= 3
                    ? (fpsList.Average(), clkList.Count > 0 ? (int)Math.Round(clkList.Average()) : 0, peakHot)
                    : (0, 0, peakHot);
            }

            if (IsRadeonGpuSupported && _radeonBridge != null)
            {
                int floorVram = RadeonSliderVramLo;
                int ceilVram = RadeonSliderVramHi;
                int startVram = RadeonGpuBridge.SafeClamp(RadeonGpu.Safety.DefaultVramClockMHz, floorVram, ceilVram);
                var origSnapshot = CloneRadeonProfile(RadeonProfile);
                bool committedFinal = false;

                RadeonTuningProfile BuildTrial(int vramMHz, bool fastTiming)
                {
                    var trial = CloneRadeonProfile(origSnapshot);
                    trial.VramClockMHz = vramMHz;
                    trial.VramFastTiming = fastTiming;
                    return trial;
                }

                try
                {
                    var baseApply = _radeonBridge.ApplyProfileLive(BuildTrial(startVram, false));
                    if (!baseApply.Success)
                    {
                        VramEccStatus = $"⚠ Test VRAM interrotto: applicazione baseline non verificata ({baseApply.Message}).";
                        return;
                    }

                    var (baseFps, baseCoreClk, baseHot) = await MeasureStepFpsAsync(6);
                    if (baseFps < 12)
                    {
                        VramEccStatus = "⚠ Nessun carico 3D attivo rilevato (< 12 FPS driver): avvia prima un benchmark 3D (Superposition/FurMark) o un gioco e riprova!";
                        AppendLog($"[VRAM Tuner] {VramEccStatus}");
                        return;
                    }

                    var analyzer = new VramAntiEccAnalyzer(startVram, false, backoffStepMHz: 25);
                    analyzer.RecordBaseline(startVram, false, baseFps, baseCoreClk);
                    VramEccStatus = $"📏 Baseline Stock {startVram} MHz = {baseFps:F1} FPS (Core {baseCoreClk} MHz, Hotspot {baseHot:F0}°C). Inizio sweep +25 MHz...";
                    AppendLog($"[VRAM Tuner] {VramEccStatus}");

                    int safeBestVram = startVram;
                    bool safeBestFast = false;
                    bool stoppedForFaultOrConfound = false;
                    var testedRealClocks = new HashSet<int> { startVram };

                    for (int tryClk = startVram + 25; tryClk <= ceilVram; tryClk += 25)
                    {
                        ct.ThrowIfCancellationRequested();
                        var apply = _radeonBridge.ApplyProfileLive(BuildTrial(tryClk, false));
                        if (!apply.Success) { stoppedForFaultOrConfound = true; break; }

                        int actualVram = _radeonBridge.LastDriverReadback.HasVramReadback
                            ? _radeonBridge.LastDriverReadback.VramClockMHz
                            : -1;
                        if (actualVram <= 0 || !testedRealClocks.Add(actualVram))
                        {
                            AppendLog($"[VRAM Tuner] Step {tryClk} MHz saltato: readback driver assente o duplicato ({actualVram} MHz).");
                            break;
                        }

                        VramEccStatus = $"🧪 Test VRAM {actualVram} MHz (Fast Timing OFF) — misurazione FPS live + Core Clock/Hotspot...";
                        var (stepFps, stepCoreClk, stepHot) = await MeasureStepFpsAsync(6);
                        if (stepFps < 12)
                        {
                            stoppedForFaultOrConfound = true;
                            VramEccStatus = $"⚠ Carico 3D interrotto durante il test a {actualVram} MHz → ritorno al miglior step sicuro {safeBestVram} MHz.";
                            break;
                        }

                        var eval = analyzer.EvaluateStep(actualVram, false, stepFps, 0, floorVram, stepCoreClk, stepHot, requireLiveSensors: true);
                        VramEccStatus = eval.VerdictMessage;
                        AppendLog($"[VRAM Tuner] {eval.VerdictMessage}");
                        safeBestVram = eval.RecommendedSafeVramMHz;
                        safeBestFast = eval.RecommendedFastTiming;
                        if (eval.ShouldStop)
                        {
                            stoppedForFaultOrConfound = eval.EccRegressionDetected || !eval.PlateauReached;
                            break;
                        }
                    }

                    if (!ct.IsCancellationRequested && !stoppedForFaultOrConfound)
                    {
                        var ftApply = _radeonBridge.ApplyProfileLive(BuildTrial(safeBestVram, true));
                        if (ftApply.Success && _radeonBridge.LastDriverReadback.HasVramReadback)
                        {
                            int actualAppliedVram = _radeonBridge.LastDriverReadback.VramClockMHz;
                            VramEccStatus = $"🧪 Verifica Fast Timing ON a {actualAppliedVram} MHz...";
                            var (ftFps, ftCoreClk, ftHot) = await MeasureStepFpsAsync(6);
                            var policy = ConfigCatalogService.Hardware.AutoTunerPolicy;
                            bool stableTempAndClock = ftHot > 10 && ftHot < policy.VramThermalThrottleHotspotC &&
                                ftCoreClk >= 500 && (baseCoreClk < 500 || (baseCoreClk - ftCoreClk) < policy.VramCoreClockDropConfoundMHz);
                            if (stableTempAndClock && ftFps >= analyzer.BestFps * 1.005)
                            {
                                safeBestVram = actualAppliedVram;
                                safeBestFast = true;
                                VramEccStatus = $"🏆 Picco FPS VRAM verificato: {safeBestVram} MHz + Fast Timing ON ({ftFps:F1} FPS, +{((ftFps - baseFps) / baseFps) * 100.0:F1}% vs Stock).";
                            }
                            else
                            {
                                safeBestFast = false;
                                VramEccStatus = $"🏆 Picco FPS VRAM verificato: {safeBestVram} MHz (Fast Timing OFF • {analyzer.BestFps:F1} FPS, +{((analyzer.BestFps - baseFps) / baseFps) * 100.0:F1}% vs Stock).";
                            }
                        }
                    }

                    var finalApply = _radeonBridge.ApplyProfileLive(BuildTrial(safeBestVram, safeBestFast));
                    RadeonDriverReadback = _radeonBridge.LastDriverReadback;
                    if (finalApply.Success)
                    {
                        _suppressGpuPersist = true;
                        try
                        {
                            RadeonVramClockMHz = safeBestVram;
                            RadeonVramFastTiming = safeBestFast;
                        }
                        finally { _suppressGpuPersist = false; }
                        PersistRadeonProfile();
                        committedFinal = true;
                    }
                    else
                    {
                        VramEccStatus = $"⚠ Applicazione VRAM finale non verificata ({finalApply.Message}) — ripristino profilo precedente.";
                    }
                    LastSmuActionBanner = VramEccStatus;
                    AppendLog($"[VRAM Tuner] {VramEccStatus}");
                }
                finally
                {
                    if (!committedFinal)
                    {
                        var rbRes = _radeonBridge.ApplyProfileLive(origSnapshot);
                        RadeonDriverReadback = _radeonBridge.LastDriverReadback;
                        if (!rbRes.Success)
                        {
                            VramEccStatus += $" [⚠ Ripristino VRAM originale fallito: {rbRes.Message}]";
                            AppendLog($"[VRAM Tuner] ⚠ Ripristino profilo GPU originale fallito: {rbRes.Message}");
                        }
                    }
                }
            }
            else if (IsNvidiaGpuSupported && _nvidiaBridge != null)
            {
                int origOff = NvidiaVramOffsetMHz;
                int ceilOff = NvidiaVramOffsetHi;
                var origNv = CloneNvidiaProfile(NvidiaProfile);
                bool committedNv = false;

                NvidiaTuningProfile BuildNvTrial(int vramOff)
                {
                    var trial = CloneNvidiaProfile(origNv);
                    trial.VramClockOffsetMHz = vramOff;
                    return trial;
                }

                try
                {
                    if (!_nvidiaBridge.ApplyProfileLive(BuildNvTrial(0)).Success)
                    {
                        VramEccStatus = "⚠ Test NVIDIA VRAM interrotto: applicazione baseline 0 MHz non verificata.";
                        return;
                    }

                    var (baseFps, baseCoreClk, _) = await MeasureStepFpsAsync(6);
                    if (baseFps < 12)
                    {
                        VramEccStatus = "⚠ Nessun carico 3D attivo rilevato (< 12 FPS driver): avvia prima un benchmark 3D o usa lo slider VRAM in GPU Lab + HypeBoost A/B.";
                        return;
                    }

                    var analyzer = new VramAntiEccAnalyzer(0, false, backoffStepMHz: 100);
                    analyzer.RecordBaseline(0, false, baseFps, baseCoreClk);
                    int safeBestOff = 0;

                    for (int tryOff = 100; tryOff <= ceilOff; tryOff += 100)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_nvidiaBridge.ApplyProfileLive(BuildNvTrial(tryOff)).Success) break;

                        VramEccStatus = $"🧪 Test NVIDIA VRAM +{tryOff} MHz — misurazione FPS + Core Clock/Temp...";
                        var (stepFps, stepCoreClk, stepHot) = await MeasureStepFpsAsync(6);
                        if (stepFps < 12) break;

                        var eval = analyzer.EvaluateStep(tryOff, false, stepFps, 0, 0, stepCoreClk, stepHot);
                        VramEccStatus = eval.VerdictMessage;
                        AppendLog($"[NVIDIA VRAM Tuner] {eval.VerdictMessage}");
                        safeBestOff = eval.RecommendedSafeVramMHz;
                        if (eval.ShouldStop) break;
                    }

                    var finalNvApply = _nvidiaBridge.ApplyProfileLive(BuildNvTrial(safeBestOff));
                    if (finalNvApply.Success && finalNvApply.Status == HardwareApplyStatus.Verified)
                    {
                        NvidiaVramOffsetMHz = safeBestOff;
                        committedNv = true;
                        VramEccStatus = $"🏆 NVIDIA VRAM verificato: +{safeBestOff} MHz ({analyzer.BestFps:F1} FPS).";
                    }
                    else
                    {
                        VramEccStatus = $"⚠ Applicazione NVIDIA VRAM finale fallita/parziale ({finalNvApply.Message}) — ripristino offset originale +{origOff} MHz.";
                    }
                    LastSmuActionBanner = VramEccStatus;
                    AppendLog($"[NVIDIA VRAM Tuner] {VramEccStatus}");
                }
                finally
                {
                    if (!committedNv)
                    {
                        var rbNv = _nvidiaBridge.ApplyProfileLive(origNv);
                        if (!rbNv.Success)
                        {
                            VramEccStatus += $" [⚠ Ripristino NVIDIA VRAM originale fallito: {rbNv.Message}]";
                            AppendLog($"[NVIDIA VRAM Tuner] ⚠ Ripristino profilo originale fallito: {rbNv.Message}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            VramEccStatus = "Auto-Tuner VRAM Anti-ECC annullato dall'utente.";
        }
        catch (Exception ex)
        {
            VramEccStatus = $"Errore Auto-Tuner VRAM Anti-ECC: {ex.Message}";
            AppendLog($"[VRAM Anti-ECC] {VramEccStatus}");
        }
        finally
        {
            IsVramEccTuning = false;
        }
    }

    public void CancelVramAntiEccAutoTuner()
    {
        _vramEccCts?.Cancel();
    }

    private void DisposeDramAndRadeonLabs()
    {
        _vramEccCts?.Cancel();
        _vramEccCts?.Dispose();
        _vramSpilloverMonitor?.Dispose();
        _dramTestCts?.Cancel();
        _dramTestCts?.Dispose();
        _radeonTestCts?.Cancel();
        _radeonTestCts?.Dispose();
        _radeonBridge?.Dispose();
        DisposeNvidiaBridge();
    }
}
