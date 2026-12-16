using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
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
    private CancellationTokenSource? _radeonTestCts;
    private int _radeonTickCounter;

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
                RefreshDramMlAndBiosPreview();
            }
        }
    }

    public DramMlPrediction DramMlPrediction { get => _dramMlPrediction; private set { _dramMlPrediction = value; OnPropertyChanged(); } }
    public string DramBiosSheetPreview { get => _dramBiosSheetPreview; private set { _dramBiosSheetPreview = value; OnPropertyChanged(); } }
    public bool IsDramTestRunning { get => _isDramTestRunning; private set { _isDramTestRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanRunDramTest)); } }
    public bool CanRunDramTest => !IsDramTestRunning && !IsDiagnosticRunning && !IsAllCoreTuning && !IsPerCoreGamingOcRunning;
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
        private set { _isRadeonTestRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanRunRadeonTest)); }
    }

    public bool CanRunRadeonTest => IsRadeonGpuSupported && !IsRadeonTestRunning;
    public string RadeonTestStatus { get => _radeonTestStatus; private set { _radeonTestStatus = value; OnPropertyChanged(); } }

    // --- AMD RADEON GPU LAB STATE (EXCLUSIVELY RX 6000 / 7000 / 9000) ---
    private bool _radeonDisclaimerChecked;
    private RadeonGpuInfo _radeonGpu = new();
    private RadeonGpuLiveTelemetry _radeonTelemetry = new();
    private RadeonTuningProfile _radeonProfile = new();
    private string _radeonStatusText = "In attesa di inizializzazione modulo AMD Radeon RX 6000–9000.";
    private string _radeonAdrenalinXmlPreview = string.Empty;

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

    public RadeonGpuLiveTelemetry RadeonTelemetry { get => _radeonTelemetry; private set { _radeonTelemetry = value; OnPropertyChanged(); } }
    public RadeonTuningProfile RadeonProfile { get => _radeonProfile; private set { _radeonProfile = value; OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public string RadeonStatusText { get => _radeonStatusText; private set { _radeonStatusText = value; OnPropertyChanged(); } }
    public string RadeonAdrenalinXmlPreview { get => _radeonAdrenalinXmlPreview; private set { _radeonAdrenalinXmlPreview = value; OnPropertyChanged(); } }
    public int RadeonMlSamples => (_radeonMlEngine?.State.LocalSamples ?? 0) + (_radeonMlEngine?.State.FleetSamples ?? 0);

    // Editable Radeon tuning properties (strictly clamped to RDNA 2/3/4 safety envelope!)
    public int RadeonMinClockMHz { get => _radeonProfile.MinCoreClockMHz; set { _radeonProfile.MinCoreClockMHz = Math.Clamp(value, 500, Math.Max(500, _radeonProfile.MaxCoreClockMHz - 100)); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public int RadeonMaxClockMHz { get => _radeonProfile.MaxCoreClockMHz; set { _radeonProfile.MaxCoreClockMHz = Math.Clamp(value, _radeonGpu.Safety.MinCoreClockMHz, _radeonGpu.Safety.HardMaxCoreClockMHz); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public int RadeonVoltageMv { get => _radeonProfile.CoreVoltageOrOffsetMv; set { _radeonProfile.CoreVoltageOrOffsetMv = Math.Clamp(value, _radeonGpu.Safety.MinSafeVoltageMv, _radeonGpu.Safety.MaxSafeVoltageMv); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public int RadeonVramClockMHz { get => _radeonProfile.VramClockMHz; set { _radeonProfile.VramClockMHz = Math.Clamp(value, 1000, _radeonGpu.Safety.HardMaxVramClockMHz); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public bool RadeonVramFastTiming { get => _radeonProfile.VramFastTiming; set { _radeonProfile.VramFastTiming = value; OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public int RadeonPowerLimitPct { get => _radeonProfile.PowerLimitPercent; set { _radeonProfile.PowerLimitPercent = Math.Clamp(value, _radeonGpu.Safety.MinPowerLimitPct, _radeonGpu.Safety.MaxPowerLimitPct); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public bool RadeonZeroRpm { get => _radeonProfile.ZeroRpmEnabled; set { _radeonProfile.ZeroRpmEnabled = value; OnPropertyChanged(); RefreshRadeonXmlPreview(); } }
    public int RadeonMaxFanPct { get => _radeonProfile.MaxFanSpeedPercent; set { _radeonProfile.MaxFanSpeedPercent = Math.Clamp(value, 35, 100); OnPropertyChanged(); RefreshRadeonXmlPreview(); } }

    // --- IN-APP VISUAL GUIDE SCREENSHOTS ---
    public BitmapImage? GuideImgControlCenter => LoadGuideScreenshot("01_control_center.png");
    public BitmapImage? GuideImgAutoTuner => LoadGuideScreenshot("02_autotuner_co.png");
    public BitmapImage? GuideImgHybridOc => LoadGuideScreenshot("03_hybrid_manual_oc.png");
    public BitmapImage? GuideImgBenchmark => LoadGuideScreenshot("04_benchmark_grafici.png");
    public BitmapImage? GuideImgBios => LoadGuideScreenshot("05_bios_profili.png");
    public BitmapImage? GuideImgPawnIo => LoadGuideScreenshot("06_pawnio_power_whea.png");
    public BitmapImage? GuideImgAiCloud => LoadGuideScreenshot("07_ryzenpilot_ai_cloud.png");
    public BitmapImage? GuideImgEnthusiast => LoadGuideScreenshot("08b_enthusiast_lab.png");
    public BitmapImage? GuideImgDramLab => LoadGuideScreenshot("10_dram_oc_lab.png");
    public BitmapImage? GuideImgRadeonLab => LoadGuideScreenshot("11_radeon_gpu_lab.png");

    private static BitmapImage? LoadGuideScreenshot(string fileName)
    {
        try
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "docs", "screenshots", fileName),
                Path.Combine(AppContext.BaseDirectory, "..", "docs", "screenshots", fileName),
                Path.Combine(@"f:\src\RyzenTuner\docs\screenshots", fileName)
            };

            string? found = candidates.FirstOrDefault(File.Exists);
            if (found == null) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(Path.GetFullPath(found), UriKind.Absolute);
            bmp.DecodePixelWidth = 1040;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void InitializeDramAndRadeonLabs()
    {
        _dramMlEngine = new DramMlEngine(_profileService.ProfilesDirectory);
        ReloadDramPresetsList();
        DetectPhysicalRamStickAndRecommendPreset(autoSelectPreset: true);

        _radeonBridge = new RadeonGpuBridge();
        _radeonMlEngine = new RadeonMlEngine(_profileService.ProfilesDirectory);
        RadeonGpu = _radeonBridge.DetectedGpu;
        RadeonTelemetry = _radeonBridge.ReadLiveTelemetry();
        RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu);
        RadeonStatusText = RadeonGpu.CompatibilityNotice;
        AutoDetectSelectedGpuToolPath();
        RaiseRadeonProfileChanged();

        AppendLog($"[DRAM OC Lab] Caricati {DramPresets.Count} preset {(Capabilities.IsDdr5Platform ? "DDR5 (AM5 • VDIMM ≤ 1.40V)" : "DDR4 (AM4 • VDIMM ≤ 1.42V)")}.");
        if (DramStick.IsDetected) AppendLog($"[DRAM SPD] {DramStick.Summary}");
        AppendLog($"[Radeon GPU Lab] {RadeonGpu.CompatibilityNotice}");
    }

    public void DetectPhysicalRamStickAndRecommendPreset(bool autoSelectPreset = true)
    {
        DramStick = _smuBridge.ReadDramStickIdentity(MemoryTimings);
        if (DramStick.IsDetected && autoSelectPreset && !string.IsNullOrWhiteSpace(DramStick.RecommendedPresetId))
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

    public SmuApplyResult ApplyRadeonProfileLive()
    {
        if (_radeonBridge == null || !IsRadeonGpuSupported)
        {
            return new SmuApplyResult { Success = false, Message = "Nessuna GPU AMD Radeon RX 6000–9000 supportata." };
        }
        var res = _radeonBridge.ApplyProfileLive(RadeonProfile);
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
        RadeonStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[Radeon GPU Lab] {res.Message}");
        return res;
    }

    public async Task RunRadeonLiveStressAndTrainAiAsync()
    {
        if (_radeonBridge == null || _radeonMlEngine == null || !CanRunRadeonTest) return;
        IsRadeonTestRunning = true;
        _radeonTestCts = new CancellationTokenSource();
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

        IsRadeonTestRunning = true;
        _radeonTestCts = new CancellationTokenSource();
        var env = RadeonGpu.Safety;
        int bestStableVolt = RadeonVoltageMv;
        int currentVolt = RadeonVoltageMv;
        int stepSec = Math.Clamp(GpuStressDurationSec, 20, 60);

        AppendLog($"[Radeon Auto-Tuner] Avvio ricerca automatica undervolt su {RadeonGpu.AdapterName} (partenza {currentVolt} mV, step -15 mV)...");

        try
        {
            for (int step = 0; step < 6; step++)
            {
                _radeonTestCts.Token.ThrowIfCancellationRequested();
                RadeonVoltageMv = currentVolt;
                RadeonTestStatus = $"Auto-Tuner GPU Step {step + 1}: test LIVE a {currentVolt} mV ({stepSec}s)...";

                var res = await _radeonStressTuner.RunExternalGpuStressAsync(
                    _radeonBridge,
                    _radeonMlEngine,
                    RadeonProfile,
                    SelectedGpuToolKind,
                    GpuToolExecutablePath,
                    stepSec,
                    msg => RadeonTestStatus = $"[Step {step + 1} @ {currentVolt} mV] {msg}",
                    _radeonTestCts.Token);

                OnPropertyChanged(nameof(RadeonMlSamples));

                if (res.Passed)
                {
                    bestStableVolt = currentVolt;
                    int nextVolt = currentVolt - 15;
                    if (nextVolt < env.MinSafeVoltageMv)
                    {
                        RadeonTestStatus = $"✓ Auto-Tuner completato al pavimento sicuro: {bestStableVolt} mV stabile! (Radeon AI aggiornata automaticamente)";
                        break;
                    }
                    currentVolt = nextVolt;
                }
                else
                {
                    int safeBackoff = Math.Clamp(bestStableVolt + (step == 0 ? 20 : 15), env.MinSafeVoltageMv, env.MaxSafeVoltageMv);
                    RadeonVoltageMv = safeBackoff;
                    _radeonBridge.ApplyProfileLive(RadeonProfile);
                    RadeonTestStatus = $"Instabilità rilevata a {currentVolt} mV → backoff automatico a {safeBackoff} mV applicato LIVE e salvato! (Radeon AI aggiornata)";
                    AppendLog($"[Radeon Auto-Tuner] {RadeonTestStatus}");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            RadeonTestStatus = "Auto-Tuner GPU annullato.";
        }
        finally
        {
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
        var list = ShowAllDramPlatforms
            ? DramPresetLibrary.GetAllPresets()
            : DramPresetLibrary.GetPresetsForPlatform(Capabilities.IsDdr5Platform);

        foreach (var p in list) DramPresets.Add(p);
        SelectedDramPreset = DramPresets.FirstOrDefault();
    }

    public void RefreshDramMlAndBiosPreview()
    {
        if (SelectedDramPreset == null || _dramMlEngine == null) return;
        DramMlPrediction = _dramMlEngine.Predict(SelectedDramPreset, MemoryTimings);
        DramBiosSheetPreview = DramPresetLibrary.GenerateDramBiosSheet(SelectedDramPreset, Topology, DramStick);
    }

    public void SelectAiCalibratedDramPreset()
    {
        if (DramMlPrediction?.RecommendedPreset == null) return;
        var aiPreset = DramMlPrediction.RecommendedPreset;
        if (!DramPresets.Any(p => p.Id == aiPreset.Id))
        {
            DramPresets.Insert(0, aiPreset);
        }
        SelectedDramPreset = aiPreset;
        LastSmuActionBanner = $"Preset DRAM AI calibrato caricato: {aiPreset.Name}";
        AppendLog($"[DRAM AI] Caricato preset calibrato: {aiPreset.CompactSummary}");
    }

    public async Task RunDramStabilityTestAsync()
    {
        if (!CanRunDramTest) return;
        IsDramTestRunning = true;
        _dramTestCts = new CancellationTokenSource();
        AppendLog($"[DRAM OC Lab] Avvio test stabilità + benchmark banda/latenza DRAM ({DramTestDurationSec}s)...");

        try
        {
            var res = await _dramStabilityEngine.RunQuickVerifyAndBenchmarkAsync(
                DramTestDurationSec,
                msg => DramTestStatus = msg,
                _dramTestCts.Token);

            LastDramTestResult = res;
            DramTestStatus = res.Summary;
            LastSmuActionBanner = res.Summary;
            AppendLog($"[DRAM OC Lab] {res.Summary}");

            if (SelectedDramPreset != null && _dramMlEngine != null)
            {
                _dramMlEngine.ObserveStabilityTest(SelectedDramPreset, res);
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
        if (SelectedDramPreset == null) return;
        File.WriteAllText(path, JsonSerializer.Serialize(SelectedDramPreset, new JsonSerializerOptions { WriteIndented = true }));
        LastSmuActionBanner = $"Profilo DRAM salvato in {Path.GetFileName(path)}";
        AppendLog($"[DRAM OC Lab] Profilo esportato: {path}");
    }

    public void ApplyRadeonAiSweetSpot()
    {
        if (_radeonMlEngine == null || !IsRadeonGpuSupported) return;
        RadeonProfile = _radeonMlEngine.PredictSweetSpotProfile(RadeonGpu);
        RaiseRadeonProfileChanged();
        RadeonStatusText = $"Radeon AI Sweet-Spot generato per {RadeonGpu.AdapterName}: Max {RadeonMaxClockMHz} MHz @ {RadeonVoltageMv} mV, VRAM {RadeonVramClockMHz} MHz (Fast Timing {(RadeonVramFastTiming ? "ON" : "OFF")}), PL {RadeonPowerLimitPct:+#;-#;0}%.";
        LastSmuActionBanner = RadeonStatusText;
        AppendLog($"[Radeon AI] {RadeonStatusText}");
    }

    public void RecordRadeonStabilityOutcome(bool stable)
    {
        if (_radeonMlEngine == null || !IsRadeonGpuSupported) return;
        double hot = RadeonTelemetry.HotspotTempC > 10 ? RadeonTelemetry.HotspotTempC : 75.0;
        _radeonMlEngine.ObserveGpuTest(RadeonProfile, RadeonGpu.Safety, stable, hot);
        OnPropertyChanged(nameof(RadeonMlSamples));
        RadeonStatusText = stable
            ? $"Feedback STABILE registrato nella Radeon AI ({RadeonMlSamples} campioni) — profilo salvato!"
            : $"Feedback INSTABILE registrato nella Radeon AI: il prossimo Sweet-Spot sarà automaticamente più conservativo.";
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
        RefreshRadeonXmlPreview();
    }

    private void TickRadeonTelemetry()
    {
        _radeonTickCounter++;
        if (_radeonBridge != null && IsRadeonGpuSupported && (IsRadeonGpuView || _radeonTickCounter % 5 == 0))
        {
            RadeonTelemetry = _radeonBridge.ReadLiveTelemetry();
        }
    }

    private void DisposeDramAndRadeonLabs()
    {
        _dramTestCts?.Cancel();
        _dramTestCts?.Dispose();
        _radeonTestCts?.Cancel();
        _radeonTestCts?.Dispose();
        _radeonBridge?.Dispose();
    }
}
