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
    public bool DriverTimeoutTdr4101 { get; init; }
    public bool ThermalAbortTriggered { get; init; }
    public bool ProcessCrashed { get; init; }
    public double PeakHotspotTempC { get; init; }
    public double PeakEdgeTempC { get; init; }
    public double PeakHotspotDeltaC { get; init; }
    public int PeakCoreClockMHz { get; init; }
    public double PeakBoardPowerW { get; init; }
    public double DurationSeconds { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Automated External GPU Stress Runner &amp; Auto-Tuner for AMD Radeon RX 6000 / 7000 / 9000:
/// - Auto-detects or offers 1-click official download of Unigine Superposition, Unigine Heaven, or FurMark 2
/// - Applies tuning LIVE via ADL2 Overdrive8 before starting the load
/// - Monitors live Hotspot Temp, Hotspot ΔT (paste health), Windows Display Driver TDR (Event ID 4101),
///   and process exit code every 500ms
/// - Automatically reverts to Stock on thermal abort or driver timeout
/// - AUTOMATICALLY trains RadeonMlEngine (Online SGD) after EVERY test run (zero manual feedback needed!)
/// </summary>
public sealed class RadeonStressAutoTuner
{
    public static IReadOnlyList<GpuStressToolOption> SupportedTools { get; } = new List<GpuStressToolOption>
    {
        new()
        {
            Kind = GpuStressToolKind.UnigineSuperposition,
            DisplayName = "Unigine Superposition (Consigliato — Shader/Gaming reale)",
            OfficialDownloadUrl = "https://benchmark.unigine.com/superposition",
            Description = "Simula carichi 3D gaming pesanti + VRAM: il miglior test per verificare undervolt RDNA 2/3/4."
        },
        new()
        {
            Kind = GpuStressToolKind.FurMark2,
            DisplayName = "FurMark 2 (Stress Termico VRM / Hotspot & Power Limit)",
            OfficialDownloadUrl = "https://geeks3d.com/furmark/downloads/",
            Description = "Leggero (~18 MB), perfetto per testare Power Limit, Hotspot ΔT e salute pasta termica in 30–60s."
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
            GpuStressToolKind.UnigineSuperposition => new[]
            {
                @"C:\Program Files\Unigine\Superposition Benchmark\bin\superposition_cli.exe",
                @"C:\Program Files\Unigine\Superposition Benchmark\Superposition.exe",
                @"C:\Program Files (x86)\Unigine\Superposition Benchmark\bin\superposition_cli.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"RyzenTuner\GpuTools\Superposition\bin\superposition_cli.exe")
            },
            GpuStressToolKind.UnigineHeaven => new[]
            {
                @"C:\Program Files (x86)\Unigine\Heaven Benchmark 4.0\bin\heaven.exe",
                @"C:\Program Files\Unigine\Heaven Benchmark 4.0\bin\heaven.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"RyzenTuner\GpuTools\Heaven\bin\heaven.exe")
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

    public static string BuildArguments(GpuStressToolKind kind, string exePath, int durationSeconds)
    {
        string file = Path.GetFileName(exePath).ToLowerInvariant();
        return kind switch
        {
            GpuStressToolKind.FurMark2 when file == "furmark.exe" =>
                $"--demo furmark-gl --width 1920 --height 1080 --max-time {durationSeconds} --benchmark",
            GpuStressToolKind.UnigineSuperposition when file.Contains("cli") =>
                "-mode default -preset high -api directx",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Runs a live GPU stability test using the selected external tool, monitors ADL2 Overdrive8
    /// Hotspot/Edge/Power + Windows Display TDR Event ID 4101, auto-reverts on danger,
    /// and AUTOMATICALLY trains RadeonMlEngine on the outcome!
    /// </summary>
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
                Summary = "Tool GPU esterno non trovato: clicca 'Scarica Tool (1-Click)' o seleziona l'eseguibile (.exe) di Superposition / FurMark 2 / Heaven."
            };
        }

        // 1. Apply profile LIVE via ADL2 Overdrive8
        var applyRes = bridge.ApplyProfileLive(profile);
        onProgress?.Invoke(applyRes.Message);

        DateTime startUtc = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        double peakHot = 0, peakEdge = 0, peakDelta = 0, peakPower = 0;
        int peakClk = 0;
        bool tdrDetected = false;
        bool thermalAbort = false;
        bool procCrashed = false;

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = BuildArguments(toolKind, executablePath, sec),
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false
        };

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new GpuStressRunResult { Passed = false, Summary = $"Impossibile avviare {Path.GetFileName(executablePath)}: {ex.Message}" };
        }

        try
        {
            while (sw.Elapsed.TotalSeconds < sec && !ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                var tel = bridge.ReadLiveTelemetry();
                if (tel.IsLiveData)
                {
                    if (tel.HotspotTempC > peakHot) peakHot = tel.HotspotTempC;
                    if (tel.EdgeTempC > peakEdge) peakEdge = tel.EdgeTempC;
                    if (tel.HotspotDeltaC > peakDelta) peakDelta = tel.HotspotDeltaC;
                    if (tel.CoreClockMHz > peakClk) peakClk = tel.CoreClockMHz;
                    if (tel.BoardPowerWatts > peakPower) peakPower = tel.BoardPowerWatts;
                }

                onProgress?.Invoke($"Stress GPU ({Path.GetFileName(executablePath)}) {sw.Elapsed.TotalSeconds:F0}/{sec}s • Core {tel.CoreClockMHz} MHz • Hotspot {tel.HotspotTempC:F0}°C (ΔT {tel.HotspotDeltaC:F0}°C) • {tel.BoardPowerWatts:F0}W");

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

                if (proc.HasExited)
                {
                    if (proc.ExitCode != 0)
                    {
                        procCrashed = true;
                    }
                    break;
                }
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }

        sw.Stop();
        if (!tdrDetected && HasRecentDisplayTdr4101(startUtc))
        {
            tdrDetected = true;
            bridge.ResetGpuToStockLive();
        }

        bool passed = !tdrDetected && !thermalAbort && !procCrashed && !ct.IsCancellationRequested;

        // AUTOMATIC RDNA AI TRAINING (Online SGD — zero manual feedback needed!)
        mlEngine.ObserveGpuTest(profile, bridge.DetectedGpu.Safety, passed, peakHot > 10 ? peakHot : 75.0);

        string summary = passed
            ? $"GPU STABILE ({sw.Elapsed.TotalSeconds:F0}s, 0 TDR) • Picco {peakClk} MHz • Hotspot {peakHot:F0}°C (ΔT {peakDelta:F0}°C) • {peakPower:F0}W — Radeon AI addestrata automaticamente!"
            : (thermalAbort
                ? $"ABORT TERMICO (Hotspot {peakHot:F0}°C) — GPU ripristinata Stock e AI aggiornata automaticamente."
                : (tdrDetected
                    ? $"INSTABILE: Driver Timeout TDR 4101 rilevato! GPU ripristinata Stock e Radeon AI ammorbidita automaticamente."
                    : $"INSTABILE: {Path.GetFileName(executablePath)} terminato con errore — Radeon AI aggiornata automaticamente."));

        return new GpuStressRunResult
        {
            Passed = passed,
            DriverTimeoutTdr4101 = tdrDetected,
            ThermalAbortTriggered = thermalAbort,
            ProcessCrashed = procCrashed,
            PeakHotspotTempC = peakHot,
            PeakEdgeTempC = peakEdge,
            PeakHotspotDeltaC = peakDelta,
            PeakCoreClockMHz = peakClk,
            PeakBoardPowerW = peakPower,
            DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            Summary = summary
        };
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
