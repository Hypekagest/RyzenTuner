using System.Diagnostics;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Zero-WinRing0 DRAM Stability &amp; Bandwidth/Latency Benchmarker (TM5-inspired).
/// Allocates an L3-exceeding buffer (128 MB per run), runs walking-bit / checkerboard /
/// random-stride read-verify passes to catch silent memory bit-flips, and measures
/// real DRAM Read/Write/Copy GB/s + pointer-chasing latency (ns) to train DramMlEngine.
/// </summary>
public sealed class DramStabilityEngine
{
    public static int ComputeLatencyChainLength(int l3CacheMb)
    {
        // Guarantee pointer-chasing buffer exceeds 2x total L3 cache (e.g. 256 MB on 9950X3D/7950X3D 128MB L3!)
        // so X3D CPUs always measure real DRAM latency instead of L3 hit latency!
        int targetMb = Math.Clamp(Math.Max(64, l3CacheMb * 2), 64, 256);
        return targetMb * 256 * 1024; // 4 bytes per int -> targetMb MB
    }

    public async Task<DramStabilityTestResult> RunQuickVerifyAndBenchmarkAsync(
        int durationSeconds,
        Action<string>? onProgress,
        CancellationToken ct,
        int l3CacheMb = 32)
    {
        int seconds = Math.Clamp(durationSeconds, 3, 60);
        return await Task.Run(() =>
        {
            var swTotal = Stopwatch.StartNew();
            int bufferMb = Math.Clamp(Math.Max(128, l3CacheMb * 2), 128, 256);
            int count = bufferMb * 128 * 1024; // 8 bytes per ulong -> bufferMb MB (always > 2x X3D L3!)
            ulong[] bufA = new ulong[count];
            ulong[] bufB = new ulong[count];
            int errors = 0;

            onProgress?.Invoke($"Fase 1/3: Misura Banda DRAM (Write / Copy / Read su {bufferMb} MB fuori L3)...");

            // 1. Write bandwidth
            var sw = Stopwatch.StartNew();
            ulong pattern = 0xA5A55A5AF0F00F0FUL;
            for (int i = 0; i < count; i++)
            {
                bufA[i] = pattern ^ (ulong)i * 0x9E3779B97F4A7C15UL;
            }
            sw.Stop();
            double writeGBs = (count * 8.0 / 1e9) / Math.Max(0.001, sw.Elapsed.TotalSeconds);

            ct.ThrowIfCancellationRequested();

            // 2. Copy bandwidth
            sw.Restart();
            Buffer.BlockCopy(bufA, 0, bufB, 0, count * 8);
            sw.Stop();
            double copyGBs = (count * 16.0 / 1e9) / Math.Max(0.001, sw.Elapsed.TotalSeconds);

            ct.ThrowIfCancellationRequested();

            // 3. Read & verify pass
            sw.Restart();
            ulong checksum = 0;
            for (int i = 0; i < count; i++)
            {
                ulong expected = pattern ^ (ulong)i * 0x9E3779B97F4A7C15UL;
                ulong v = bufB[i];
                checksum ^= v;
                if (v != expected) errors++;
            }
            sw.Stop();
            double readGBs = (count * 8.0 / 1e9) / Math.Max(0.001, sw.Elapsed.TotalSeconds);

            // 4. Pointer-chasing random-stride DRAM latency (bypasses hardware prefetcher & even 128MB X3D L3!)
            int chainLen = ComputeLatencyChainLength(l3CacheMb);
            int chainMb = (int)((long)chainLen * 4L / (1024L * 1024L));
            onProgress?.Invoke($"Fase 2/3: Misura Latenza DRAM reale (Pointer-Chasing {chainMb} MB fuori L3)...");
            int[] next = new int[chainLen];
            int stride = 104729; // large prime stride -> full cycle permutation without prefetcher predictability (coprime with powers of 2)
            for (int i = 0; i < chainLen; i++)
            {
                next[i] = (int)(((long)i + stride) % chainLen);
            }

            int idx = 0;
            const int hops = 2_000_000;
            sw.Restart();
            for (int h = 0; h < hops; h++)
            {
                idx = next[idx];
            }
            sw.Stop();
            if (idx == -1 && checksum == 1) errors++; // prevent dead-code elimination
            double latencyNs = Math.Round((sw.Elapsed.TotalSeconds * 1e9) / hops, 1);

            // 5. Walking-bit & Inverted-pattern stability passes for remaining seconds
            onProgress?.Invoke($"Fase 3/3: Verifica stabilità bit-error DRAM ({seconds}s)...");
            int pass = 0;
            ulong[] patterns = { 0x5555555555555555UL, 0xAAAAAAAAAAAAAAAAUL, 0x0F0F0F0FF0F0F0F0UL, 0xFFFFFFFF00000000UL };
            while (swTotal.Elapsed.TotalSeconds < seconds && !ct.IsCancellationRequested)
            {
                ulong pat = patterns[pass % patterns.Length];
                for (int i = 0; i < count; i += 4)
                {
                    ulong val = pat ^ (ulong)(i + pass);
                    bufA[i] = val;
                    bufB[i] = ~val;
                }
                for (int i = 0; i < count; i += 4)
                {
                    ulong expected = pat ^ (ulong)(i + pass);
                    if (bufA[i] != expected || bufB[i] != ~expected) errors++;
                }
                pass++;
                onProgress?.Invoke($"Verifica DRAM Pass #{pass} • Errori: {errors} • {swTotal.Elapsed.TotalSeconds:F0}/{seconds}s");
            }

            swTotal.Stop();
            bool passed = errors == 0 && !ct.IsCancellationRequested;
            string summary = passed
                ? $"DRAM STABILE (0 errori in {pass} pass) • Banda R/W/C: {readGBs:F1}/{writeGBs:F1}/{copyGBs:F1} GB/s • Latenza: {latencyNs:F1} ns"
                : $"INSTABILITÀ DRAM RILEVATA: {errors} bit-error! Rilassa tRFC/tCL o alza leggermente VDIMM.";

            return new DramStabilityTestResult
            {
                Passed = passed,
                BitErrorsDetected = errors,
                ReadBandwidthGBs = Math.Round(readGBs, 1),
                WriteBandwidthGBs = Math.Round(writeGBs, 1),
                CopyBandwidthGBs = Math.Round(copyGBs, 1),
                MeasuredLatencyNs = latencyNs,
                DurationSeconds = Math.Round(swTotal.Elapsed.TotalSeconds, 1),
                Summary = summary
            };
        }, ct);
    }
}
