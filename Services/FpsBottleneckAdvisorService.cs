using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Real-time FPS &amp; Bottleneck Advisor + Deep System Gaming Audit (100% Zero-WinRing0).
/// Diagnoses why neither CPU total load nor GPU load reaches 100% in modern DX12 games (like Call of Duty: Warzone),
/// records full match telemetry sessions, audits Windows/BIOS/RAM/GPU/CoD settings, and applies safe 1-click fixes.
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
    /// Classifies the exact real-time hardware bottleneck for the current 1-second telemetry tick.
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
        double cpuSafeThermalLimitC)
    {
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
            return new LiveBottleneckSnapshot
            {
                Category = BottleneckCategory.IdleNoGame,
                BadgeTitle = "IN ATTESA GIOCO 3D",
                BadgeColorHex = "#8B95A5",
                DiagnosisLine = "Nessun gioco 3D attivo al momento. Avvia Warzone o un altro gioco: l'Advisor classificherà automaticamente CPU, GPU, RAM e Clock in tempo reale.",
                ImmediateActionHint = "Intanto premi 'Scansiona Sistema' qui sotto per verificare SAM/ReBAR, VBS, RAM, RDNA Min-Clock e config Call of Duty.",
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
                "Controlla FPS Cap nel gioco, V-Sync, Radeon Chill o Frame Rate Target Control (FRTC) in AMD Adrenalin.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else if (hottestCoreLoad >= 86.0 && (!hasLiveGpuTelemetry || gpuLoad < 92))
        {
            snap = MakeSnap(BottleneckCategory.CpuSingleThreadBound, "CPU SINGLE-THREAD BOUND", "#E5A93C",
                $"Core #{hottestCoreIdx} saturo al {hottestCoreLoad:F0}% (media CPU solo {avgCpuLoadPct:F0}%) mentre la GPU aspetta al {gpuLoad}% ({100 - gpuLoad}% inutilizzato)!",
                "Tipico di Call of Duty/Warzone DX12: ottimizza Curve Optimizer/PBO2 +200 MHz, verifica RendererWorkerCount, disattiva VBS e riduci app in background.",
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
                $"La GPU è al {gpuLoad}% ma il clock è sceso a {gpuClock} MHz (−{targetGpuMax - gpuClock} MHz dal target {targetGpuMax} MHz): tipico downclock RDNA in scenari misti!",
                "Premi il Fix 1-Click 'Blocca Min Clock GPU (Max − 100 MHz)' qui sotto per stabilizzare clock e 1% Low.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }
        else
        {
            string ramHint = IsRamDesynced(ramTimings)
                ? $"Rilevato Infinity Fabric desincronizzato ({ramTimings!.SyncRatioLabel})! "
                : string.Empty;
            snap = MakeSnap(BottleneckCategory.RamLatencyBound, "STALL RAM / CACHE L3 / ENGINE", "#9E7CF0",
                $"Né CPU (Core max {hottestCoreLoad:F0}%, media {avgCpuLoadPct:F0}%) né GPU ({gpuLoad}%) sono al 100%: entrambi aspettano latenza RAM/L3 o thread engine.",
                $"{ramHint}Attiva SAM/ReBAR nel BIOS, verifica XMP/Dual-Channel & timing RAM (DRAM Lab), controlla RendererWorkerCount e blocca Min Clock GPU.",
                avgCpuLoadPct, hottestCoreLoad, hottestCoreIdx, gpuLoad, gpuClock, targetGpuMax, fps, onePctLow, gameName);
        }

        lock (_sessionLock)
        {
            if (IsSessionRecording)
            {
                if (!string.IsNullOrWhiteSpace(gameName) && gameName != "-" && gameName != "App 3D attiva")
                    _sessionGameName = gameName;
                _sessionSamples.Add(snap);
                // Keep up to 3600 samples (1 hour of match telemetry)
                if (_sessionSamples.Count > 3600) _sessionSamples.RemoveAt(0);
            }
        }

        return snap;
    }

    /// <summary>
    /// Aggregates all recorded in-game samples into a post-match Bottleneck &amp; FPS report.
    /// </summary>
    public GameSessionSummary BuildSessionSummary()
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
            ("Downclock GPU RDNA", "#FF8C42", pctDown),
            ("CPU Multi-Core / Limiter", "#E5A93C", pctCpuMc),
            ("FPS Cap / V-Sync", "#56C2D6", pctCap),
            ("Throttling Termico", "#E05D66", pctThm)
        };
        var dom = buckets.OrderByDescending(b => b.Pct).First();

        var recs = new List<string>();
        if (pctCpu1T + pctCpuMc >= 25)
            recs.Add($"1. CPU-Bound ({pctCpu1T + pctCpuMc:F0}% del match, picco core singolo {peak1T:F0}%): applica profilo 'ALL (GAME)' + CO negativo + Boost Override +200 MHz, verifica RendererWorkerCount e disattiva VBS/HVCI.");
        if (pctRam >= 25)
            recs.Add($"2. RAM/Cache Stall ({pctRam:F0}% del match, GPU media {avgGpu:F0}%): verifica SAM/ReBAR nel BIOS, stringi tRFC/tFAW nel DRAM OC Lab e assicurati che FCLK:UCLK:MCLK sia 1:1.");
        if (pctDown >= 15)
            recs.Add($"3. Downclock GPU ({pctDown:F0}% del match, clock medio {avgGpuClk:F0} MHz): usa il Fix 1-Click 'Blocca Min Clock GPU (Max − 100 MHz)' per stabilizzare 1% Low.");
        if (pctThm >= 10)
            recs.Add($"• Throttling termico ({pctThm:F0}%): aumenta la curva ventole o riduci Vcore/tensione GPU.");
        if (pctCap >= 30)
            recs.Add($"• Limitatore FPS attivo ({pctCap:F0}%): se vuoi più FPS, controlla FPS Cap in-game, V-Sync e Radeon Chill.");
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
    /// Runs a comprehensive, read-only Windows/BIOS/RAM/GPU/CoD audit to uncover every hidden FPS bottleneck.
    /// </summary>
    public List<SystemAuditCheckItem> RunSystemAudit(
        CpuTopologyInfo topology,
        RadeonGpuInfo radeonInfo,
        RadeonTuningProfile radeonProfile,
        MemoryTimingsSnapshot ramTimings,
        DramStickIdentity dramIdentity,
        IReadOnlyList<WindowsPowerPlan> powerPlans,
        out CodConfigAuditResult codAudit)
    {
        var items = new List<SystemAuditCheckItem>();

        // 1. AMD Smart Access Memory / Resizable BAR
        bool? rebarActive = DetectResizableBarEnabled(radeonInfo);
        if (rebarActive == true)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "rebar",
                Title = "AMD SAM / Resizable BAR",
                StatusValue = "Attivo (Large Memory Range rilevato)",
                EstimatedGainBadge = "OK",
                Explanation = "La CPU può accedere all'intera VRAM della GPU in un blocco unico.",
                ActionRecommendation = "Nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }
        else
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "rebar",
                Title = "AMD SAM / Resizable BAR",
                StatusValue = rebarActive == false ? "Disattivo o non rilevato" : "Non confermato",
                EstimatedGainBadge = "+8%..+16% FPS (Warzone)",
                Explanation = "Su Call of Duty: Warzone con CPU Ryzen + Radeon RX 6000/7000/9000, SAM/ReBAR è uno dei boost FPS più grandi in assoluto.",
                ActionRecommendation = "Nel BIOS attiva 'Above 4G Decoding = Enabled' e 'Re-Size BAR Support = Auto/Enabled' (richiede CSM disattivo / UEFI).",
                Severity = radeonInfo.Safety.IsSupported ? AuditSeverity.Critical : AuditSeverity.Warning
            });
        }

        // 2. Windows VBS / HVCI (Memory Integrity)
        bool vbsOn = DetectVbsOrHvciEnabled(out string vbsDetail);
        items.Add(new SystemAuditCheckItem
        {
            Id = "vbs",
            Title = "Windows VBS / Integrità Memoria (HVCI)",
            StatusValue = vbsOn ? $"ATTIVO ({vbsDetail})" : "Disattivo (Zero overhead)",
            EstimatedGainBadge = vbsOn ? "+4%..+9% FPS (CPU-Bound)" : "OK",
            Explanation = vbsOn
                ? "La virtualizzazione di sicurezza VBS/HVCI aggiunge latenza alle chiamate kernel/driver e riduce gli FPS nei giochi CPU-bound come Warzone."
                : "Nessun overhead da virtualizzazione HVCI sul kernel grafico.",
            ActionRecommendation = vbsOn
                ? "In Sicurezza di Windows → Sicurezza dispositivi → Isolamento core, disattiva 'Integrità memoria' (solo se usi il PC principalmente per gaming)."
                : "Nessuna azione richiesta.",
            Severity = vbsOn ? AuditSeverity.Warning : AuditSeverity.Ok
        });

        // 3. RAM Dual-Channel, XMP/EXPO & Infinity Fabric 1:1
        bool isDdr5 = topology.Generation is RyzenGeneration.Zen4Raphael or RyzenGeneration.Zen5GraniteRidge;
        int sticks = dramIdentity.IsDetected ? dramIdentity.StickCount : 0;
        double speed = ramTimings.EffectiveMtps;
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
                ActionRecommendation = "Attiva XMP / DOCP / EXPO nel BIOS (o usa i preset calibrati nella scheda 'DRAM OC Lab').",
                Severity = AuditSeverity.Critical
            });
        }
        else if (IsRamDesynced(ramTimings))
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_sync",
                Title = "Sincronia Infinity Fabric (FCLK:UCLK:MCLK)",
                StatusValue = $"Desincronizzato ({ramTimings.SyncRatioLabel})",
                EstimatedGainBadge = "+6%..+12% 1% Low",
                Explanation = "Il rapporto asincrono aggiunge +8–12 ns di latenza, causando cali di 1% Low e utilizzo GPU incompleto su Warzone.",
                ActionRecommendation = "Nel BIOS imposta UCLK DIV1 MODE = UCLK==MEMCLK (1:1) e allinea FCLK a MCLK (es. 1800 MHz su DDR4-3600).",
                Severity = AuditSeverity.Warning
            });
        }
        else
        {
            string ramLabel = speed > 0 ? $"{speed:F0} {(isDdr5 ? "MT/s" : "MHz")} • {ramTimings.SyncRatioLabel}" : (sticks >= 2 ? $"{sticks} banchi rilevati (Dual-Channel)" : "Attiva lettura SPD nel DRAM Lab");
            items.Add(new SystemAuditCheckItem
            {
                Id = "ram_ok",
                Title = "RAM & Infinity Fabric",
                StatusValue = ramLabel,
                EstimatedGainBadge = "OK",
                Explanation = "Configurazione memoria in linea con le prestazioni gaming; per extra 1% Low puoi stringere tRFC/tFAW nel DRAM OC Lab.",
                ActionRecommendation = "Opzionale: esegui benchmark latenza nel DRAM OC Lab.",
                Severity = AuditSeverity.Ok
            });
        }

        // 4. Radeon RDNA Min Clock Anti-Downclock (RX 6000 / 7000 / 9000)
        if (radeonInfo.Safety.IsSupported)
        {
            int gap = radeonProfile.MaxCoreClockMHz - radeonProfile.MinCoreClockMHz;
            bool minTooLow = gap > 200;
            items.Add(new SystemAuditCheckItem
            {
                Id = "rdna_minclock",
                Title = "Radeon Anti-Downclock (Min Clock GPU)",
                StatusValue = $"Min {radeonProfile.MinCoreClockMHz} MHz / Max {radeonProfile.MaxCoreClockMHz} MHz (Gap {gap} MHz)",
                EstimatedGainBadge = minTooLow ? "+5%..+15% 1% Low" : "OK",
                Explanation = minTooLow
                    ? "Quando Warzone è CPU-bound, un Min Clock basso permette alla Radeon di tagliare la frequenza GPU causando micro-stutter."
                    : "Il Min Clock è vicino al Max Clock: la GPU mantiene frequenze stabili anche in scene CPU-bound.",
                ActionRecommendation = minTooLow
                    ? "Usa il Fix 1-Click per impostare Min Clock = Max − 100 MHz live via AMD ADLX."
                    : "Nessuna azione richiesta.",
                Severity = minTooLow ? AuditSeverity.Warning : AuditSeverity.Ok,
                FixActionKey = minTooLow ? "FIX_RDNA_MINCLOCK" : string.Empty
            });
        }

        // 5. Call of Duty / Warzone RendererWorkerCount Config Inspector
        codAudit = InspectCodRendererWorkerCount(topology);
        if (codAudit.Found)
        {
            items.Add(new SystemAuditCheckItem
            {
                Id = "cod_workers",
                Title = "Call of Duty / Warzone — RendererWorkerCount",
                StatusValue = $"Attuale: {codAudit.CurrentWorkerCount} (Consigliato per {topology.PhysicalCores}C: {codAudit.RecommendedWorkerCount}) [{codAudit.FileName}]",
                EstimatedGainBadge = codAudit.IsOptimal ? "OK" : "+5%..+14% FPS (Warzone)",
                Explanation = codAudit.IsOptimal
                    ? "Il numero di worker thread DX12 di Call of Duty corrisponde perfettamente ai core fisici del tuo Ryzen."
                    : "Su Ryzen, impostare RendererWorkerCount troppo alto (usando SMT) o troppo basso crea contesa sul Main Thread DX12 e frena la GPU.",
                ActionRecommendation = codAudit.IsOptimal
                    ? "Nessuna azione richiesta."
                    : $"Usa il Fix 1-Click per impostare RendererWorkerCount = \"{codAudit.RecommendedWorkerCount}\" (crea backup .bak automatico prima di salvare).",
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
                ActionRecommendation = "Nessuna azione richiesta.",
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
                ActionRecommendation = "Nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }

        return items;
    }

    /// <summary>
    /// Computes the recommended Call of Duty / Warzone RendererWorkerCount for an AMD Ryzen CPU.
    /// PhysicalCores - 1 (capped at 7 for single-CCD / 8 for 16-core) avoids SMT thread contention on the DX12 Main Thread.
    /// </summary>
    public static int ComputeRecommendedCodWorkers(int physicalCores, bool isDualCcd)
    {
        if (physicalCores <= 4) return Math.Max(2, physicalCores - 1);
        if (physicalCores <= 6) return 5; // Ryzen 5 5500 / 5600 / 7600X -> 5 physical workers (1 core free for OS + Main Thread)
        if (physicalCores <= 8) return 7; // Ryzen 7 5800X3D / 7800X3D / 9800X3D -> 7
        return isDualCcd ? 7 : Math.Min(8, physicalCores - 1); // Keep CoD on primary CCD0 (zero cross-CCD Infinity Fabric latency!)
    }

    /// <summary>
    /// Searches standard Documents / OneDrive Documents folders for Call of Duty config files containing RendererWorkerCount.
    /// </summary>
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
            {
                candidateDirs.Add(Path.Combine(docs, "Call of Duty", "players"));
            }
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
                // Prefer newest config file (e.g., s.1.0.cod24.txt / options.4.cod24.cst / options.3.cod22.cst)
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

    /// <summary>
    /// Safely updates RendererWorkerCount in the detected Call of Duty config file after saving a .bak backup.
    /// </summary>
    public static (bool Success, string Message) ApplyCodRendererWorkerCountFix(CodConfigAuditResult audit)
    {
        if (!audit.Found || string.IsNullOrWhiteSpace(audit.FilePath) || !File.Exists(audit.FilePath))
            return (false, "File config di Call of Duty non trovato.");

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
            return (true, $"RendererWorkerCount aggiornato da {audit.CurrentWorkerCount} → {audit.RecommendedWorkerCount} in '{audit.FileName}' (backup salvato in .ryzentuner.bak). Riavvia Call of Duty per applicarlo.");
        }
        catch (Exception ex)
        {
            return (false, $"Impossibile modificare il config CoD (chiudi prima il gioco): {ex.Message}");
        }
    }

    /// <summary>
    /// Safely lowers priority of heavy non-system background apps (browsers, launchers, RGB utils) to BelowNormal.
    /// </summary>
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

    /// <summary>
    /// Boosts the active 3D game process priority to High (safe &amp; reversible) for tighter 1% Low frametimes.
    /// </summary>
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

    private const uint AllocLogConf = 0x00000002;
    private const uint ResTypeMemLarge = 0x00000007;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_First_Log_Conf(out IntPtr plcLogConf, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Next_Res_Des(out IntPtr prdResDes, IntPtr rdResDes, uint forResource, out uint pResourceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Log_Conf_Handle(IntPtr lcLogConf);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Res_Des_Handle(IntPtr rdResDes);

    private static bool? DetectResizableBarEnabled(RadeonGpuInfo radeonInfo)
    {
        try
        {
            // 1. Universal Windows Device Manager check (AMD & NVIDIA):
            //    When SAM / Resizable BAR is enabled in BIOS, the GPU PCIe device receives a
            //    64-bit Large Memory Range (ResType_MemLarge = 0x7) in its Allocated LogConf!
            if (!string.IsNullOrWhiteSpace(radeonInfo.PnpDeviceId) &&
                CM_Locate_DevNodeW(out uint devInst, radeonInfo.PnpDeviceId, 0) == 0 &&
                CM_Get_First_Log_Conf(out IntPtr logConf, devInst, AllocLogConf) == 0)
            {
                try
                {
                    if (CM_Get_Next_Res_Des(out IntPtr resDes, logConf, ResTypeMemLarge, out _, 0) == 0)
                    {
                        CM_Free_Res_Des_Handle(resDes);
                        return true;
                    }
                    return false;
                }
                finally
                {
                    CM_Free_Log_Conf_Handle(logConf);
                }
            }

            // 2. Fallback: Check AMD Display class registry key (KMD_ReBarEnabled / EnableResizableBar)
            using var displayClass = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (displayClass != null)
            {
                foreach (string sub in displayClass.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using var sk = displayClass.OpenSubKey(sub);
                    if (sk == null) continue;
                    object? v = sk.GetValue("KMD_ReBarEnabled") ?? sk.GetValue("EnableResizableBar");
                    if (v is int iv) return iv != 0;
                    if (v is byte[] bv && bv.Length > 0) return bv[0] != 0;
                }
            }
        }
        catch { }

        return null;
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

    private static bool IsRamDesynced(MemoryTimingsSnapshot? t)
    {
        if (t == null) return false;
        if (!string.IsNullOrEmpty(t.SyncRatioLabel) &&
            (t.SyncRatioLabel.Contains("1:2", StringComparison.OrdinalIgnoreCase) ||
             t.SyncRatioLabel.Contains("Asincron", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        double mclk = t.MclkMHz ?? t.DramFreqMHz;
        if (t.UclkMHz.HasValue && mclk > 200 && Math.Abs(t.UclkMHz.Value - mclk) > 80)
        {
            return true;
        }
        return false;
    }

    private static bool DetectStableFpsCap(Queue<double> recentFps, int gpuLoad, double hottestCoreLoad)
    {
        if (recentFps.Count < 5 || gpuLoad >= 92 || hottestCoreLoad >= 90) return false;
        double min = recentFps.Min();
        double max = recentFps.Max();
        if (max - min > 3.5) return false; // Not flat enough to be a hard cap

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
