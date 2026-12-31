using System.Diagnostics;
using System.Runtime.InteropServices;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class IdleCStateCoreResult
{
    public int PhysicalCoreIndex { get; init; }
    public int CurrentCoOffset { get; init; }
    public int TransitionsExecuted { get; init; }
    public int ChecksumErrors { get; init; }
    public int NewWheaErrors { get; init; }
    public bool Passed => ChecksumErrors == 0 && NewWheaErrors == 0 && TransitionsExecuted > 0;
    public int RecommendedCoOffset { get; init; }
    public string Detail { get; init; } = string.Empty;
}

public sealed class IdleCStateVerificationReport
{
    public bool AllCoresPassed => CoreResults.Count > 0 && CoreResults.All(r => r.Passed);
    public bool WasCancelled { get; init; }
    public double ElapsedSeconds { get; init; }
    public IReadOnlyList<IdleCStateCoreResult> CoreResults { get; init; } = Array.Empty<IdleCStateCoreResult>();
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Targeted Idle / Light-Load C-State Curve Optimizer Verifier ("Anti-Reboot a Riposo").
/// Most negative-CO crashes occur at 1–5% load during rapid C0 ↔ C6 boost/sleep transitions,
/// not under steady full load. This service pins a lightweight worker core-by-core and alternates
/// short deterministic compute micro-bursts with deep sleep gaps while watching WHEA &amp; checksums.
/// </summary>
public sealed class IdleCStateVerifierService
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    public async Task<IdleCStateVerificationReport> RunAsync(
        CpuTopologyInfo topology,
        IReadOnlyList<CoreTelemetry> cores,
        WheaMonitorService wheaService,
        int totalDurationSeconds,
        IProgress<(string Status, double Percent)>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(cores);
        ArgumentNullException.ThrowIfNull(wheaService);

        if (cores.Count == 0)
        {
            return new IdleCStateVerificationReport { Summary = "Nessun core rilevato per la verifica Idle C-State." };
        }

        int clampedTotal = Math.Clamp(totalDurationSeconds, cores.Count * 2, 300);
        int secondsPerCore = Math.Max(2, clampedTotal / cores.Count);
        var results = new List<IdleCStateCoreResult>(cores.Count);
        var overallSw = Stopwatch.StartNew();
        bool cancelled = false;

        // Establish deterministic reference digest once before looping cores
        ulong expectedDigest = ComputeDeterministicBurstDigest(0x13579BDF2468ACE0UL);

        for (int i = 0; i < cores.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var core = cores[i];
            int logicalThread = core.LogicalIndices.Count > 0 ? core.LogicalIndices[0] : core.CoreIndex;
            DateTime coreStartUtc = DateTime.UtcNow;

            progress?.Report(($"Verifica Idle/C-State Core #{core.CoreIndex} (CO {core.CurveOptimizerDisplay}) — {i + 1}/{cores.Count}...",
                (i * 100.0) / cores.Count));

            var (transitions, checksumErrors) = await Task.Run(
                () => RunCoreCStateTransitions(logicalThread, secondsPerCore, expectedDigest, ct),
                CancellationToken.None);

            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            // Query any new WHEA events logged during this core's window
            int newWhea = 0;
            try
            {
                var recent = wheaService.QueryRecentWheaEvents(topology, coreStartUtc.AddSeconds(-1), 20);
                newWhea = recent.Count(e => !e.MappedPhysicalCore.HasValue || e.MappedPhysicalCore.Value == core.CoreIndex);
            }
            catch
            {
                // EventLog query failure must not abort verification
            }

            bool passed = checksumErrors == 0 && newWhea == 0 && transitions > 0;
            int recommendedCo = passed
                ? core.CurveOptimizerOffset
                : topology.SafetyEnvelope.ClampCo(core.CurveOptimizerOffset + (newWhea > 0 ? 5 : 3));

            results.Add(new IdleCStateCoreResult
            {
                PhysicalCoreIndex = core.CoreIndex,
                CurrentCoOffset = core.CurveOptimizerOffset,
                TransitionsExecuted = transitions,
                ChecksumErrors = checksumErrors,
                NewWheaErrors = newWhea,
                RecommendedCoOffset = recommendedCo,
                Detail = passed
                    ? $"OK ({transitions} cicli C0↔C6, 0 errori)"
                    : $"INSTABILE IN IDLE: ChecksumErr={checksumErrors}, WHEA={newWhea} → suggerito CO {recommendedCo:+#;-#;0}"
            });

            progress?.Report(($"Core #{core.CoreIndex}: {(passed ? "OK" : "INSTABILE")} ({i + 1}/{cores.Count})",
                ((i + 1) * 100.0) / cores.Count));
        }

        overallSw.Stop();
        int failedCount = results.Count(r => !r.Passed);
        string summary = cancelled
            ? $"Verifica Idle/C-State annullata dopo {results.Count}/{cores.Count} core."
            : failedCount == 0
                ? $"✓ Tutti i {results.Count} core hanno superato i transitori Idle C0↔C6 (0 WHEA, 0 errori checksum in {overallSw.Elapsed.TotalSeconds:F0}s)."
                : $"⚠ Rilevata instabilità Idle C-State su {failedCount}/{results.Count} core! Applica il backoff CO consigliato per prevenire riavvii a riposo.";

        return new IdleCStateVerificationReport
        {
            WasCancelled = cancelled,
            ElapsedSeconds = Math.Round(overallSw.Elapsed.TotalSeconds, 1),
            CoreResults = results,
            Summary = summary
        };
    }

    private static (int Transitions, int ChecksumErrors) RunCoreCStateTransitions(
        int logicalThreadIndex,
        int durationSeconds,
        ulong expectedDigest,
        CancellationToken ct)
    {
        UIntPtr prevAffinity = UIntPtr.Zero;
        bool pinned = false;
        try
        {
            if (logicalThreadIndex >= 0 && logicalThreadIndex < 64)
            {
                prevAffinity = SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(1UL << logicalThreadIndex));
                pinned = prevAffinity != UIntPtr.Zero;
            }

            var sw = Stopwatch.StartNew();
            int transitions = 0;
            int errors = 0;
            int[] sleepPatternMs = { 18, 35, 55, 25, 70, 12 };

            while (sw.Elapsed.TotalSeconds < durationSeconds && !ct.IsCancellationRequested)
            {
                // Phase 1: Micro-burst C0 wake (forces instant V/F boost transition on this exact core)
                ulong digest = ComputeDeterministicBurstDigest(0x13579BDF2468ACE0UL);
                if (digest != expectedDigest)
                {
                    errors++;
                }
                transitions++;

                // Phase 2: Deep idle sleep gap (lets core drop into C6/CC6 power gating before next wake)
                int sleepMs = sleepPatternMs[transitions % sleepPatternMs.Length];
                if (ct.WaitHandle.WaitOne(sleepMs))
                    break;
            }

            return (transitions, errors);
        }
        finally
        {
            if (pinned && prevAffinity != UIntPtr.Zero)
            {
                try { SetThreadAffinityMask(GetCurrentThread(), prevAffinity); } catch { }
            }
        }
    }

    public static ulong ComputeDeterministicBurstDigest(ulong seed)
    {
        ulong x = seed;
        double acc = 1.00000011920929;
        for (int i = 0; i < 48_000; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            acc = Math.FusedMultiplyAdd(acc, 0.99999988, (x & 0xFF) * 1e-6);
            if (acc > 100.0) acc *= 0.25;
        }
        return x ^ (ulong)BitConverter.DoubleToInt64Bits(acc);
    }
}
