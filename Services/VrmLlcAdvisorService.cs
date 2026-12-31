using System.Diagnostics;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Auto-Calibrazione LLC / VRM Advisor (Feature #10).
/// Runs a controlled 10-second 2-stage test (Idle baseline -> Multi-Core Load) to measure
/// real SVI2 Vdroop (mV) and VRM Load-Line Impedance (mOhm = dV / dI), then recommends
/// the optimal motherboard BIOS LLC level and estimated MHz/mV headroom gain.
/// </summary>
public sealed class VrmLlcAdvisorService
{
    public async Task<VrmLlcAdviceResult> RunCalibrationAsync(
        Func<LiveHardwareSensors> readSensors,
        int logicalThreads,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        onProgress?.Invoke("Fase 1/2: Misura baseline Idle Vcore SVI2 (3s)...");
        var idleVcores = new List<double>();
        var idleAmps = new List<double>();

        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            var s = readSensors();
            // P1-08: Ignore cached/stale fallback & non-actual VID fallback readings!
            if (s.IsLiveSmuData && !s.IsCachedFallback && s.VcoreIsActual && s.VcoreVolts.HasValue && s.VcoreVolts.Value > 0.5)
                idleVcores.Add(s.VcoreVolts.Value);
            if (s.IsLiveSmuData && !s.IsCachedFallback && s.TdcAmps.HasValue && s.TdcAmps.Value > 0.1)
                idleAmps.Add(s.TdcAmps.Value);
            await Task.Delay(500, ct);
        }

        onProgress?.Invoke("Fase 2/2: Carico multi-core controllato per misura Vdroop e impedenza VRM (7s)...");
        using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int workers = Math.Clamp(logicalThreads, 2, 32);
        var tasks = new List<Task>(workers);

        for (int w = 0; w < workers; w++)
        {
            tasks.Add(Task.Run(() =>
            {
                double x = 1.00013, y = 0.99991;
                while (!loadCts.IsCancellationRequested)
                {
                    for (int k = 0; k < 25_000; k++)
                    {
                        x = x * 1.0000001 + y * 0.0000002;
                        y = (y + x) * 0.4999999;
                    }
                    if (double.IsNaN(x)) x = 1.00013;
                }
            }, loadCts.Token));
        }

        var loadVcores = new List<double>();
        var loadVids = new List<double>();
        var loadAmps = new List<double>();

        try
        {
            // Let VRM settle for 1.5s then sample for 5.5s
            await Task.Delay(1500, ct);
            for (int i = 0; i < 11; i++)
            {
                ct.ThrowIfCancellationRequested();
                var s = readSensors();
                if (s.IsLiveSmuData && !s.IsCachedFallback && s.VcoreIsActual && s.VcoreVolts.HasValue && s.VcoreVolts.Value > 0.5)
                    loadVcores.Add(s.VcoreVolts.Value);
                if (s.IsLiveSmuData && !s.IsCachedFallback && s.RequestedVidVolts.HasValue && s.RequestedVidVolts.Value > 0.5)
                    loadVids.Add(s.RequestedVidVolts.Value);
                if (s.IsLiveSmuData && !s.IsCachedFallback && s.TdcAmps.HasValue && s.TdcAmps.Value > 1.0)
                    loadAmps.Add(s.TdcAmps.Value);
                await Task.Delay(500, ct);
            }
        }
        finally
        {
            loadCts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
        }

        double idleV = idleVcores.Count > 0 ? idleVcores.Average() : 0;
        double loadV = loadVcores.Count > 0 ? loadVcores.Average() : 0;
        double loadVid = loadVids.Count > 0 ? loadVids.Average() : 0;
        double avgAmps = loadAmps.Count > 0 ? loadAmps.Average() : 0;
        double idleA = idleAmps.Count > 0 ? idleAmps.Average() : 8.0;

        return ComputeAdvice(idleV, loadV, loadVid, avgAmps, idleA);
    }

    public static VrmLlcAdviceResult ComputeAdvice(
        double idleVcoreV,
        double loadVcoreV,
        double loadVidV,
        double loadAmps,
        double idleAmps = 8.0)
    {
        if (loadVcoreV <= 0.5 || (loadVidV <= 0.5 && idleVcoreV <= 0.5))
        {
            return new VrmLlcAdviceResult
            {
                Success = false,
                CurrentLlcGrade = "Dati insufficienti per valutare la LLC",
                RecommendedBiosLlc = "Verifica sensori SVI2 reali (PawnIO + ZenStates-Core)",
                ExpectedGainSummary = "Manca una lettura reale di Vcore SVI2 o della tensione di riferimento (VID/Idle): impossibile valutare in modo affidabile il Vdroop/LLC.",
                AccentColorHex = "#E5A93C"
            };
        }

        double referenceV = loadVidV > 0.5 ? loadVidV : idleVcoreV;
        double vdroopMv = Math.Round((referenceV - loadVcoreV) * 1000.0, 1);
        double deltaAmps = Math.Max(10.0, loadAmps - idleAmps);
        double? rLl = loadAmps >= 12.0 && vdroopMv > 0
            ? Math.Round(vdroopMv / deltaAmps, 2)
            : null;

        if (vdroopMv < 5.0)
        {
            return new VrmLlcAdviceResult
            {
                Success = true,
                IdleVcoreV = idleVcoreV,
                LoadVcoreV = loadVcoreV,
                LoadVidV = loadVidV,
                MeasuredVdroopMv = vdroopMv,
                LoadCurrentAmps = loadAmps,
                VrmImpedanceMilliohm = rLl,
                CurrentLlcGrade = "LLC Troppo Aggressivo (Rischio Overshoot)",
                RecommendedBiosLlc = "Abbassa LLC di 1-2 livelli (es. ASUS Level 3 / MSI Mode 4 / Gigabyte Medium)",
                ExpectedGainSummary = $"Vdroop quasi nullo ({vdroopMv:F1} mV): una linea piatta può generare picchi transitori (overshoot) al rilascio del carico. Un Vdroop naturale di 20–35 mV protegge il silicio e stabilizza i transitori.",
                AccentColorHex = "#E05D66"
            };
        }

        if (vdroopMv <= 38.0)
        {
            return new VrmLlcAdviceResult
            {
                Success = true,
                IdleVcoreV = idleVcoreV,
                LoadVcoreV = loadVcoreV,
                LoadVidV = loadVidV,
                MeasuredVdroopMv = vdroopMv,
                LoadCurrentAmps = loadAmps,
                VrmImpedanceMilliohm = rLl,
                CurrentLlcGrade = "LLC Ottimale",
                RecommendedBiosLlc = "Mantieni l'attuale livello LLC nel BIOS (curva bilanciata)",
                ExpectedGainSummary = $"Vdroop misurato -{vdroopMv:F1} mV{(rLl.HasValue ? $" (Impedenza VRM {rLl:F2} mΩ)" : "")}: eccellente equilibrio tra stabilità sotto carico e assenza di overshoot transitorio.",
                AccentColorHex = "#43C481"
            };
        }

        if (vdroopMv <= 62.0)
        {
            return new VrmLlcAdviceResult
            {
                Success = true,
                IdleVcoreV = idleVcoreV,
                LoadVcoreV = loadVcoreV,
                LoadVidV = loadVidV,
                MeasuredVdroopMv = vdroopMv,
                LoadCurrentAmps = loadAmps,
                VrmImpedanceMilliohm = rLl,
                CurrentLlcGrade = "Vdroop Moderato",
                RecommendedBiosLlc = "Alza LLC di 1 step (es. ASUS Level 3 / MSI Mode 3-4 / Gigabyte High)",
                ExpectedGainSummary = $"Vdroop di -{vdroopMv:F1} mV{(rLl.HasValue ? $" ({rLl:F2} mΩ)" : "")}: stringere LLC di 1 livello può ridurre il calo di ~20 mV e farti guadagnare +25/50 MHz stabili o -3/-4 punti extra di Curve Optimizer.",
                AccentColorHex = "#E5A93C"
            };
        }

        return new VrmLlcAdviceResult
        {
            Success = true,
            IdleVcoreV = idleVcoreV,
            LoadVcoreV = loadVcoreV,
            LoadVidV = loadVidV,
            MeasuredVdroopMv = vdroopMv,
            LoadCurrentAmps = loadAmps,
            VrmImpedanceMilliohm = rLl,
            CurrentLlcGrade = "Vdroop Elevato (VRM Morbido)",
            RecommendedBiosLlc = "Imposta LLC Medio-Alto (es. ASUS Level 4 / MSI Mode 3 / Gigabyte Turbo)",
            ExpectedGainSummary = $"Vdroop importante di -{vdroopMv:F1} mV{(rLl.HasValue ? $" ({rLl:F2} mΩ)" : "")}: la tensione cala sensibilmente sotto carico. Alzare LLC ridurrà il Vdroop di ~30–40 mV evitando Clock Stretching e guadagnando +50–75 MHz stabili.",
            AccentColorHex = "#E05D66"
        };
    }
}
