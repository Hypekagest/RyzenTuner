using RyzenTuner.Models;
using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.29 — Unified NVIDIA GeForce (GTX 1000 Pascal -> RTX 5000 Blackwell) NVML+NVAPI Lab,
/// 1-Click Before vs After Tuning Compare, and Dynamic IT / EN UI Localization.
/// </summary>
public sealed partial class MainViewModel
{
    public LocalizationService Loc { get; } = new();

    private NvidiaGpuBridge? _nvidiaBridge;
    private NvidiaGpuInfo _nvidiaGpu = new();
    private NvidiaGpuLiveTelemetry _nvidiaTelemetry = new();
    private NvidiaTuningProfile _nvidiaProfile = new();
    private string _nvidiaStatusText = "Pronto: controllo diretto NVIDIA NVML (GTX 1000 → RTX 5000).";

    private BeforeAfterCompareService? _compareService;
    private BeforeAfterStorage _compareStorage = new();
    private TuningCompareReport _compareReport = new();
    private bool _isCompareMeasuring;

    // --- DYNAMIC IT / EN LANGUAGE ---
    public string UiLanguage => Loc.CurrentLanguage;
    public void ToggleUiLanguage()
    {
        string next = Loc.ToggleLanguage();
        _appSettings.UiLanguage = next;
        _settingsService.Save(_appSettings);
        OnPropertyChanged(nameof(UiLanguage));
        RefreshCompareReport();
        AppendLog($"[UI] Lingua interfaccia cambiata in {(next == "en" ? "English (EN)" : "Italiano (IT)")}.");
    }

