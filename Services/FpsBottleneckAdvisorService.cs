using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Universal real-time FPS &amp; Bottleneck Advisor + Deep System Gaming Audit (100% Zero-WinRing0).
/// Diagnoses why neither CPU total load nor GPU load reaches 100% across modern PC games,
/// reads real PCIe Resizable BAR / AMD SAM aperture (GPU-Z style via cfgmgr32.dll),
/// checks real FCLK:UCLK:MCLK 1:1 sync &amp; RAM sub-timings (tRFC/tFAW), records full match
/// telemetry sessions, and ONLY suggests actions that are actually suboptimal on the user's PC.
/// </summary>
public sealed class FpsBottleneckAdvisorService
{
    private static readonly int[] CommonFpsCaps = { 60, 75, 90, 100, 120, 144, 165, 180, 200, 240 };

    private static readonly HashSet<string> SafeBackgroundThrottleTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "brave",
        "discord", "spotify", "wallpaper32", "wallpaper64",
        "icue", "lghub_agent", "nzxt_cam", "armourycrate.usersessionhelper",
        "steamwebhelper", "epicwebhelper", "battle.net"
    };

    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint AllocLogConf = 0x00000002;
    private const uint ResTypeMem = 0x00000001;
    private const uint ResTypeMemLarge = 0x00000007;
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_First_Log_Conf(out IntPtr plcLogConf, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Next_Res_Des(out IntPtr prdResDes, IntPtr rdResDes, uint forResource, out uint pResourceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Res_Des_Data_Size(out uint pulSize, IntPtr rdResDes, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Res_Des_Data(IntPtr rdResDes, [Out] byte[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Log_Conf_Handle(IntPtr lcLogConf);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Res_Des_Handle(IntPtr rdResDes);

    private readonly Queue<double> _recentFpsWindow = new();
    private readonly List<LiveBottleneckSnapshot> _sessionSamples = new();
    private readonly object _sessionLock = new();
    private string _sessionGameName = string.Empty;

    public bool IsSessionRecording { get; private set; } = true;

    public void SetSessionRecording(bool enabled)
    {
        lock (_sessionLock) { IsSessionRecording = enabled; }
    }

    public void ResetSession()
    {
        lock (_sessionLock)
        {
            _sessionSamples.Clear();
            _sessionGameName = string.Empty;
        }
        _recentFpsWindow.Clear();
    }

    /// <summary>
    /// Classifies the exact real-time hardware bottleneck for the current 1-second telemetry tick,
    /// using verified hardware audit context so it NEVER suggests things that are already active/optimal.
    /// </summary>
    public LiveBottleneckSnapshot AnalyzeLiveTick(
        IReadOnlyList<CoreTelemetry> cores,
        double avgCpuLoadPct,
        ProTelemetrySnapshot proTelemetry,
        RadeonGpuLiveTelemetry gpuTelemetry,
        bool hasLiveGpuTelemetry,
        int gpuTargetMaxClockMHz,
        FrametimeSnapshot frametime,
        MemoryTimingsSnapshot ramTimings,
        double cpuTempC,
        double cpuSafeThermalLimitC,
        AdvisorSystemContext? sysContext = null)
    {
        sysContext ??= BuildFallbackContext(ramTimings);

        int hottestCoreIdx = 0;
        double hottestCoreLoad = 0;
        if (cores != null)
        {
            for (int i = 0; i < cores.Count; i++)
            {
                if (cores[i].LoadPercent > hottestCoreLoad)
                {
                    hottestCoreLoad = cores[i].LoadPercent;
                    hottestCoreIdx = cores[i].CoreIndex;
                }
            }
        }

        int gpuLoad = hasLiveGpuTelemetry ? Math.Clamp(gpuTelemetry.GpuLoadPercent, 0, 100) : 0;
        int gpuClock = hasLiveGpuTelemetry ? gpuTelemetry.CoreClockMHz : 0;
        int targetGpuMax = gpuTargetMaxClockMHz > 1000 ? gpuTargetMaxClockMHz : 2300;
        double fps = frametime.IsLive ? frametime.AverageFps : 0;
        double onePctLow = frametime.IsLive ? frametime.OnePercentLowFps : 0;
        string gameName = !string.IsNullOrWhiteSpace(frametime.ActiveProcessName) ? frametime.ActiveProcessName : "-";

        bool isGameActive = frametime.IsLive && frametime.IsGame3D && fps >= 15.0;
        if (!isGameActive && hasLiveGpuTelemetry && gpuLoad >= 30 && gpuClock >= 900)
        {
            isGameActive = true;
            if (gameName == "-") gameName = "App 3D attiva";
        }

        if (!isGameActive)
        {
            _recentFpsWindow.Clear();
            bool en = LocalizationService.IsEnglishGlobal;
            return new LiveBottleneckSnapshot
            {
                Category = BottleneckCategory.IdleNoGame,
                BadgeTitle = en ? "WAITING FOR 3D GAME" : "IN ATTESA GIOCO 3D",
                BadgeColorHex = "#8B95A5",
                DiagnosisLine = en
                    ? "No active 3D game right now. Launch a game: Advisor will automatically classify CPU, GPU, RAM and Clock bottlenecks in real time."
                    : "Nessun gioco 3D attivo al momento. Avvia un gioco: l'Advisor classificherà automaticamente CPU, GPU, RAM e Clock in tempo reale.",
                ImmediateActionHint = BuildIdleHint(sysContext),
                CpuAvgLoadPct = Math.Round(avgCpuLoadPct, 1),
                HottestCoreLoadPct = Math.Round(hottestCoreLoad, 1),
                HottestCoreIndex = hottestCoreIdx,
                GpuLoadPct = gpuLoad,
                GpuClockMHz = gpuClock,
                GpuTargetMaxClockMHz = targetGpuMax,
                ActiveGameName = "-",
                IsGamingActive = false
            };
        }

        if (fps >= 15.0)
        {
            _recentFpsWindow.Enqueue(fps);
            while (_recentFpsWindow.Count > 8) _recentFpsWindow.Dequeue();
        }

        bool isFpsCapped = DetectStableFpsCap(_recentFpsWindow, gpuLoad, hottestCoreLoad);
        bool cpuThermalThrottle = cpuTempC >= Math.Max(82.0, cpuSafeThermalLimitC - 2.0) || proTelemetry.ActiveLimiterLabel.Contains("TERMICO", StringComparison.OrdinalIgnoreCase);
        bool gpuThermalThrottle = hasLiveGpuTelemetry && (gpuTelemetry.HotspotTempC >= 98.0 || gpuTelemetry.EdgeTempC >= 88.0);
        bool cpuPowerOrStretchLimit = proTelemetry.ActiveLimiterLabel.Contains("PPT", StringComparison.OrdinalIgnoreCase)
            || proTelemetry.ActiveLimiterLabel.Contains("TDC", StringComparison.OrdinalIgnoreCase)
            || proTelemetry.ActiveLimiterLabel.Contains("EDC", StringComparison.OrdinalIgnoreCase)
            || proTelemetry.ActiveLimiterLabel.Contains("STRETCH", StringComparison.OrdinalIgnoreCase);

        LiveBottleneckSnapshot snap;

        if (cpuThermalThrottle || gpuThermalThrottle)
        {
            string who = gpuThermalThrottle ? $"GPU Hotspot {gpuTelemetry.HotspotTempC:F0}°C" : $"CPU Tctl {cpuTempC:F0}°C";
            snap = MakeSnap(BottleneckCategory.ThermalOrPowerThrottle, "THROTTLING TERMICO", "#E05D66",
                $"Rilevato taglio termico ({who}) durante '{gameName}' — frequenze ridotte per protezione.",
                "Aumenta la curva ventole GPU nel Radeon Lab o applica undervolt CO negativo / Curve Optimizer CPU.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (hasLiveGpuTelemetry && gpuLoad >= 93)
        {
            snap = MakeSnap(BottleneckCategory.GpuOptimalBound, "GPU BOUND — OTTIMALE (93–100%)", "#43C481",
                $"Stai sfruttando al massimo la GPU ({gpuLoad}% @ {gpuClock} MHz • Core #{hottestCoreIdx} {hottestCoreLoad:F0}% • {fps:F0} FPS).",
                "Bilanciamento perfetto: per altri FPS puoi attivare FSR / ridurre ombre/volumetrici o fare undervolt+OC GPU nel Radeon Lab.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (isFpsCapped)
        {
            snap = MakeSnap(BottleneckCategory.FpsCapOrVsync, "FPS CAP / V-SYNC / CHILL", "#56C2D6",
                $"FPS bloccati stabilmente intorno a {fps:F0} FPS (GPU {gpuLoad}%, Core max {hottestCoreLoad:F0}%): un limitatore software frena l'hardware.",
                "Controlla FPS Cap nel gioco, V-Sync, Radeon Chill o Frame Rate Target Control (FRTC) nei driver GPU.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (hottestCoreLoad >= 86.0 && (!hasLiveGpuTelemetry || gpuLoad < 92))
        {
            string hint = BuildContextAwareCpu1THint(sysContext);
            snap = MakeSnap(BottleneckCategory.CpuSingleThreadBound, "CPU SINGLE-THREAD BOUND", "#E5A93C",
                $"Core #{hottestCoreIdx} saturo al {hottestCoreLoad:F0}% (media CPU solo {avgCpuLoadPct:F0}%) mentre la GPU aspetta al {gpuLoad}% ({100 - gpuLoad}% inutilizzato)!",
                hint,
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (avgCpuLoadPct >= 82.0 || cpuPowerOrStretchLimit)
        {
            snap = MakeSnap(BottleneckCategory.CpuMultiCoreBound, $"CPU LIMITATA ({proTelemetry.ActiveLimiterLabel})", "#E5A93C",
                $"CPU al limite (media {avgCpuLoadPct:F0}%, stato {proTelemetry.ActiveLimiterLabel}) mentre la GPU è al {gpuLoad}%.",
                "Sblocca limiti PBO2 (PPT/TDC/EDC) o passa al profilo 'ALL (GAME)' e verifica che il Clock Stretching sia 0%.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (hasLiveGpuTelemetry && gpuLoad < 90 && gpuClock > 400 && (targetGpuMax - gpuClock) >= 280)
        {
            snap = MakeSnap(BottleneckCategory.GpuDownclockRdna, "DOWNCLOCK GPU (MIN CLOCK BASSO)", "#FF8C42",
                $"La GPU è al {gpuLoad}% ma il clock è sceso a {gpuClock} MHz (−{targetGpuMax - gpuClock} MHz dal target {targetGpuMax} MHz): tipico downclock in scenari misti.",
                "Premi il Fix 1-Click 'Blocca Min Clock GPU (Max − 100 MHz)' qui sotto per stabilizzare clock e 1% Low.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else
        {
            string hint = BuildContextAwareRamLatencyHint(sysContext, ramTimings);
            snap = MakeSnap(BottleneckCategory.RamLatencyBound, "STALL RAM / CACHE L3 / ENGINE", "#9E7CF0",
                $"Né CPU (Core max {hottestCoreLoad:F0}%, media {avgCpuLoadPct:F0}%) né GPU ({gpuLoad}%) sono al 100%: entrambi aspettano latenza RAM/L3 o thread engine.",
                hint,
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }

        lock (_sessionLock)
        {
            if (IsSessionRecording)
            {
                if (!string.IsNullOrWhiteSpace(gameName) && gameName != "-" && gameName != "App 3D attiva")
                    _sessionGameName = gameName;
                _sessionSamples.Add(snap);
                if (_sessionSamples.Count > 3600) _sessionSamples.RemoveAt(0);
            }
        }

        return snap;
    }

    /// <summary>
    /// Aggregates all recorded in-game samples into a post-match Bottleneck &amp; FPS report,
    /// filtering out any suggestion that is ALREADY optimal according to the live hardware audit.
    /// </summary>
    public GameSessionSummary BuildSessionSummary(AdvisorSystemContext? sysContext = null)
    {
        List<LiveBottleneckSnapshot> copy;
        string gameName;
        lock (_sessionLock)
        {
            copy = new List<LiveBottleneckSnapshot>(_sessionSamples);
            gameName = string.IsNullOrWhiteSpace(_sessionGameName) ? "Sessione 3D" : _sessionGameName;
        }

        if (copy.Count < 3)
        {
            return new GameSessionSummary { HasData = false };
        }

        int n = copy.Count;
        double pctGpuOpt = Math.Round(copy.Count(s => s.Category == BottleneckCategory.GpuOptimalBound) * 100.0 / n, 1);
        double pctCpu1T = Math.Round(copy.Count(s => s.Category == BottleneckCategory.CpuSingleThreadBound) * 100.0 / n, 1);
        double pctCpuMc = Math.Round(copy.Count(s => s.Category == BottleneckCategory.CpuMultiCoreBound) * 100.0 / n, 1);
        double pctRam = Math.Round(copy.Count(s => s.Category == BottleneckCategory.RamLatencyBound) * 100.0 / n, 1);
        double pctDown = Math.Round(copy.Count(s => s.Category == BottleneckCategory.GpuDownclockRdna) * 100.0 / n, 1);
        double pctCap = Math.Round(copy.Count(s => s.Category == BottleneckCategory.FpsCapOrVsync) * 100.0 / n, 1);
        double pctThm = Math.Round(copy.Count(s => s.Category == BottleneckCategory.ThermalOrPowerThrottle) * 100.0 / n, 1);

        var fpsList = copy.Where(s => s.CurrentFps >= 10).ToList();
        double avgFps = fpsList.Count > 0 ? Math.Round(fpsList.Average(s => s.CurrentFps), 1) : 0;
        double avg1Low = fpsList.Count > 0 ? Math.Round(fpsList.Average(s => s.OnePercentLowFps), 1) : 0;
        double avgGpu = Math.Round(copy.Average(s => s.GpuLoadPct), 1);
        double avgCpu = Math.Round(copy.Average(s => s.CpuAvgLoadPct), 1);
        double peak1T = Math.Round(copy.Max(s => s.HottestCoreLoadPct), 1);
        double avgGpuClk = Math.Round(copy.Average(s => s.GpuClockMHz), 0);

        var buckets = new (string Name, string Hex, double Pct)[]
        {
            ("GPU Ottimale (93–100%)", "#43C481", pctGpuOpt),
            ("CPU Single-Thread Bound", "#E5A93C", pctCpu1T),
            ("Stall RAM / Latenza / Engine", "#9E7CF0", pctRam),
            ("Downclock GPU", "#FF8C42", pctDown),
            ("CPU Multi-Core / Limiter", "#E5A93C", pctCpuMc),
            ("FPS Cap / V-Sync", "#56C2D6", pctCap),
            ("Throttling Termico", "#E05D66", pctThm)
        };
        var dom = buckets.OrderByDescending(b => b.Pct).First();

        var recs = new List<string>();
        if (pctCpu1T + pctCpuMc >= 25)
        {
            var actions = new List<string> { "applica profilo CPU 'ALL (GAME)' con CO negativo + Boost Override" };
            if (sysContext?.IsVbsEnabled == true) actions.Add("disattiva VBS/Integrità Memoria");
            if (sysContext?.HasSuboptimalGameConfig == true) actions.Add("applica il Fix 1-Click RendererWorkerCount");
            actions.Add("riduci la priorità delle app in background");
            recs.Add($"• CPU-Bound ({pctCpu1T + pctCpuMc:F0}% del match, picco singolo core {peak1T:F0}%): {string.Join(", ", actions)}.");
        }
        if (pctRam >= 25)
        {
            var actions = new List<string>();
            if (sysContext?.IsReBarEnabled == false) actions.Add("attiva SAM/Resizable BAR nel BIOS");
            if (sysContext?.IsRamSynced1To1 == false) actions.Add("riporta FCLK:UCLK:MCLK in sincronia 1:1 tramite il Fix 1-Click 'Ricalcola Timing RAM'");
            if (sysContext == null || sysContext.CanTightenSubTimings) actions.Add("premi 'Ricalcola Timing RAM (tRFC/tFAW)' per stringere i sub-timing");
            if (sysContext?.IsGpuMinClockLocked == false) actions.Add("blocca il Min Clock GPU (Max − 100 MHz)");

            if (actions.Count == 0)
            {
                string okFlags = BuildAlreadyOptimalSummary(sysContext);
                recs.Add($"• Stall RAM/Cache L3/Engine ({pctRam:F0}% del match, GPU media {avgGpu:F0}%): {okFlags} — il limite residuo è la dimensione della cache L3 o l'engine del gioco (puoi comunque ricalcolare timing più stretti nel DRAM OC Lab o alzare leggermente la scala di risoluzione per spostare il carico sulla GPU).");
            }
            else
            {
                recs.Add($"• Stall RAM/Cache L3 ({pctRam:F0}% del match, GPU media {avgGpu:F0}%): {string.Join("; ", actions)}.");
            }
        }
        if (pctDown >= 15)
            recs.Add($"• Downclock GPU ({pctDown:F0}% del match, clock medio {avgGpuClk:F0} MHz): usa il Fix 1-Click 'Blocca Min Clock GPU (Max − 100 MHz)' per stabilizzare 1% Low.");
        if (pctThm >= 10)
            recs.Add($"• Throttling termico ({pctThm:F0}%): aumenta la curva ventole o riduci tensione CPU/GPU.");
        if (pctCap >= 30)
            recs.Add($"• Limitatore FPS attivo ({pctCap:F0}%): se vuoi più FPS, controlla FPS Cap nel gioco, V-Sync e Radeon Chill.");
        if (recs.Count == 0)
            recs.Add($"Ottimo bilanciamento su '{gameName}': GPU sfruttata in media al {avgGpu:F0}% (media {avgFps:F0} FPS, 1% Low {avg1Low:F0} FPS).");

        string verdict = $"Su '{gameName}' ({n}s registrati): fattore dominante '{dom.Name}' ({dom.Pct:F0}%) • Media {avgFps:F0} FPS (1% Low {avg1Low:F0}) • GPU media {avgGpu:F0}% • CPU media {avgCpu:F0}% (picco 1T {peak1T:F0}%).";

        return new GameSessionSummary
        {
            HasData = true,
            GameName = gameName,
            SampleCount = n,
            PctGpuOptimal = pctGpuOpt,
            PctCpuSingleThread = pctCpu1T,
            PctCpuMultiOrLimiter = pctCpuMc,
            PctRamLatency = pctRam,
            PctGpuDownclock = pctDown,
            PctFpsCap = pctCap,
            PctThrottle = pctThm,
            AvgFps = avgFps,
            AvgOnePercentLowFps = avg1Low,
            AvgGpuLoadPct = avgGpu,
            AvgCpuLoadPct = avgCpu,
            PeakSingleCoreLoadPct = peak1T,
            AvgGpuClockMHz = avgGpuClk,
            DominantBottleneckTitle = $"{dom.Name} ({dom.Pct:F0}%)",
            DominantBottleneckColorHex = dom.Hex,
            ExecutiveVerdict = verdict,
            TopRecommendations = recs
        };
    }

    /// <summary>
    /// Runs a comprehensive, read-only Windows/BIOS/RAM/GPU audit (universal for all games) and returns
    /// both the UI audit items AND the verified AdvisorSystemContext used by the Live Bottleneck Analyzer.
    /// </summary>
    public List<SystemAuditCheckItem> RunSystemAudit(
        CpuTopologyInfo topology,
        RadeonGpuInfo radeonInfo,
        RadeonTuningProfile radeonProfile,
        MemoryTimingsSnapshot ramTimings,
        DramStickIdentity dramIdentity,
        IReadOnlyList<WindowsPowerPlan> powerPlans,
        out CodConfigAuditResult codAudit,
        out AdvisorSystemContext sysContext)
    {
        var items = new List<SystemAuditCheckItem>();

        // 1. AMD SAM / Resizable BAR (GPU-Z exact PCIe BAR aperture inspection via cfgmgr32.dll)
        bool en = LocalizationService.IsEnglishGlobal;
        var (rebarActive, barMB, rebarSource) = DetectResizableBarStatus();
        if (rebarActive == true)
        {
            string barText = barMB >= 1024
                ? (en ? $"Active (BAR {barMB} MB detected — {rebarSource})" : $"Attivo (BAR {barMB} MB rilevato — {rebarSource})")
                : (en ? $"Active ({rebarSource})" : $"Attivo ({rebarSource})");
            items.Add(new SystemAuditCheckItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = barText,
                EstimatedGainBadge = "OK",
                Explanation = en
                    ? "The CPU accesses the entire GPU VRAM directly through PCIe Large Memory Range."
                    : "La CPU accede direttamente all'intera VRAM della GPU tramite Large Memory Range PCIe.",
                ActionRecommendation = en
                    ? "Already active and working — no action required."
                    : "Già attivo e funzionante — nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }
        else if (rebarActive == false)
        {
            string barText = barMB > 0
                ? (en ? $"Disabled (BAR limited to {barMB} MB)" : $"Disattivo (BAR limitato a {barMB} MB)")
                : (en ? "Disabled (no PCIe Large Memory Range)" : "Disattivo (nessun Large Memory Range PCIe)");
            items.Add(new SystemAuditCheckItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = barText,
                EstimatedGainBadge = "+6%..+16% FPS",
                Explanation = en
                    ? "With Resizable BAR / SAM disabled, the CPU can only address 256 MB VRAM blocks, bottlenecking modern DX12/Vulkan games."
                    : "Con Resizable BAR / SAM spento la CPU vede solo blocchi VRAM da 256 MB, frenando i giochi DX12/Vulkan moderni.",
                ActionRecommendation = en
                    ? "In BIOS enable 'Above 4G Decoding = Enabled' and 'Re-Size BAR Support = Auto/Enabled' (with CSM off / UEFI)."
                    : "Nel BIOS attiva 'Above 4G Decoding = Enabled' e 'Re-Size BAR Support = Auto/Enabled' (con CSM disattivo / UEFI).",
                Severity = AuditSeverity.Critical
            });
        }
        else
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = en ? "Check requires Administrator privileges" : "Verifica richiede permessi Amministratore",
                EstimatedGainBadge = "INFO",
                Explanation = en
                    ? "Run RyzenTuner as Administrator to inspect exact PCIe BAR aperture size (GPU-Z style)."
                    : "Avvia RyzenTuner come Amministratore per leggere la dimensione reale della finestra BAR PCIe (come GPU-Z).",
                ActionRecommendation = en
                    ? "Restart RyzenTuner with elevated privileges for exact inspection."
                    : "Riavvia RyzenTuner con privilegi elevati per la lettura esatta.",
                Severity = AuditSeverity.Info
            });
        }

        // 2. Windows VBS / HVCI (Memory Integrity)
        bool vbsOn = DetectVbsOrHvciEnabled(out string vbsDetail);
        items.Add(new SystemAuditCheckItem
        {
            Id = "vbs",
            Title = en ? "Windows VBS / Memory Integrity (HVCI)" : "Windows VBS / Integrità Memoria (HVCI)",
            StatusValue = vbsOn
                ? (en ? $"ENABLED ({vbsDetail})" : $"ATTIVO ({vbsDetail})")
                : (en ? "Disabled (Zero overhead)" : "Disattivo (Zero overhead)"),
            EstimatedGainBadge = vbsOn ? "+4%..+9% FPS (CPU-Bound)" : "OK",
            Explanation = vbsOn
                ? (en ? "VBS/HVCI security virtualization adds kernel/driver call latency and lowers FPS in CPU-bound games."
                      : "La virtualizzazione di sicurezza VBS/HVCI aggiunge latenza alle chiamate kernel/driver e riduce gli FPS nei giochi CPU-bound.")
                : (en ? "Zero HVCI virtualization overhead on the graphics kernel."
                      : "Nessun overhead da virtualizzazione HVCI sul kernel grafico."),
            ActionRecommendation = vbsOn
                ? (en ? "In Windows Security → Device Security → Core Isolation, disable 'Memory Integrity' (if this is primarily a gaming PC)."
                      : "In Sicurezza di Windows → Sicurezza dispositivi → Isolamento core, disattiva 'Integrità memoria' (se usi il PC principalmente per gaming).")
                : (en ? "Already optimal — no action required." : "Già ottimale — nessuna azione richiesta."),
            Severity = vbsOn ? AuditSeverity.Warning : AuditSeverity.Ok
        });

        // 3. RAM Dual-Channel, XMP/EXPO & Infinity Fabric 1:1 Sync
        bool isDdr5 = topology.Generation is RyzenGeneration.Zen4Raphael or RyzenGeneration.Zen5GraniteRidge;
        int sticks = dramIdentity.IsDetected ? dramIdentity.StickCount : 0;
        double speed = ramTimings.EffectiveMtps;
        bool? ramSynced1To1 = EvaluateRam1To1Sync(ramTimings);
        bool canTightenSubTimings = EvaluateCanTightenSubTimings(ramTimings, isDdr5, out string subTimingSummary);

        if (sticks == 1)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_channel",
                Title = "Configurazione RAM (Canali & Banda)",
                StatusValue = "1 solo banco rilevato (Single-Channel!)",
                EstimatedGainBadge = "+15%..+30% FPS!",
                Explanation = "Con un solo banco RAM la banda è dimezzata: CPU e GPU restano entrambe sotto il 100% in attesa della memoria.",
                ActionRecommendation = "Installa un secondo banco identico in Dual-Channel (slot A2 + B2 sulla scheda madre).",
                Severity = AuditSeverity.Critical
            });
        }
        else if (speed > 0 && ((!isDdr5 && speed <= 2667) || (isDdr5 && speed <= 4800)))
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_xmp",
                Title = "Profilo RAM XMP / EXPO",
                StatusValue = $"Frequenza JEDEC base ({speed:F0} {(isDdr5 ? "MT/s" : "MHz")})",
                EstimatedGainBadge = "+10%..+18% FPS",
                Explanation = "La RAM gira a velocità JEDEC di fabbrica: su Ryzen rallenta sia la memoria che l'Infinity Fabric (FCLK).",
                ActionRecommendation = "Attiva XMP / DOCP / EXPO nel BIOS oppure premi 'Applica Fix' per ricalcolare il profilo ottimale nel DRAM OC Lab.",
                Severity = AuditSeverity.Critical,
                FixActionKey = "FIX_RECALC_DRAM_TIMINGS"
            });
        }
        else if (ramSynced1To1 == false)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_sync",
                Title = "Sincronia Infinity Fabric (FCLK:UCLK:MCLK)",
                StatusValue = $"Desincronizzato ({ramTimings.SyncRatioLabel} • FCLK {ramTimings.FclkMHz:F0} / UCLK {ramTimings.UclkMHz:F0} / MCLK {ramTimings.DramFreqMHz:F0} MHz)",
                EstimatedGainBadge = "+6%..+12% 1% Low",
                Explanation = "Il rapporto asincrono (1:2) aggiunge +8–12 ns di latenza memoria, causando cali di 1% Low e GPU sotto il 100%. (Nota: FCLK/UCLK su AMD si applicano al riavvio via BIOS o AMD Ryzen Master, non live a caldo.)",
                ActionRecommendation = "Premi 'Applica Fix' per ricalcolare subito il profilo 1:1 (UCLK==MEMCLK) + timing ottimali nel DRAM OC Lab pronti per BIOS / Ryzen Master.",
                Severity = AuditSeverity.Warning,
                FixActionKey = "FIX_RECALC_DRAM_TIMINGS"
            });
        }
        else
        {
            string ramLabel = ramSynced1To1 == true
                ? $"Sincronia 1:1 attiva ✔ ({speed:F0} {(isDdr5 ? "MT/s" : "MHz")} • FCLK {ramTimings.FclkMHz:F0} / UCLK {ramTimings.UclkMHz:F0} / MCLK {ramTimings.DramFreqMHz:F0} MHz)"
                : (speed > 0 ? $"{speed:F0} {(isDdr5 ? "MT/s" : "MHz")} • {ramTimings.SyncRatioLabel}" : (sticks >= 2 ? $"{sticks} banchi rilevati (Dual-Channel)" : "Attiva lettura RAM live (PawnIO) per leggere FCLK:UCLK"));
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_ok",
                Title = "RAM & Sincronia Infinity Fabric (1:1)",
                StatusValue = ramLabel,
                EstimatedGainBadge = "OK",
                Explanation = ramSynced1To1 == true
                    ? "FCLK, UCLK e MCLK lavorano già in sincronia ottimale 1:1 senza penalità di latenza."
                    : "Configurazione memoria in linea con le prestazioni gaming.",
                ActionRecommendation = "Nessuna modifica 1:1 necessaria.",
                Severity = AuditSeverity.Ok
            });
        }

        // 3b. RAM Sub-Timings (tRFC / tFAW / tRC) Check + 1-Click Recalculation
        if (ramTimings.Tcl > 0)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_subtimings",
                Title = "Sub-Timing RAM (tRFC / tFAW / tRC)",
                StatusValue = subTimingSummary,
                EstimatedGainBadge = canTightenSubTimings ? "+4%..+10% 1% Low" : "OK",
                Explanation = canTightenSubTimings
                    ? "I sub-timing automatici XMP/BIOS lasciano tRFC e tFAW molto larghi: stringerli riduce la latenza reale e migliora gli 1% Low nei giochi CPU/RAM-bound."
                    : "Sub-timing già ben calibrati e stretti per questa frequenza/piattaforma.",
                ActionRecommendation = canTightenSubTimings
                    ? "Premi 'Applica Fix' per ricalcolare automaticamente i timing ottimali in base al chip RAM rilevato e ai valori attuali (apre il DRAM OC Lab pronto per Ryzen Master / BIOS)."
                    : "Nessuna azione richiesta (puoi comunque affinare ulteriormente nel DRAM OC Lab).",
                Severity = canTightenSubTimings ? AuditSeverity.Warning : AuditSeverity.Ok,
                FixActionKey = canTightenSubTimings ? "FIX_RECALC_DRAM_TIMINGS" : string.Empty
            });
        }

        // 4. Radeon RDNA Min Clock Anti-Downclock (RX 6000 / 7000; RDNA 4 RX 9000 uses dynamic MHz Offset)
        bool gpuMinClockLocked = true;
        if (radeonInfo.Safety.IsSupported)
        {
            bool isRdna4OffsetMode = radeonInfo.Generation == RadeonRdnaGeneration.Rdna4Rx9000 &&
                                     radeonProfile.MaxCoreClockMHz <= 1200;
            if (isRdna4OffsetMode)
            {
                items.Add(new SystemAuditCheckItem
                {
                    Id = "rdna_minclock",
                    Title = en ? "Radeon RDNA 4 Core Frequency Control" : "Radeon RDNA 4 Controllo Frequenza Core",
                    StatusValue = $"RDNA 4 Offset {radeonProfile.MaxCoreClockMHz:+#;-#;0} MHz / Volt {radeonProfile.CoreVoltageOrOffsetMv:+#;-#;0} mV",
                    EstimatedGainBadge = "OK",
                    Explanation = en
                        ? "RX 9000 (RDNA 4) uses AMD's dynamic MHz offset boost controller rather than a manual Min/Max clock floor."
                        : "Le RX 9000 (RDNA 4) utilizzano il boost dinamico a offset MHz nativo AMD invece del blocco Min/Max manuale.",
                    ActionRecommendation = en ? "No manual Min Clock lock needed on RDNA 4." : "Nessun blocco Min Clock manuale richiesto su RDNA 4.",
                    Severity = AuditSeverity.Ok,
                    FixActionKey = string.Empty
                });
            }
            else
            {
                int gap = radeonProfile.MaxCoreClockMHz - radeonProfile.MinCoreClockMHz;
                bool minTooLow = gap > 200;
                gpuMinClockLocked = !minTooLow;
                items.Add(new SystemAuditCheckItem
                {
                    Id = "rdna_minclock",
                    Title = en ? "Radeon Anti-Downclock (GPU Min Clock)" : "Radeon Anti-Downclock (Min Clock GPU)",
                    StatusValue = $"Min {radeonProfile.MinCoreClockMHz} MHz / Max {radeonProfile.MaxCoreClockMHz} MHz (Gap {gap} MHz)",
                    EstimatedGainBadge = minTooLow ? "+5%..+15% 1% Low" : "OK",
                    Explanation = minTooLow
                        ? (en ? "In partially CPU-bound scenes, a low Min Clock lets Radeon aggressively downclock causing micro-stutter."
                              : "In scenari parzialmente CPU-bound, un Min Clock basso permette alla Radeon di tagliare la frequenza GPU causando micro-stutter.")
                        : (en ? "Min Clock is close to Max Clock: the GPU sustains stable clocks even in CPU-bound scenes."
                              : "Il Min Clock è vicino al Max Clock: la GPU mantiene frequenze stabili anche in scene CPU-bound."),
                    ActionRecommendation = minTooLow
                        ? (en ? "Use the 1-Click Fix to lock Min Clock = Max − 100 MHz live via AMD ADLX."
                              : "Usa il Fix 1-Click per impostare Min Clock = Max − 100 MHz live via AMD ADLX.")
                        : (en ? "Already optimal — no action required." : "Già ottimale — nessuna azione richiesta."),
                    Severity = minTooLow ? AuditSeverity.Warning : AuditSeverity.Ok,
                    FixActionKey = minTooLow ? "FIX_RDNA_MINCLOCK" : string.Empty
                });
            }
        }

        // 5. Optional Game Config Auto-Inspector (only shown if a config file is actually present on this PC)
        codAudit = InspectCodRendererWorkerCount(topology);
        if (codAudit.Found)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "game_cfg_workers",
                Title = "Config Gioco Rilevata — RendererWorkerCount",
                StatusValue = $"Attuale: {codAudit.CurrentWorkerCount} (Consigliato per {topology.PhysicalCores}C: {codAudit.RecommendedWorkerCount}) [{codAudit.FileName}]",
                EstimatedGainBadge = codAudit.IsOptimal ? "OK" : "+5%..+14% FPS",
                Explanation = codAudit.IsOptimal
                    ? "Il numero di worker thread DX12 configurato nel gioco corrisponde esattamente ai core fisici del tuo Ryzen."
                    : "Un valore RendererWorkerCount troppo alto (SMT) o troppo basso crea contesa sul Main Thread DX12 e frena la GPU.",
                ActionRecommendation = codAudit.IsOptimal
                    ? "Già ottimale — nessuna azione richiesta."
                    : $"Usa il Fix 1-Click per impostare RendererWorkerCount = \"{codAudit.RecommendedWorkerCount}\" (salva backup .bak automatico).",
                Severity = codAudit.IsOptimal ? AuditSeverity.Ok : AuditSeverity.Warning,
                FixActionKey = codAudit.IsOptimal ? string.Empty : "FIX_COD_WORKERS"
            });
        }

        // 6. Windows Game Mode & Power Plan
        bool gameModeOff = DetectGameModeDisabled();
        string activePlan = powerPlans.FirstOrDefault(p => p.IsActive)?.Name ?? "Sconosciuto";
        bool isDualCcdX3d = topology.CcdCount >= 2 && topology.ProcessorName.Contains("X3D", StringComparison.OrdinalIgnoreCase);
        bool badPowerPlan = activePlan.Contains("Risparmio", StringComparison.OrdinalIgnoreCase)
            || activePlan.Contains("Power saver", StringComparison.OrdinalIgnoreCase)
            || (isDualCcdX3d && (activePlan.Contains("Prestazioni", StringComparison.OrdinalIgnoreCase) || activePlan.Contains("High", StringComparison.OrdinalIgnoreCase)));

        if (gameModeOff || badPowerPlan)
        {
            string detail = gameModeOff ? "Modalità Gioco disattiva" : $"Piano '{activePlan}' subottimale";
            items.Add(new SystemAuditCheckItem
            {
                Id = "win_gamemode",
                Title = "Windows Game Mode & Piano Energia",
                StatusValue = $"{detail} • Piano attivo: {activePlan}",
                EstimatedGainBadge = "+3%..+7% 1% Low",
                Explanation = isDualCcdX3d
                    ? "Sui Ryzen Dual-CCD X3D il piano 'Bilanciato' + Game Mode è obbligatorio per parcheggiare il CCD non-3D in gioco."
                    : "Game Mode riduce i task in background durante il gioco e il piano energetico evita tagli di frequenza prematuri.",
                ActionRecommendation = isDualCcdX3d
                    ? "Attiva Game Mode e imposta Piano 'Bilanciato' nella scheda PawnIO/Power."
                    : "Attiva Modalità Gioco nelle Impostazioni di Windows e usa Bilanciato o Prestazioni elevate.",
                Severity = AuditSeverity.Warning
            });
        }
        else
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "win_gamemode",
                Title = "Windows Game Mode & Piano Energia",
                StatusValue = $"Game Mode Attivo • Piano: {activePlan}",
                EstimatedGainBadge = "OK",
                Explanation = "Scheduler Windows e piano energetico configurati correttamente per il gaming.",
                ActionRecommendation = "Già ottimale — nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }

        // 7. Heavy Background Processes Check
        var hogs = FindHeavyBackgroundProcesses();
        if (hogs.Count > 0)
        {
            string list = string.Join(", ", hogs.Take(4).Select(h => $"{h.Name} ({h.MemoryMB:F0} MB)"));
            items.Add(new SystemAuditCheckItem
            {
                Id = "bg_hogs",
                Title = "App Background Pesanti Attive",
                StatusValue = $"{hogs.Count} app rilevate: {list}",
                EstimatedGainBadge = "+3%..+8% 1% Low",
                Explanation = "Browser aperti, overlay e utility RGB risvegliano continuamente i core e sporcano la cache L3 mentre giochi.",
                ActionRecommendation = "Premi il Fix 1-Click per abbassare in sicurezza la loro priorità a BelowNormal (zero chiusure forzate).",
                Severity = AuditSeverity.Info,
                FixActionKey = "FIX_BG_PRIORITY"
            });
        }
        else
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "bg_hogs",
                Title = "App Background Pesanti",
                StatusValue = "Sistema pulito",
                EstimatedGainBadge = "OK",
                Explanation = "Nessun processo background pesante sta rubando cicli CPU/L3.",
                ActionRecommendation = "Già ottimale — nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }

        sysContext = new AdvisorSystemContext
        {
            IsReBarEnabled = rebarActive,
            ReBarApertureMB = barMB,
            IsRamSynced1To1 = ramSynced1To1,
            CanTightenSubTimings = canTightenSubTimings,
            RamSubTimingSummary = subTimingSummary,
            IsVbsEnabled = vbsOn,
            IsGpuMinClockLocked = gpuMinClockLocked,
            HasSuboptimalGameConfig = codAudit.Found && !codAudit.IsOptimal
        };

        return items;
    }

    public static int ComputeRecommendedCodWorkers(int physicalCores, bool isDualCcd)
    {
        if (physicalCores <= 4) return Math.Max(2, physicalCores - 1);
        if (physicalCores <= 6) return 5;
        if (physicalCores <= 8) return 7;
        return isDualCcd ? 7 : Math.Min(8, physicalCores - 1);
    }

    public static CodConfigAuditResult InspectCodRendererWorkerCount(CpuTopologyInfo topology, string? customPlayersDir = null)
    {
        int recommended = ComputeRecommendedCodWorkers(topology.PhysicalCores, topology.CcdCount >= 2);
        var candidateDirs = new List<string>();

        if (!string.IsNullOrWhiteSpace(customPlayersDir))
        {
            candidateDirs.Add(customPlayersDir);
        }
        else
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docs))
                candidateDirs.Add(Path.Combine(docs, "Call of Duty", "players"));
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                candidateDirs.Add(Path.Combine(userProfile, "OneDrive", "Documents", "Call of Duty", "players"));
                candidateDirs.Add(Path.Combine(userProfile, "OneDrive", "Documenti", "Call of Duty", "players"));
            }
        }

        var rx = new Regex(@"RendererWorkerCount(?::[0-9.]+)?\s*=\s*""?(\d+)""?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        foreach (string dir in candidateDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var files = Directory.GetFiles(dir, "*.*")
                    .Where(f => f.EndsWith(".cst", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc);

                foreach (string file in files)
                {
                    string text = File.ReadAllText(file);
                    var m = rx.Match(text);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int currentVal))
                    {
                        return new CodConfigAuditResult
                        {
                            Found = true,
                            FilePath = file,
                            FileName = Path.GetFileName(file),
                            CurrentWorkerCount = currentVal,
                            RecommendedWorkerCount = recommended
                        };
                    }
                }
            }
            catch { }
        }

        return new CodConfigAuditResult { Found = false, RecommendedWorkerCount = recommended };
    }

    public static (bool Success, string Message) ApplyCodRendererWorkerCountFix(CodConfigAuditResult audit)
    {
        if (!audit.Found || string.IsNullOrWhiteSpace(audit.FilePath) || !File.Exists(audit.FilePath))
            return (false, "File config RendererWorkerCount non trovato.");

        try
        {
            string bakPath = audit.FilePath + ".ryzentuner.bak";
            if (!File.Exists(bakPath))
            {
                File.Copy(audit.FilePath, bakPath, overwrite: false);
            }

            string content = File.ReadAllText(audit.FilePath);
            var rx = new Regex(@"(RendererWorkerCount(?::[0-9.]+)?\s*=\s*""?)(\d+)(""?)", RegexOptions.IgnoreCase);
            if (!rx.IsMatch(content))
                return (false, "Chiave RendererWorkerCount non trovata nel file.");

            string updated = rx.Replace(content, m => $"{m.Groups[1].Value}{audit.RecommendedWorkerCount}{m.Groups[3].Value}", 1);
            File.WriteAllText(audit.FilePath, updated);
            return (true, $"RendererWorkerCount aggiornato da {audit.CurrentWorkerCount} → {audit.RecommendedWorkerCount} in '{audit.FileName}' (backup salvato in .ryzentuner.bak). Riavvia il gioco per applicarlo.");
        }
        catch (Exception ex)
        {
            return (false, $"Impossibile modificare il file config (chiudi prima il gioco): {ex.Message}");
        }
    }

    public static (int AdjustedCount, string Summary) LowerHeavyBackgroundAppPriorities()
    {
        int adjusted = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcesses();
            foreach (var p in procs)
            {
                try
                {
                    if (!SafeBackgroundThrottleTargets.Contains(p.ProcessName)) continue;
                    if (p.PriorityClass == ProcessPriorityClass.Normal || p.PriorityClass == ProcessPriorityClass.AboveNormal)
                    {
                        p.PriorityClass = ProcessPriorityClass.BelowNormal;
                        adjusted++;
                        names.Add(p.ProcessName);
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        string msg = adjusted > 0
            ? $"Priorità abbassata a BelowNormal su {adjusted} processi background ({string.Join(", ", names.Take(5))})."
            : "Nessun processo background pesante da ridurre (tutti già ottimizzati).";
        return (adjusted, msg);
    }

    public static (bool Success, string Message) BoostActiveGamePriority(string activeGameProcessName)
    {
        if (string.IsNullOrWhiteSpace(activeGameProcessName) || activeGameProcessName == "-" || activeGameProcessName.StartsWith("PID ", StringComparison.OrdinalIgnoreCase))
            return (false, "Nessun processo gioco 3D rilevato al momento (avvia prima il gioco).");

        int count = 0;
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcessesByName(activeGameProcessName);
            foreach (var p in procs)
            {
                try
                {
                    p.PriorityClass = ProcessPriorityClass.High;
                    count++;
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        return count > 0
            ? (true, $"Priorità processo '{activeGameProcessName}' impostata su ALTA (High) per migliorare gli 1% Low.")
            : (false, $"Impossibile cambiare priorità a '{activeGameProcessName}' (protetto da anti-cheat o chiuso).");
    }

    /// <summary>
    /// GPU-Z exact Resizable BAR / AMD SAM detection:
    /// Enumerates active Display PCIe DevNodes via CM_Get_Device_ID_ListW and inspects allocated
    /// ResType_MemLarge (7) and ResType_Mem (1) BAR apertures (>= 1024 MB = ReBAR ON; <= 512 MB = ReBAR OFF).
    /// Falls back to AMD/NVIDIA Display registry keys (KMD_RebarControlMode / KMD_ReBarEnabled) if non-elevated.
    /// </summary>
    public static (bool? Enabled, ulong MaxBarMB, string Source) DetectResizableBarStatus()
    {
        bool logConfInspectedAny = false;
        ulong maxBarMB = 0;

        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, DisplayClassGuid, CmGetIdListFilterClass | CmGetIdListFilterPresent) == 0 && len > 1)
            {
                var buf = new char[len];
                if (CM_Get_Device_ID_ListW(DisplayClassGuid, buf, len, CmGetIdListFilterClass | CmGetIdListFilterPresent) == 0)
                {
                    string[] ids = new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    foreach (string id in ids)
                    {
                        if (!id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) continue;
                        if (CM_Locate_DevNodeW(out uint devInst, id, 0) != 0) continue;
                        if (CM_Get_First_Log_Conf(out IntPtr logConf, devInst, AllocLogConf) != 0) continue;

                        logConfInspectedAny = true;
                        try
                        {
                            ulong devMax = Math.Max(
                                FindMaxMemoryDescriptorMB(logConf, ResTypeMemLarge),
                                FindMaxMemoryDescriptorMB(logConf, ResTypeMem));
                            if (devMax > maxBarMB) maxBarMB = devMax;
                        }
                        finally
                        {
                            CM_Free_Log_Conf_Handle(logConf);
                        }
                    }
                }
            }
        }
        catch { }

        if (logConfInspectedAny)
        {
            return maxBarMB >= 1024
                ? (true, maxBarMB, "PCIe Large Memory Range")
                : (false, maxBarMB, "PCIe Standard BAR");
        }

        // Fallback when running non-elevated (e.g., sandbox): inspect Display driver class registry
        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{DisplayClassGuid}");
            if (displayClass != null)
            {
                foreach (string sub in displayClass.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using var sk = displayClass.OpenSubKey(sub);
                    if (sk == null) continue;
                    object? v = sk.GetValue("KMD_RebarControlMode")
                             ?? sk.GetValue("KMD_ReBarEnabled")
                             ?? sk.GetValue("EnableResizableBar");
                    if (v is int iv) return (iv != 0, 0, "Driver Registry");
                    if (v is byte[] bv && bv.Length > 0) return (bv[0] != 0, 0, "Driver Registry");
                }
            }
        }
        catch { }

        return (null, 0, "Non determinabile");
    }

    private static ulong FindMaxMemoryDescriptorMB(IntPtr logConf, uint resType)
    {
        ulong maxMB = 0;
        IntPtr current = logConf;
        bool freeCurrent = false;

        for (int guard = 0; guard < 32; guard++)
        {
            if (CM_Get_Next_Res_Des(out IntPtr next, current, resType, out _, 0) != 0) break;
            if (freeCurrent) CM_Free_Res_Des_Handle(current);
            current = next;
            freeCurrent = true;

            if (CM_Get_Res_Des_Data_Size(out uint sz, current, 0) == 0 && sz >= 24 && sz <= 4096)
            {
                byte[] data = new byte[sz];
                if (CM_Get_Res_Des_Data(current, data, sz, 0) == 0)
                {
                    // Both MEM_DES and MEM_LARGE_DES place Alloc_Base at offset 8 and Alloc_End at offset 16 (64-bit)
                    ulong allocBase = BitConverter.ToUInt64(data, 8);
                    ulong allocEnd = BitConverter.ToUInt64(data, 16);
                    if (allocEnd > allocBase)
                    {
                        ulong spanMB = (allocEnd - allocBase + 1UL) / (1024UL * 1024UL);
                        if (spanMB > maxMB) maxMB = spanMB;
                    }
                }
            }
        }

        if (freeCurrent) CM_Free_Res_Des_Handle(current);
        return maxMB;
    }

    public static bool? EvaluateRam1To1Sync(MemoryTimingsSnapshot? t)
    {
        if (t == null) return null;
        if (!string.IsNullOrEmpty(t.SyncRatioLabel))
        {
            if (t.SyncRatioLabel.Contains("1:2", StringComparison.OrdinalIgnoreCase) ||
                t.SyncRatioLabel.Contains("Asincron", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (t.SyncRatioLabel.Contains("1:1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        double mclk = t.MclkMHz ?? t.DramFreqMHz;
        if (t.UclkMHz.HasValue && mclk > 200)
        {
            bool uclkSynced = Math.Abs(t.UclkMHz.Value - mclk) <= 80;
            bool fclkSynced = !t.FclkMHz.HasValue || t.FclkMHz.Value <= 100 || Math.Abs(t.FclkMHz.Value - mclk) <= 120;
            return uclkSynced && fclkSynced;
        }
        return null;
    }

    public static bool EvaluateCanTightenSubTimings(MemoryTimingsSnapshot? t, bool isDdr5, out string summary)
    {
        if (t == null || t.Tcl <= 0)
        {
            summary = "Timing live non ancora letti (attiva PawnIO SMU)";
            return true;
        }

        double trfcNs = t.TrfcNs > 10 ? t.TrfcNs : (t.DramFreqMHz > 200 && t.Trfc > 0 ? t.Trfc * 1000.0 / t.DramFreqMHz : 0);
        summary = $"Attuali: CL{t.Tcl} • tRC {t.Trc} • tRFC {t.Trfc}{(trfcNs > 0 ? $" ({trfcNs:F0} ns)" : "")} • tFAW {t.Tfaw}";

        if (!isDdr5)
        {
            // DDR4: XMP auto leaves tRFC > 300ns (560+ ticks @ 3600) or tFAW > 24 (often 32-40!)
            bool looseTrfc = trfcNs > 290 || (trfcNs == 0 && t.Trfc > 560);
            bool looseTfaw = t.Tfaw > 24;
            bool looseTrc = t.Trc > 62;
            return looseTrfc || looseTfaw || looseTrc;
        }
        else
        {
            // DDR5: JEDEC/EXPO auto leaves tRFC > 540 or tFAW > 32
            bool looseTrfc = t.Trfc > 540;
            bool looseTfaw = t.Tfaw > 32;
            return looseTrfc || looseTfaw;
        }
    }

    private static AdvisorSystemContext BuildFallbackContext(MemoryTimingsSnapshot? ram)
    {
        bool isDdr5 = ram?.IsDdr5 == true;
        bool canTighten = EvaluateCanTightenSubTimings(ram, isDdr5, out string subSummary);
        return new AdvisorSystemContext
        {
            IsReBarEnabled = null,
            IsRamSynced1To1 = EvaluateRam1To1Sync(ram),
            CanTightenSubTimings = canTighten,
            RamSubTimingSummary = subSummary,
            IsVbsEnabled = false,
            IsGpuMinClockLocked = true
        };
    }

    private static string BuildIdleHint(AdvisorSystemContext ctx)
    {
        bool en = LocalizationService.IsEnglishGlobal;
        var pending = new List<string>();
        if (ctx.IsReBarEnabled == false) pending.Add(en ? "SAM/ReBAR disabled" : "SAM/ReBAR spento");
        if (ctx.IsRamSynced1To1 == false) pending.Add(en ? "FCLK:UCLK not 1:1" : "FCLK:UCLK non 1:1");
        if (ctx.CanTightenSubTimings) pending.Add(en ? "RAM sub-timings (tRFC/tFAW) optimizable" : "Sub-timing RAM (tRFC/tFAW) ottimizzabili");
        if (ctx.IsVbsEnabled) pending.Add(en ? "VBS/HVCI active" : "VBS/HVCI attivo");
        if (!ctx.IsGpuMinClockLocked) pending.Add(en ? "GPU Min Clock unlocked" : "Min Clock GPU libero");

        if (pending.Count == 0)
            return en
                ? $"{BuildAlreadyOptimalSummary(ctx)} — system well configured, launch a game to profile live performance."
                : $"{BuildAlreadyOptimalSummary(ctx)} — sistema ben configurato, avvia un gioco per analizzare il comportamento reale in partita.";

        return en
            ? $"Bottlenecks detected on this PC: {string.Join(" • ", pending)} — check the 1-Click Fixes below!"
            : $"Freni rilevati sul PC: {string.Join(" • ", pending)} — guarda i Fix 1-Click qui sotto!";
    }

    private static string BuildContextAwareCpu1THint(AdvisorSystemContext ctx)
    {
        var steps = new List<string> { "ottimizza Curve Optimizer / PBO2 Boost Override" };
        if (ctx.IsVbsEnabled) steps.Add("disattiva VBS/Integrità Memoria");
        if (ctx.HasSuboptimalGameConfig) steps.Add("applica il Fix 1-Click RendererWorkerCount");
        if (ctx.IsRamSynced1To1 == false) steps.Add("sincronizza FCLK:UCLK 1:1");
        else if (ctx.CanTightenSubTimings) steps.Add("ricalcola sub-timing RAM stretti (tRFC/tFAW)");
        steps.Add("riduci la priorità delle app in background");
        return $"Collo di bottiglia su singolo thread di gioco: {string.Join(", ", steps)}.";
    }

    private static string BuildContextAwareRamLatencyHint(AdvisorSystemContext ctx, MemoryTimingsSnapshot? ram)
    {
        var actions = new List<string>();
        if (ctx.IsReBarEnabled == false) actions.Add("attiva SAM/Resizable BAR nel BIOS");
        if (ctx.IsRamSynced1To1 == false) actions.Add($"riporta FCLK:UCLK:MCLK in sincronia 1:1 ({ram?.SyncRatioLabel})");
        if (ctx.CanTightenSubTimings) actions.Add("usa il tasto 'Ricalcola Timing RAM (tRFC/tFAW)' qui sotto per stringere la latenza");
        if (!ctx.IsGpuMinClockLocked) actions.Add("blocca Min Clock GPU (anti-downclock)");
        if (ctx.IsVbsEnabled) actions.Add("disattiva VBS/HVCI");

        string okPrefix = BuildAlreadyOptimalSummary(ctx);
        if (actions.Count == 0)
        {
            return $"{okPrefix} — l'hardware di base è già allineato: lo stall dipende dalla cache L3 della CPU o dal motore del gioco (puoi comunque provare a ricalcolare timing più stretti nel DRAM OC Lab o alzare leggermente i dettagli GPU).";
        }

        return string.IsNullOrEmpty(okPrefix)
            ? $"Azioni consigliate: {string.Join("; ", actions)}."
            : $"{okPrefix} • Per ridurre lo stall: {string.Join("; ", actions)}.";
    }

    private static string BuildAlreadyOptimalSummary(AdvisorSystemContext? ctx)
    {
        if (ctx == null) return string.Empty;
        var ok = new List<string>();
        if (ctx.IsReBarEnabled == true) ok.Add(ctx.ReBarApertureMB >= 1024 ? $"SAM/ReBAR attivo ({ctx.ReBarApertureMB} MB)" : "SAM/ReBAR attivo");
        if (ctx.IsRamSynced1To1 == true) ok.Add("FCLK:UCLK:MCLK già 1:1");
        if (ctx.IsGpuMinClockLocked) ok.Add("Min Clock GPU OK");
        return ok.Count > 0 ? $"Già OK ✔ ({string.Join(", ", ok)})" : string.Empty;
    }

    private static List<(string Name, double MemoryMB)> FindHeavyBackgroundProcesses()
    {
        var byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcesses();
            foreach (var p in procs)
            {
                try
                {
                    if (!SafeBackgroundThrottleTargets.Contains(p.ProcessName)) continue;
                    double mb = p.WorkingSet64 / (1024.0 * 1024.0);
                    byName[p.ProcessName] = byName.TryGetValue(p.ProcessName, out double cur) ? cur + mb : mb;
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        return byName
            .Where(kv => kv.Value >= 180.0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    private static bool DetectVbsOrHvciEnabled(out string detail)
    {
        detail = string.Empty;
        try
        {
            using var hvci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
            if (hvci?.GetValue("Enabled") is int hv && hv == 1)
            {
                detail = "HVCI Integrità Memoria";
                return true;
            }
            using var dg = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard");
            if (dg?.GetValue("EnableVirtualizationBasedSecurity") is int vbs && vbs == 1)
            {
                detail = "VBS Attivo";
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool DetectGameModeDisabled()
    {
        try
        {
            using var gm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            if (gm?.GetValue("AutoGameModeEnabled") is int val && val == 0)
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool DetectStableFpsCap(Queue<double> recentFps, int gpuLoad, double hottestCoreLoad)
    {
        if (recentFps.Count < 5 || gpuLoad >= 92 || hottestCoreLoad >= 90) return false;
        double min = recentFps.Min();
        double max = recentFps.Max();
        if (max - min > 3.5) return false;

        double avg = recentFps.Average();
        foreach (int cap in CommonFpsCaps)
        {
            if (Math.Abs(avg - cap) <= 2.5) return true;
        }
        return false;
    }

    private static LiveBottleneckSnapshot MakeSnap(
        BottleneckCategory cat, string title, string hex, string diag, string hint,
        double avgCpu, double hotCore, int hotIdx, int gpuLoad, int gpuClk, int gpuMax,
        double fps, double oneLow, string game)
    {
        return new LiveBottleneckSnapshot
        {
            Category = cat,
            BadgeTitle = title,
            BadgeColorHex = hex,
            DiagnosisLine = diag,
            ImmediateActionHint = hint,
            CpuAvgLoadPct = Math.Round(avgCpu, 1),
            HottestCoreLoadPct = Math.Round(hotCore, 1),
            HottestCoreIndex = hotIdx,
            GpuLoadPct = gpuLoad,
            GpuClockMHz = gpuClk,
            GpuTargetMaxClockMHz = gpuMax,
            CurrentFps = Math.Round(fps, 1),
            OnePercentLowFps = Math.Round(oneLow, 1),
            ActiveGameName = game,
            IsGamingActive = true
        };
    }
}
