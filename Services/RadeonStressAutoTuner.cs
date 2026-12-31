using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public enum GpuStressToolKind
{
    UnigineSuperposition,
    UnigineHeaven,
    FurMark2,
    CustomExecutable
}

public sealed class GpuStressToolOption
{
    public GpuStressToolKind Kind { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string OfficialDownloadUrl { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public override string ToString() => DisplayName;
}

public sealed class GpuStressRunResult
{
    public bool Passed { get; init; }
    public bool ToolFailedToLaunch { get; init; }
    public bool DriverTimeoutTdr4101 { get; init; }
    public bool ThermalAbortTriggered { get; init; }
    public bool ProcessCrashed { get; init; }
    public double PeakHotspotTempC { get; init; }
    public double PeakEdgeTempC { get; init; }
    public double PeakHotspotDeltaC { get; init; }
    public int PeakCoreClockMHz { get; init; }
    public int PeakGpuLoadPercent { get; init; }
    public double PeakBoardPowerW { get; init; }
    public double DurationSeconds { get; init; }
    public double ActiveLoadSeconds { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Automated External GPU Stress Runner &amp; Auto-Tuner for AMD Radeon RX 6000 / 7000 / 9000:
/// - Prefers Superposition.exe (works in FREE Edition!) over bin\superposition_cli.exe (Pro-only!).
/// - If a user explicitly selects superposition_cli.exe without a Pro license, detects the instant exit
///   and automatically falls back to launching the sibling Superposition.exe GUI launcher.
/// - NEVER marks a 0-second / early-exiting tool as PASSED and NEVER poisons RadeonMlEngine with fake successes!
/// - Tracks spawned child processes (launcher.exe -> bin\superposition.exe) properly.
/// - Monitors live Hotspot Temp, Hotspot ΔT, GPU Load %, and Windows Display Driver TDR (Event ID 4101).
/// </summary>
public sealed class RadeonStressAutoTuner
{
    public static IReadOnlyList<GpuStressToolOption> SupportedTools { get; } = new List<GpuStressToolOption>
    {
        new()
        {
            Kind = GpuStressToolKind.UnigineSuperposition,
            DisplayName = "Unigine Superposition (Launcher — premi RUN nel benchmark)",
            OfficialDownloadUrl = "https://benchmark.unigine.com/superposition",
            Description = "Simula carichi 3D gaming pesanti + VRAM. La versione Free usa il launcher (superposition_cli.exe è solo Pro)."
        },
        new()
        {
            Kind = GpuStressToolKind.FurMark2,
            DisplayName = "FurMark 2 (Automatico 100% — Stress Termico & Power Limit)",
            OfficialDownloadUrl = "https://geeks3d.com/furmark/downloads/",
            Description = "Leggero (~18 MB), si avvia e si chiude automaticamente via CLI anche nella versione gratuita!"
        },
        new()
        {
            Kind = GpuStressToolKind.UnigineHeaven,
            DisplayName = "Unigine Heaven 4.0 (Leggero — Tessellation & Transitori)",
            OfficialDownloadUrl = "https://benchmark.unigine.com/heaven",
            Description = "Classico test leggero per scovare instabilità da undervolt a bassi/medi carichi."
        },
        new()
        {
            Kind = GpuStressToolKind.CustomExecutable,
            DisplayName = "Eseguibile Benchmark / Stress Personalizzato (.exe)",
            OfficialDownloadUrl = string.Empty,
            Description = "Usa qualsiasi tool locale (OCCT, 3DMark, Kombustor, ecc.)."
        }
    };

    public static string? AutoDetectExecutable(GpuStressToolKind kind)
    {
        string[] candidates = kind switch
        {
            // IMPORTANT: Prefer the FREE GUI launcher Superposition.exe FIRST!
            // bin\superposition_cli.exe requires a paid Superposition PRO license and exits silently without it!
            GpuStressToolKind.UnigineSuperposition => new[]
            {
                @"C:\Program Files\Unigine\Superposition Benchmark\Superposition.exe",
                @"C:\Program Files (x86)\Unigine\Superposition Benchmark\Superposition.exe",
                @"C:\Program Files\Unigine\Superposition Benchmark\bin\launcher.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"RyzenTuner\GpuTools\Superposition\Superposition.exe"),
                @"C:\Program Files\Unigine\Superposition Benchmark\bin\superposition_cli.exe"
            },
            GpuStressToolKind.UnigineHeaven => new[]
            {
                @"C:\Program Files (x86)\Unigine\Heaven Benchmark 4.0\Heaven.exe",
                @"C:\Program Files\Unigine\Heaven Benchmark 4.0\Heaven.exe",
                @"C:\Program Files (x86)\Unigine\Heaven Benchmark 4.0\bin\heaven.exe",
                @"C:\Program Files\Unigine\Heaven Benchmark 4.0\bin\heaven.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"RyzenTuner\GpuTools\Heaven\Heaven.exe")
            },
            GpuStressToolKind.FurMark2 => new[]
            {
                @"C:\Program Files\Geeks3D\FurMark2_x64\furmark.exe",
                @"C:\Program Files\Geeks3D\FurMark2_x64\FurMark_GUI.exe",
                @"C:\Program Files (x86)\Geeks3D\Benchmarks\FurMark\FurMark.exe",
                @"C:\Program Files\Geeks3D\Benchmarks\FurMark\FurMark.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"RyzenTuner\GpuTools\FurMark2\furmark.exe")
            },
            _ => Array.Empty<string>()
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Resolves the best launchable Superposition executable: if the caller passed bin\superposition_cli.exe,
    /// returns the sibling root Superposition.exe launcher (or bin\launcher.exe) as a fallback that works
    /// without a paid PRO license.
    /// </summary>
    public static string? ResolveSuperpositionLauncherFallback(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        string file = Path.GetFileName(exePath);
        if (!file.Equals("superposition_cli.exe", StringComparison.OrdinalIgnoreCase)) return null;

        string? binDir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(binDir)) return null;

        string rootDir = Path.GetFullPath(Path.Combine(binDir, ".."));
        string rootExe = Path.Combine(rootDir, "Superposition.exe");
        if (File.Exists(rootExe)) return rootExe;

        string launcherExe = Path.Combine(binDir, "launcher.exe");
        if (File.Exists(launcherExe)) return launcherExe;

        return null;
    }

    public static string BuildArguments(GpuStressToolKind kind, string exePath, int durationSeconds)
    {
        string file = Path.GetFileName(exePath).ToLowerInvariant();
        if (kind == GpuStressToolKind.FurMark2 && file == "furmark.exe")
        {
            return $"--demo furmark-gl --width 1920 --height 1080 --max-time {durationSeconds} --benchmark";
        }

        // Unigine Superposition CLI v1.1 ONLY supports: superposition_cli -xml <file_name>
        // (Passing "-mode default -preset high -api directx" is invalid and fails!)
        if (kind == GpuStressToolKind.UnigineSuperposition && file == "superposition_cli.exe")
        {
            string? binDir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(binDir))
            {
                string sampleXml = Path.Combine(binDir, "pro_xml_samples", "single_run_high.xml");
                if (File.Exists(sampleXml))
                {
                    return $"-xml \"{sampleXml}\"";
                }
            }
            return string.Empty;
        }

        // GUI launchers (Superposition.exe, launcher.exe, Heaven.exe) run cleanly with no arguments
        return string.Empty;
    }

    private static bool IsToolFamilyRunning(GpuStressToolKind kind, Process? rootProc)
    {
        try { if (rootProc != null && !rootProc.HasExited) return true; } catch { }

        string[] watchNames = kind switch
        {
            GpuStressToolKind.UnigineSuperposition => new[] { "superposition", "Superposition", "launcher" },
            GpuStressToolKind.UnigineHeaven => new[] { "heaven", "Heaven", "browser_x86" },
            GpuStressToolKind.FurMark2 => new[] { "furmark", "FurMark_GUI" },
            _ => Array.Empty<string>()
        };

        foreach (string name in watchNames)
        {
            Process[]? procs = null;
            try
            {
                procs = Process.GetProcessesByName(name);
                foreach (var p in procs)
                {
                    if (name.Equals("launcher", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string? path = p.MainModule?.FileName;
                            if (path != null && path.Contains("Superposition", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        catch { }
                    }
                    else
                    {
                        return true;
                    }
                }
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                }
            }
        }
        return false;
    }

    private static bool IsSuperpositionEngineRunning()
    {
        Process[]? procs = null;
        try
        {
            // bin\superposition.exe is the 3D engine (distinct from launcher.exe)
            procs = Process.GetProcessesByName("superposition");
            foreach (var p in procs)
            {
                try
                {
                    if (p.MainModule?.FileName?.Contains(@"\bin\superposition.exe", StringComparison.OrdinalIgnoreCase) == true)
                        return true;
                }
                catch { return true; }
            }
        }
        catch { }
        finally
        {
            if (procs != null)
            {
                foreach (var p in procs) { try { p.Dispose(); } catch { } }
            }
        }
        return false;
    }

    public async Task<GpuStressRunResult> RunExternalGpuStressAsync(
        RadeonGpuBridge bridge,
        RadeonMlEngine mlEngine,
        RadeonTuningProfile profile,
        GpuStressToolKind toolKind,
        string executablePath,
        int durationSeconds,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        int sec = Math.Clamp(durationSeconds, 15, 300);
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new GpuStressRunResult
            {
                Passed = false,
                ToolFailedToLaunch = true,
                Summary = "Tool GPU esterno non trovato: clicca 'Scarica (1-Click)' o seleziona Superposition.exe / FurMark 2 / Heaven."
            };
        }

        string effectiveExe = executablePath;
        bool isSuperpositionCli = toolKind == GpuStressToolKind.UnigineSuperposition &&
                                  Path.GetFileName(effectiveExe).Equals("superposition_cli.exe", StringComparison.OrdinalIgnoreCase);

        // 1. P1-11: Apply profile LIVE via AMD ADLX — MUST succeed & NOT be simulated before running stress!
        var applyRes = bridge.ApplyProfileLive(profile);
        onProgress?.Invoke(applyRes.Message);
        if (!applyRes.Success || applyRes.SimulatedOnly)
        {
            return new GpuStressRunResult
            {
                Passed = false,
                ToolFailedToLaunch = true,
                Summary = $"Stress GPU annullato: applicazione ADLX non verificata ({applyRes.Message})."
            };
        }

        DateTime startUtc = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        double peakHot = 0, peakEdge = 0, peakDelta = 0, peakPower = 0;
        int peakClk = 0, peakLoad = 0;
        double activeLoadSeconds = 0;
        bool tdrDetected = false;
        bool thermalAbort = false;
        bool procCrashed = false;
        bool toolFailed = false;
        string launchNote = string.Empty;

        Process? proc = StartToolProcess(toolKind, effectiveExe, sec, out string? startError);
        if (proc == null)
        {
            return new GpuStressRunResult
            {
                Passed = false,
                ToolFailedToLaunch = true,
                Summary = $"Impossibile avviare {Path.GetFileName(effectiveExe)}: {startError}"
            };
        }

        // If user explicitly picked superposition_cli.exe (Pro-only!), check if it exits instantly without launching 3D
        if (isSuperpositionCli)
        {
            await Task.Delay(2500, ct);
            if (proc.HasExited && !IsSuperpositionEngineRunning())
            {
                string? fallback = ResolveSuperpositionLauncherFallback(effectiveExe);
                proc.Dispose();
                if (fallback != null)
                {
                    effectiveExe = fallback;
                    launchNote = " (superposition_cli.exe richiede licenza Pro → avviato launcher Superposition.exe)";
                    onProgress?.Invoke("⚠ superposition_cli.exe richiede Superposition Pro: avvio automatico del launcher Superposition.exe — premi RUN!");
                    proc = StartToolProcess(toolKind, effectiveExe, sec, out startError);
                    if (proc == null)
                    {
                        return new GpuStressRunResult
                        {
                            Passed = false,
                            ToolFailedToLaunch = true,
                            Summary = $"superposition_cli.exe richiede licenza Pro e fallback launcher fallito: {startError}"
                        };
                    }
                }
                else
                {
                    return new GpuStressRunResult
                    {
                        Passed = false,
                        ToolFailedToLaunch = true,
                        Summary = "superposition_cli.exe è uscito subito (richiede licenza Superposition PRO). Seleziona Superposition.exe oppure usa FurMark 2!"
                    };
                }
            }
        }

        bool isGuiLauncher = toolKind == GpuStressToolKind.UnigineSuperposition &&
                             !Path.GetFileName(effectiveExe).Equals("superposition_cli.exe", StringComparison.OrdinalIgnoreCase);

        try
        {
            double maxWallSeconds = isGuiLauncher ? sec + 60 : sec; // give user up to 60s to click RUN in free launcher
            DateTime lastTick = DateTime.UtcNow;

            while (sw.Elapsed.TotalSeconds < maxWallSeconds && activeLoadSeconds < sec && !ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                double dt = Math.Clamp((DateTime.UtcNow - lastTick).TotalSeconds, 0.1, 2.0);
                lastTick = DateTime.UtcNow;

                var tel = bridge.ReadLiveTelemetry();
                if (tel.IsLiveData)
                {
                    if (tel.HotspotTempC > peakHot) peakHot = tel.HotspotTempC;
                    if (tel.EdgeTempC > peakEdge) peakEdge = tel.EdgeTempC;
                    if (tel.HotspotDeltaC > peakDelta) peakDelta = tel.HotspotDeltaC;
                    if (tel.CoreClockMHz > peakClk) peakClk = tel.CoreClockMHz;
                    if (tel.GpuLoadPercent > peakLoad) peakLoad = tel.GpuLoadPercent;
                    if (tel.BoardPowerWatts > peakPower) peakPower = tel.BoardPowerWatts;
                }

                // P1-11 (T12): Count active GPU load seconds ONLY when live GPU telemetry proves real load >= 40%!
                bool underLoad = tel.IsLiveData && tel.GpuLoadPercent >= 40;
                if (underLoad)
                {
                    activeLoadSeconds += dt;
                }

                string statusPrefix = isGuiLauncher && activeLoadSeconds < 1.0
                    ? "Launcher aperto — premi RUN in Superposition per avviare il test 3D"
                    : $"Stress GPU ({Path.GetFileName(effectiveExe)}) {activeLoadSeconds:F0}/{sec}s";
                onProgress?.Invoke($"{statusPrefix} • Load {tel.GpuLoadPercent}% • Core {tel.CoreClockMHz} MHz • Hotspot {tel.HotspotTempC:F0}°C (ΔT {peakDelta:F0}°C) • {tel.BoardPowerWatts:F0}W");

                // Thermal Watchdog Abort
                if (tel.HotspotTempC >= bridge.DetectedGpu.Safety.MaxSafeHotspotC)
                {
                    thermalAbort = true;
                    bridge.ResetGpuToStockLive();
                    onProgress?.Invoke($"⚠ ABORT TERMICO GPU: Hotspot {tel.HotspotTempC:F0}°C >= {bridge.DetectedGpu.Safety.MaxSafeHotspotC}°C! Ripristinato Stock.");
                    break;
                }

                // Windows Display Driver Timeout (TDR Event ID 4101)
                if (HasRecentDisplayTdr4101(startUtc))
                {
                    tdrDetected = true;
                    bridge.ResetGpuToStockLive();
                    onProgress?.Invoke("⚠ DRIVER TIMEOUT (TDR 4101) rilevato! Ripristinato Stock in sicurezza.");
                    break;
                }

                if (!IsToolFamilyRunning(toolKind, proc))
                {
                    if (proc.HasExited && proc.ExitCode != 0)
                    {
                        procCrashed = true;
                    }
                    else if (activeLoadSeconds < Math.Max(5.0, sec * 0.70))
                    {
                        // P1-11: Tool exited before covering >= 70% of the requested duration! NEVER treat as PASSED!
                        toolFailed = true;
                    }
                    break;
                }
            }
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                try { bridge.ResetGpuToStockLive(); } catch { }
            }
            if (isGuiLauncher && activeLoadSeconds < 1.0 && !ct.IsCancellationRequested)
            {
                // Keep launcher open if user didn't click RUN yet so they can see what happened
            }
            else
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
            proc.Dispose();
        }

        sw.Stop();
        if (!tdrDetected && HasRecentDisplayTdr4101(startUtc))
        {
            tdrDetected = true;
            bridge.ResetGpuToStockLive();
        }

        // Strict verification (P1-11 / T12): require real GPU load >= 40% covering >= 70% of requested duration + live thermal sensor!
        var verdict = EvaluateGpuStressOutcome(
            applySucceeded: true,
            cancelled: ct.IsCancellationRequested,
            tdrDetected: tdrDetected,
            thermalAbort: thermalAbort,
            procCrashed: procCrashed,
            activeLoadSeconds: activeLoadSeconds,
            requiredSeconds: sec,
            peakGpuLoadPct: peakLoad,
            peakHotspotTempC: peakHot,
            requireThermalSensor: true);
        if (!verdict.Passed && !tdrDetected && !thermalAbort && !procCrashed)
        {
            toolFailed = true;
        }

        bool passed = verdict.Passed;

        // ONLY train RadeonMlEngine when a real test completed with real load & live thermal reading or a real fault happened!
        if (!toolFailed && !ct.IsCancellationRequested && peakHot > 10)
        {
            mlEngine.ObserveGpuTest(bridge.DetectedGpu, profile, passed, peakHot, bridge.LastDriverReadback);
        }

        string learned = mlEngine.GetLearnedLimitsSummary(bridge.DetectedGpu);
        string summary = toolFailed
            ? $"⚠ Nessun carico 3D rilevato da {Path.GetFileName(effectiveExe)} ({activeLoadSeconds:F0}s attivi){launchNote}. Premi RUN nel launcher oppure usa FurMark 2 (automatico CLI)! (AI non modificata)"
            : (passed
                ? $"✓ GPU STABILE ({activeLoadSeconds:F0}s carico reale, 0 TDR) • Load max {peakLoad}% • Picco {peakClk} MHz • Hotspot {peakHot:F0}°C (ΔT {peakDelta:F0}°C) • {peakPower:F0}W • {learned}"
                : (thermalAbort
                    ? $"ABORT TERMICO (Hotspot {peakHot:F0}°C) — GPU ripristinata Stock • {learned}"
                    : (tdrDetected
                        ? $"INSTABILE: Driver Timeout TDR 4101 rilevato! GPU ripristinata Stock • {learned}"
                        : $"INSTABILE: {Path.GetFileName(effectiveExe)} terminato con errore • {learned}")));

        return new GpuStressRunResult
        {
            Passed = passed,
            ToolFailedToLaunch = toolFailed,
            DriverTimeoutTdr4101 = tdrDetected,
            ThermalAbortTriggered = thermalAbort,
            ProcessCrashed = procCrashed,
            PeakHotspotTempC = peakHot,
            PeakEdgeTempC = peakEdge,
            PeakHotspotDeltaC = peakDelta,
            PeakCoreClockMHz = peakClk,
            PeakGpuLoadPercent = peakLoad,
            PeakBoardPowerW = peakPower,
            DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            ActiveLoadSeconds = Math.Round(activeLoadSeconds, 1),
            Summary = summary
        };
    }

    /// <summary>
    /// P1-11 (T12) Deterministic GPU stress test outcome evaluator.
    /// Rejects certification when GPU load stayed below 40%, active load duration failed to cover
    /// >= 70% of requiredSeconds (e.g. 8s out of 120s MUST fail!), or required thermal telemetry was missing.
    /// </summary>
    public static (bool Passed, string Reason) EvaluateGpuStressOutcome(
        bool applySucceeded,
        bool cancelled,
        bool tdrDetected,
        bool thermalAbort,
        bool procCrashed,
        double activeLoadSeconds,
        int requiredSeconds,
        int peakGpuLoadPct,
        double peakHotspotTempC = 65.0,
        bool requireThermalSensor = false)
    {
        if (!applySucceeded) return (false, "Applicazione profilo GPU non verificata");
        if (cancelled) return (false, "Annullato dall'utente");
        if (thermalAbort) return (false, "Abort termico GPU");
        if (tdrDetected) return (false, "Driver Timeout TDR 4101 rilevato");
        if (procCrashed) return (false, "Processo stress GPU terminato con errore");
        if (requireThermalSensor && peakHotspotTempC <= 10.0)
            return (false, "Inconclusive: sensore termico Hotspot GPU assente durante la prova");
        double minLoadSec = Math.Max(Math.Min(requiredSeconds, 5.0), requiredSeconds * 0.70);
        if (peakGpuLoadPct < 40 || activeLoadSeconds < minLoadSec)
            return (false, $"Carico GPU insufficiente (picco {peakGpuLoadPct}%, attivo {activeLoadSeconds:F1}s/{minLoadSec:F1}s min richiesti su {requiredSeconds}s)");
        return (true, "OK");
    }

    private static Process? StartToolProcess(GpuStressToolKind kind, string executablePath, int sec, out string? error)
    {
        error = null;
        string args = BuildArguments(kind, executablePath, sec);
        string workDir = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory;
        bool useShell = kind == GpuStressToolKind.UnigineSuperposition &&
                        !Path.GetFileName(executablePath).Equals("superposition_cli.exe", StringComparison.OrdinalIgnoreCase);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = useShell
            };
            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private const uint EvtQueryChannelPath = 0x1;

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(IntPtr resultSet, uint eventsSize, [Out] IntPtr[] events, uint timeout, uint flags, out uint returned);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtClose(IntPtr handle);

    /// <summary>
    /// Queries Windows System Event Log via native wevtapi.dll (zero NuGet dependencies)
    /// for Display Driver TDR Event ID 4101 ("amdwddmg stopped responding").
    /// </summary>
    public static bool HasRecentDisplayTdr4101(DateTime sinceUtc)
    {
        IntPtr queryHandle = IntPtr.Zero;
        try
        {
            string iso = sinceUtc.AddSeconds(-1).ToString("o");
            string xpath = $"*[System[(EventID=4101) and TimeCreated[@SystemTime>='{iso}']]]";
            queryHandle = EvtQuery(IntPtr.Zero, "System", xpath, EvtQueryChannelPath);
            if (queryHandle == IntPtr.Zero) return false;

            IntPtr[] events = new IntPtr[1];
            bool hasEvent = EvtNext(queryHandle, 1, events, 250, 0, out uint returned) && returned > 0;
            if (hasEvent && events[0] != IntPtr.Zero)
            {
                EvtClose(events[0]);
            }
            return hasEvent;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (queryHandle != IntPtr.Zero) EvtClose(queryHandle);
        }
    }
}