    // --- NVIDIA GPU PROPERTIES ---
    public NvidiaGpuInfo NvidiaGpu
    {
        get => _nvidiaGpu;
        private set
        {
            _nvidiaGpu = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNvidiaGpuDetected));
            OnPropertyChanged(nameof(IsNvidiaGpuSupported));
            OnPropertyChanged(nameof(ShowNvidiaGpuWorkspace));
            OnPropertyChanged(nameof(ShowAnyGpuSupported));
            OnPropertyChanged(nameof(ShowUnsupportedGpuNotice));
            OnPropertyChanged(nameof(NvidiaCoreOffsetLo));
            OnPropertyChanged(nameof(NvidiaCoreOffsetHi));
            OnPropertyChanged(nameof(NvidiaVramOffsetLo));
            OnPropertyChanged(nameof(NvidiaVramOffsetHi));
            OnPropertyChanged(nameof(NvidiaPowerLimitLo));
            OnPropertyChanged(nameof(NvidiaPowerLimitHi));
            OnPropertyChanged(nameof(NvidiaMinLockHi));
            OnPropertyChanged(nameof(NvidiaSupportsLockedClocks));
        }
    }

    public bool IsNvidiaGpuDetected => _nvidiaGpu.IsNvmlAvailable;
    public bool IsNvidiaGpuSupported => _nvidiaGpu.IsNvmlAvailable && _nvidiaGpu.Safety.IsSupported;
    public bool ShowNvidiaGpuWorkspace => !IsRadeonGpuSupported && IsNvidiaGpuSupported;
    public bool ShowAnyGpuSupported => IsRadeonGpuSupported || IsNvidiaGpuSupported;
    public bool ShowUnsupportedGpuNotice => !IsRadeonGpuSupported && !IsNvidiaGpuSupported;

    public NvidiaGpuLiveTelemetry NvidiaTelemetry
    {
        get => _nvidiaTelemetry;
        private set { _nvidiaTelemetry = value; OnPropertyChanged(); }
    }

    public NvidiaTuningProfile NvidiaProfile
    {
        get => _nvidiaProfile;
        private set { _nvidiaProfile = value; OnPropertyChanged(); RaiseNvidiaProfileChanged(); }
    }

    public string NvidiaStatusText
    {
        get => _nvidiaStatusText;
        private set { _nvidiaStatusText = value; OnPropertyChanged(); }
    }

    public int NvidiaCoreOffsetLo => _nvidiaGpu.Safety.MinCoreOffsetMHz;
    public int NvidiaCoreOffsetHi => _nvidiaGpu.Safety.MaxCoreOffsetMHz;
    public int NvidiaVramOffsetLo => _nvidiaGpu.Safety.MinVramOffsetMHz;
    public int NvidiaVramOffsetHi => _nvidiaGpu.Safety.MaxVramOffsetMHz;
    public int NvidiaPowerLimitLo => _nvidiaGpu.Safety.MinPowerLimitPct;
    public int NvidiaPowerLimitHi => _nvidiaGpu.Safety.MaxPowerLimitPct;
    public int NvidiaMinLockHi => Math.Max(1400, (_nvidiaGpu.MaxStockBoostClockMHz > 1000 ? _nvidiaGpu.MaxStockBoostClockMHz : 2200) - 100);
    public bool NvidiaSupportsLockedClocks => _nvidiaGpu.Safety.SupportsLockedClocks;

    public int NvidiaCoreOffsetMHz
    {
        get => _nvidiaProfile.CoreClockOffsetMHz;
        set { _nvidiaProfile.CoreClockOffsetMHz = Math.Clamp(value, NvidiaCoreOffsetLo, NvidiaCoreOffsetHi); OnPropertyChanged(); PersistNvidiaProfile(); }
    }

    public int NvidiaVramOffsetMHz
    {
        get => _nvidiaProfile.VramClockOffsetMHz;
        set { _nvidiaProfile.VramClockOffsetMHz = Math.Clamp(value, NvidiaVramOffsetLo, NvidiaVramOffsetHi); OnPropertyChanged(); PersistNvidiaProfile(); }
    }

    public int NvidiaPowerLimitPct
    {
        get => _nvidiaProfile.PowerLimitPercent;
        set { _nvidiaProfile.PowerLimitPercent = Math.Clamp(value, NvidiaPowerLimitLo, NvidiaPowerLimitHi); OnPropertyChanged(); PersistNvidiaProfile(); }
    }

    public int NvidiaMinClockLockMHz
    {
        get => _nvidiaProfile.MinClockLockMHz;
        set
        {
            _nvidiaProfile.MinClockLockMHz = (!NvidiaSupportsLockedClocks || value <= 0) ? 0 : Math.Clamp(value, 600, NvidiaMinLockHi);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NvidiaMinLockLabel));
            PersistNvidiaProfile();
        }
    }

    public string NvidiaMinLockLabel => _nvidiaProfile.MinClockLockMHz > 0
        ? $"{_nvidiaProfile.MinClockLockMHz} MHz (Bloccato)"
        : "Auto (Dinamico)";

    public bool NvidiaFixedFanEnabled
    {
        get => _nvidiaProfile.FixedFanEnabled;
        set { _nvidiaProfile.FixedFanEnabled = value; OnPropertyChanged(); PersistNvidiaProfile(); }
    }

    public int NvidiaFixedFanPct
    {
        get => _nvidiaProfile.FixedFanPercent;
        set { _nvidiaProfile.FixedFanPercent = Math.Clamp(value, 40, 100); OnPropertyChanged(); PersistNvidiaProfile(); }
    }

    // --- UNIFIED ACTIVE GPU HELPERS (AMD RADEON OR NVIDIA GEFORCE) ---
    public string ActiveGpuName => IsRadeonGpuSupported
        ? RadeonGpu.AdapterName
        : (IsNvidiaGpuDetected ? NvidiaGpu.AdapterName : RadeonGpu.AdapterName);

    public bool HasAnyLiveGpuTelemetry =>
        (IsRadeonGpuSupported && RadeonTelemetry.IsLiveData) ||
        (IsNvidiaGpuDetected && NvidiaTelemetry.IsLiveData);

    public RadeonGpuLiveTelemetry GetUnifiedLiveGpuTelemetry()
    {
        if (IsRadeonGpuSupported && RadeonTelemetry.IsLiveData) return RadeonTelemetry;
        if (IsNvidiaGpuDetected && NvidiaTelemetry.IsLiveData) return NvidiaTelemetry.ToUnifiedGpuTelemetry();
        return RadeonTelemetry;
    }

    public int GetUnifiedGpuTargetMaxClockMHz()
    {
        if (IsRadeonGpuSupported) return RadeonProfile.MaxCoreClockMHz;
        if (IsNvidiaGpuDetected)
        {
            int baseBoost = NvidiaGpu.MaxStockBoostClockMHz > 1000 ? NvidiaGpu.MaxStockBoostClockMHz : 1900;
            return Math.Max(1400, baseBoost + Math.Max(0, NvidiaProfile.CoreClockOffsetMHz));
        }
        return 2400;
    }

    // --- BEFORE VS AFTER COMPARE ---
    public TuningCompareReport CompareReport
    {
        get => _compareReport;
        private set { _compareReport = value; OnPropertyChanged(); }
    }

    public bool IsCompareMeasuring
    {
        get => _isCompareMeasuring;
        private set { _isCompareMeasuring = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanMeasureCompare)); }
    }

    public bool CanMeasureCompare => !IsCompareMeasuring && !IsBenchmarkRunning;

    private void InitializeNvidiaCompareAndLoc()
    {
        // Restore persisted IT/EN language
        Loc.SetLanguage(_appSettings.UiLanguage);

        // Initialize Before vs After Compare
        _compareService = new BeforeAfterCompareService(_profileService.ProfilesDirectory);
        _compareStorage = _compareService.Load();
        RefreshCompareReport();

        // Initialize Native NVIDIA NVML + NVAPI Bridge (GTX 1000 -> RTX 5000)
        _nvidiaBridge = new NvidiaGpuBridge();
        NvidiaGpu = _nvidiaBridge.DetectedGpu;
        if (NvidiaGpu.IsNvmlAvailable)
        {
            NvidiaTelemetry = _nvidiaBridge.ReadLiveTelemetry();
            bool hadDriverCrash = false;
            bool restored = false;

            if (_appSettings.SavedNvidiaProfile != null &&
                (string.IsNullOrWhiteSpace(_appSettings.SavedNvidiaGpuName) ||
                 string.Equals(_appSettings.SavedNvidiaGpuName, NvidiaGpu.AdapterName, StringComparison.OrdinalIgnoreCase)))
            {
                DateTime since = _appSettings.LastNvidiaProfileSavedUtc ?? DateTime.UtcNow.AddMinutes(-15);
                if (since < DateTime.UtcNow.AddMinutes(-15)) since = DateTime.UtcNow.AddMinutes(-15);
                hadDriverCrash = RadeonStressAutoTuner.HasRecentDisplayTdr4101(since);

                if (hadDriverCrash)
                {
                    _appSettings.SavedNvidiaProfile = null;
                    _appSettings.LastNvidiaProfileSavedUtc = null;
                    _settingsService.Save(_appSettings);
                    NvidiaProfile = _nvidiaBridge.GetRecommendedGamingSafeProfile();
                    AppendLog("[NVIDIA GPU Lab] ⚠ Rilevato crash driver GPU (TDR 4101): impostazioni NVIDIA riportate a default.");
                }
                else
                {
                    NvidiaProfile = NvidiaGpuBridge.ClampProfile(_appSettings.SavedNvidiaProfile, NvidiaGpu.Safety, NvidiaGpu.MaxStockBoostClockMHz);
                    restored = true;
                }
            }
            else
            {
                NvidiaProfile = new NvidiaTuningProfile
                {
                    Name = "Stock Sicuro",
                    CoreClockOffsetMHz = 0,
                    VramClockOffsetMHz = 0,
                    PowerLimitPercent = 100,
                    MinClockLockMHz = 0,
                    FixedFanEnabled = false,
                    FixedFanPercent = 55
                };
            }

            NvidiaStatusText = hadDriverCrash
                ? "⚠ Crash driver GPU rilevato: profilo NVIDIA resettato in sicurezza."
                : (restored
                    ? $"✓ Impostazioni NVIDIA salvate ripristinate (Core {NvidiaProfile.CoreClockOffsetMHz:+#;-#;0} MHz • VRAM {NvidiaProfile.VramClockOffsetMHz:+#;-#;0} MHz • PL {NvidiaProfile.PowerLimitPercent}%)."
                    : NvidiaGpu.CompatibilityNotice);

            AppendLog($"[NVIDIA GPU Lab] {NvidiaGpu.CompatibilityNotice}");
        }
    }

    private void TickNvidiaTelemetry()
    {
        if (_nvidiaBridge == null || !IsNvidiaGpuDetected) return;
        if (IsRadeonGpuView || IsFpsAdvisorView || IsEasyMode || GamingOverlayEnabled || _radeonTickCounter % 3 == 0)
        {
            NvidiaTelemetry = _nvidiaBridge.ReadLiveTelemetry();
        }
    }

    private void PersistNvidiaProfile()
    {
        if (!IsNvidiaGpuSupported) return;
        _appSettings.SavedNvidiaProfile = NvidiaGpuBridge.ClampProfile(_nvidiaProfile, NvidiaGpu.Safety, NvidiaGpu.MaxStockBoostClockMHz);
        _appSettings.SavedNvidiaGpuName = NvidiaGpu.AdapterName;
        _appSettings.LastNvidiaProfileSavedUtc = DateTime.UtcNow;
        _settingsService.Save(_appSettings);
    }

    public SmuApplyResult ApplyNvidiaProfileLive()
    {
        if (_nvidiaBridge == null || !IsNvidiaGpuSupported)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = NvidiaGpu.CompatibilityNotice };
        }

        var res = _nvidiaBridge.ApplyProfileLive(NvidiaProfile);
        NvidiaTelemetry = _nvidiaBridge.ReadLiveTelemetry();
        NvidiaStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        PersistNvidiaProfile();
        AppendLog($"[NVIDIA GPU Lab] {res.Message}");
        return res;
    }

    public SmuApplyResult ResetNvidiaToStockLive()
    {
        if (_nvidiaBridge == null || !IsNvidiaGpuDetected)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = "Nessuna GPU NVIDIA attiva." };
        }

        var res = _nvidiaBridge.ResetToStockLive();
        NvidiaProfile = new NvidiaTuningProfile
        {
            Name = "Stock",
            CoreClockOffsetMHz = 0,
            VramClockOffsetMHz = 0,
            PowerLimitPercent = 100,
            MinClockLockMHz = 0,
            FixedFanEnabled = false,
            FixedFanPercent = 55
        };
        _appSettings.SavedNvidiaProfile = null;
        _appSettings.LastNvidiaProfileSavedUtc = null;
        _settingsService.Save(_appSettings);

        NvidiaTelemetry = _nvidiaBridge.ReadLiveTelemetry();
        NvidiaStatusText = res.Message;
        LastSmuActionBanner = res.Message;
        AppendLog($"[NVIDIA GPU Lab] {res.Message}");
        return res;
    }

    public void LoadNvidiaGamingSafePreset()
    {
        if (_nvidiaBridge == null || !IsNvidiaGpuSupported) return;
        NvidiaProfile = _nvidiaBridge.GetRecommendedGamingSafeProfile();
        PersistNvidiaProfile();
        NvidiaStatusText = $"🛡 Preset Gaming-Safe caricato per {NvidiaGpu.Safety.ArchitectureLabel}: Core {NvidiaProfile.CoreClockOffsetMHz:+#;-#;0} MHz • VRAM {NvidiaProfile.VramClockOffsetMHz:+#;-#;0} MHz • PL {NvidiaProfile.PowerLimitPercent}%. Clicca 'Applica Live'!";
    }

    public void ResetNvidiaProfileAfterSystemOrDriverCrash(string reason)
    {
        if (!IsNvidiaGpuDetected) return;
        _nvidiaBridge?.ResetToStockLive();
        _appSettings.SavedNvidiaProfile = null;
        _appSettings.LastNvidiaProfileSavedUtc = null;
        _settingsService.Save(_appSettings);
        NvidiaProfile = new NvidiaTuningProfile { Name = "Stock (Post-Crash)", PowerLimitPercent = 100, FixedFanPercent = 55 };
        NvidiaStatusText = $"⚠ {reason}: GPU NVIDIA riportata a Stock in sicurezza.";
    }

    private void RaiseNvidiaProfileChanged()
    {
        OnPropertyChanged(nameof(NvidiaCoreOffsetMHz));
        OnPropertyChanged(nameof(NvidiaVramOffsetMHz));
        OnPropertyChanged(nameof(NvidiaPowerLimitPct));
        OnPropertyChanged(nameof(NvidiaMinClockLockMHz));
        OnPropertyChanged(nameof(NvidiaMinLockLabel));
        OnPropertyChanged(nameof(NvidiaFixedFanEnabled));
        OnPropertyChanged(nameof(NvidiaFixedFanPct));
    }

    // --- 1-CLICK BEFORE VS AFTER COMPARE ACTIONS ---
    public async Task CaptureBeforeBaselineAsync() => await CaptureComparePointAsync(isBaseline: true);
    public async Task MeasureAfterCompareAsync() => await CaptureComparePointAsync(isBaseline: false);

    private async Task CaptureComparePointAsync(bool isBaseline)
    {
        if (IsCompareMeasuring) return;
        IsCompareMeasuring = true;
        try
        {
            EzStatusBanner = isBaseline
                ? (Loc.IsEnglish ? "📸 Capturing Baseline (2s quick CPU probe)..." : "📸 Acquisizione Baseline (test rapido 2s)...")
                : (Loc.IsEnglish ? "🚀 Measuring Tuned After state (2s probe)..." : "🚀 Misurazione stato Dopo il tuning (test rapido 2s)...");

            var bench = await _benchmarkService.RunBenchmarkAsync(ActiveProfileDisplay, 2, null, CancellationToken.None);
            var gpu = GetUnifiedLiveGpuTelemetry();

            var snap = new TuningCompareSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                Label = isBaseline ? "Baseline (Prima)" : "Dopo Tuning",
                ProfileName = ActiveProfileDisplay,
                CpuModel = Topology.ProcessorName,
                GpuModel = ActiveGpuName,
                CpuPeakClockMHz = Math.Round(PeakClockMHz, 0),
                CpuTempC = Math.Round(LiveTempValue, 1),
                CpuPowerW = Math.Round(_lastSensorsForEnthusiast?.PackagePowerWatts ?? 0, 1),
                GpuTempC = Math.Round(gpu.EdgeTempC, 1),
                GpuPowerW = Math.Round(gpu.BoardPowerWatts, 1),
                AverageFps = _lastFrametimeSnapshot.IsLive ? _lastFrametimeSnapshot.AverageFps : (SessionSummary.HasData ? SessionSummary.AvgFps : 0),
                OnePercentLowFps = _lastFrametimeSnapshot.IsLive ? _lastFrametimeSnapshot.OnePercentLowFps : (SessionSummary.HasData ? SessionSummary.AvgOnePercentLowFps : 0),
                BenchSingleCore = bench.SingleCoreScore,
                BenchMultiCore = bench.MultiCoreScore,
                AverageCoOffset = Cores.Count > 0 ? Math.Round(Cores.Average(c => c.CurveOptimizerOffset), 1) : 0
            };

            if (isBaseline)
            {
                _compareStorage.Baseline = snap;
                _compareStorage.After = null;
            }
            else
            {
                if (_compareStorage.Baseline == null) _compareStorage.Baseline = snap;
                else _compareStorage.After = snap;
            }

            _compareService?.Save(_compareStorage);
            RefreshCompareReport();
            EzStatusBanner = CompareReport.Headline;
            LastSmuActionBanner = CompareReport.Headline;
            AppendLog($"[Before vs After] {CompareReport.Headline}");
        }
        catch (Exception ex)
        {
            EzStatusBanner = $"Errore misurazione confronto: {ex.Message}";
        }
        finally
        {
            IsCompareMeasuring = false;
        }
    }

    public void ResetBeforeAfterCompare()
    {
        _compareStorage = new BeforeAfterStorage();
        _compareService?.Reset();
        RefreshCompareReport();
        EzStatusBanner = Loc.IsEnglish ? "Before vs After comparison cleared." : "Confronto Prima vs Dopo azzerato.";
    }

    private void RefreshCompareReport()
    {
        CompareReport = BeforeAfterCompareService.ComputeComparison(_compareStorage.Baseline, _compareStorage.After, Loc.IsEnglish);
    }

    private void DisposeNvidiaBridge()
    {
        _nvidiaBridge?.Dispose();
    }
}
