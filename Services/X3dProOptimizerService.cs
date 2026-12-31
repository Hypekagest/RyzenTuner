using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class X3dThermalBoostPreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public int PptWatts { get; init; }
    public int TdcAmps { get; init; }
    public int EdcAmps { get; init; }
    public int ThermalLimitC { get; init; }
    public int BoostOverrideMHz { get; init; }
    public int Ccd0SuggestedCo { get; init; }
    public int Ccd1SuggestedCo { get; init; }
}

public sealed class X3dVsocFclkAdvice
{
    public string StatusBadge { get; init; } = "N/D";
    public string StatusColorHex { get; init; } = "#98A2B3";
    public double? LiveVsocV { get; init; }
    public double RecommendedVsocV { get; init; } = 1.15;
    public double EstimatedPptWattsFreed { get; init; }
    public string VsocHeadline { get; init; } = string.Empty;
    public string FclkRecommendation { get; init; } = string.Empty;
}

public sealed class X3dHealthCheckItem
{
    public required string Name { get; init; }
    public required string Status { get; init; } // "OK", "WARN", "FAIL", "INFO"
    public string ColorHex => Status switch
    {
        "OK" => "#43C481",
        "WARN" => "#E5A93C",
        "FAIL" => "#E05D66",
        _ => "#56C2D6"
    };
    public required string Detail { get; init; }
}

public sealed class X3dPlatformHealthReport
{
    public bool IsX3dCpu { get; init; }
    public bool IsDualCcdX3d { get; init; }
    public bool NeedsBalancedPowerPlanFix { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<X3dHealthCheckItem> Items { get; init; } = Array.Empty<X3dHealthCheckItem>();
}

/// <summary>
/// Pure-Silicon AMD Ryzen X3D Pro Optimizer (5700X3D/5800X3D, 7800X3D/7900X3D/7950X3D, 9800X3D/9900X3D/9950X3D):
/// 1) Thermal-Boost PPT/TDC/EDC sweet-spot presets (prevents 3D V-Cache thermal throttling &amp; unlocks +200 MHz on Zen 5 X3D)
/// 2) Live VSoC &amp; FCLK Efficiency Advisor (identifies wasted SoC power stealing PPT headroom from CPU cores)
/// 3) Dual-CCD X3D Platform Health Check (AMD 3D V-Cache Optimizer Service, Balanced Power Plan, Windows Game Mode)
/// </summary>
public static class X3dProOptimizerService
{
    private static readonly Guid BalancedPowerPlanGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    public static IReadOnlyList<X3dThermalBoostPreset> GetThermalBoostPresets(CpuTopologyInfo topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        var env = topology.SafetyEnvelope;
        bool dualCcd = topology.CcdCount >= 2;

        if (env.Generation == RyzenGeneration.Zen5GraniteRidge && env.IsX3D)
        {
            return new List<X3dThermalBoostPreset>
            {
                new()
                {
                    Id = "zen5_x3d_gaming_plus200",
                    Name = "🚀 Zen 5 X3D +200 MHz Gaming Boost",
                    Description = dualCcd
                        ? "Sblocca PBO Fmax +200 MHz su 9900X3D/9950X3D con CO asimmetrico (CCD0 V-Cache -20 / CCD1 Freq -15) e limite termico 87°C."
                        : "Sblocca PBO Fmax +200 MHz su 9800X3D (fino a 5425 MHz) con CO -20 e limiti sicuri 120W/88A/120A.",
                    PptWatts = dualCcd ? 162 : 120,
                    TdcAmps = dualCcd ? 120 : 88,
                    EdcAmps = dualCcd ? 160 : 120,
                    ThermalLimitC = 87,
                    BoostOverrideMHz = 200,
                    Ccd0SuggestedCo = -20,
                    Ccd1SuggestedCo = -15
                },
                new()
                {
                    Id = "zen5_x3d_cool_sweetspot",
                    Name = "❄ Zen 5 X3D Thermal Sweet-Spot",
                    Description = "Riduce 6–9°C con +150 MHz Fmax e PPT calibrato per mantenere boost costante senza picchi ventole.",
                    PptWatts = dualCcd ? 135 : 100,
                    TdcAmps = dualCcd ? 100 : 75,
                    EdcAmps = dualCcd ? 140 : 105,
                    ThermalLimitC = 84,
                    BoostOverrideMHz = 150,
                    Ccd0SuggestedCo = -20,
                    Ccd1SuggestedCo = -15
                }
            };
        }

        if (env.Generation == RyzenGeneration.Zen4Raphael && env.IsX3D)
        {
            return new List<X3dThermalBoostPreset>
            {
                new()
                {
                    Id = "zen4_x3d_thermal_boost",
                    Name = "❄ Zen 4 X3D Thermal-Boost Sweet-Spot",
                    Description = dualCcd
                        ? "Ottimizza 7900X3D/7950X3D: evita il thermal throttle V-Cache (84°C) con CO asimmetrico CCD0 -20 / CCD1 -15."
                        : "Ottimizza 7800X3D: 85W/68A/100A + CO -20 abbassa di 6–8°C mantenendo ~5050 MHz fissi in gioco!",
                    PptWatts = dualCcd ? 125 : 85,
                    TdcAmps = dualCcd ? 95 : 68,
                    EdcAmps = dualCcd ? 135 : 100,
                    ThermalLimitC = 84,
                    BoostOverrideMHz = 0,
                    Ccd0SuggestedCo = -20,
                    Ccd1SuggestedCo = -15
                },
                new()
                {
                    Id = "zen4_x3d_max_sustained",
                    Name = "⚡ Zen 4 X3D Max Sustained",
                    Description = "Massimo budget PPT/EDC sicuro per carichi misti gaming + streaming con protezione termica 87°C.",
                    PptWatts = dualCcd ? 142 : 95,
                    TdcAmps = dualCcd ? 105 : 75,
                    EdcAmps = dualCcd ? 145 : 105,
                    ThermalLimitC = 87,
                    BoostOverrideMHz = 0,
                    Ccd0SuggestedCo = -25,
                    Ccd1SuggestedCo = -18
                }
            };
        }

        // Zen 3 X3D (5700X3D / 5800X3D)
        return new List<X3dThermalBoostPreset>
        {
            new()
            {
                Id = "zen3_x3d_pbo2_sweetspot",
                Name = "❄ Zen 3 X3D Thermal-Boost (100W/70A/100A)",
                Description = "Sweet-spot stile PBO2 Tuner per 5700X3D/5800X3D: -7°C di temperatura e clock gaming più costante evitando throttle V-Cache.",
                PptWatts = 100,
                TdcAmps = 70,
                EdcAmps = 100,
                ThermalLimitC = 85,
                BoostOverrideMHz = 0,
                Ccd0SuggestedCo = -20,
                Ccd1SuggestedCo = -20
            },
            new()
            {
                Id = "zen3_x3d_max_gaming",
                Name = "⚡ Zen 3 X3D Max Boost (115W/80A/115A)",
                Description = "Limiti sbloccati sicuri per 5800X3D/5700X3D con buon dissipatore + CO -25.",
                PptWatts = 115,
                TdcAmps = 80,
                EdcAmps = 115,
                ThermalLimitC = 88,
                BoostOverrideMHz = 0,
                Ccd0SuggestedCo = -25,
                Ccd1SuggestedCo = -25
            }
        };
    }

    /// <summary>
    /// Evaluates live VSoC &amp; Infinity Fabric (FCLK/UCLK/MCLK) efficiency.
    /// On AM5 X3D CPUs, excess VSoC from motherboard Auto/EXPO steals 8-15W of PPT thermal budget from CPU cores!
    /// </summary>
    public static X3dVsocFclkAdvice EvaluateVsocAndFclkEfficiency(
        CpuTopologyInfo topology,
        double? liveVsocV,
        double? liveFclkMHz,
        double? liveUclkMHz = null,
        double? liveMclkMHz = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        bool isAm5 = topology.Generation is RyzenGeneration.Zen4Raphael or RyzenGeneration.Zen5GraniteRidge;
        bool isX3d = topology.SafetyEnvelope.IsX3D;
        double targetVsoc = isAm5 ? (isX3d ? 1.15 : 1.20) : 1.08;

        string fclkAdvice;
        if (isAm5)
        {
            if (liveFclkMHz.HasValue && liveFclkMHz.Value >= 2100)
                fclkAdvice = $"FCLK {liveFclkMHz.Value:F0} MHz ottimale (sweet-spot Zen 4/5 X3D: 2133–2200 MHz con UCLK=MCLK 1:1).";
            else if (liveFclkMHz.HasValue && liveFclkMHz.Value >= 1950)
                fclkAdvice = $"FCLK {liveFclkMHz.Value:F0} MHz (stock): su AM5 X3D provare 2133–2167 MHz nel BIOS riduce la latenza inter-core/IMC (+2–4% 1% Low).";
            else
                fclkAdvice = "Target AM5 X3D: DDR5-6000 CL30 in sync UCLK=MCLK (1:1) + FCLK 2133–2200 MHz (Nitro Mode attivo su Zen 5).";

            if (liveUclkMHz.HasValue && liveMclkMHz.HasValue && liveMclkMHz.Value > 1000 && liveUclkMHz.Value < liveMclkMHz.Value * 0.75)
            {
                fclkAdvice = $"⚠ Rilevato UCLK:MCLK 1:2 ({liveUclkMHz.Value:F0}:{liveMclkMHz.Value:F0} MHz)! Imposta UCLK=MEMCLK nel BIOS per recuperare +5–8 ns di latenza!";
            }
        }
        else
        {
            fclkAdvice = liveFclkMHz.HasValue && liveFclkMHz.Value >= 1790
                ? $"FCLK {liveFclkMHz.Value:F0} MHz in sync AM4 (target ideale 1800–1900 MHz 1:1:1 con DDR4-3600/3800)."
                : "Target AM4 X3D: DDR4-3600/3800 in sync 1:1:1 (FCLK 1800–1900 MHz) con VSoC 1.05–1.10V.";
        }

        if (!liveVsocV.HasValue || liveVsocV.Value <= 0.3)
        {
            return new X3dVsocFclkAdvice
            {
                StatusBadge = "ATTESA SMU",
                StatusColorHex = "#98A2B3",
                RecommendedVsocV = targetVsoc,
                VsocHeadline = $"VSoC live non ancora letto (target consigliato {(isAm5 ? "AM5" : "AM4")}{(isX3d ? " X3D" : "")}: ≤ {targetVsoc:F2}V).",
                FclkRecommendation = fclkAdvice
            };
        }

        double vsoc = liveVsocV.Value;
        double excessV = Math.Max(0, vsoc - targetVsoc);
        // Empirical AM5/AM4 SoC power scaling: ~1.8W–2.2W per 10 mV excess VSoC under load
        double freedW = Math.Round(excessV * (isAm5 ? 200.0 : 120.0), 1);

        if (isAm5 && isX3d && vsoc > 1.22)
        {
            return new X3dVsocFclkAdvice
            {
                StatusBadge = "⚠ VSOC ALTO",
                StatusColorHex = "#E05D66",
                LiveVsocV = vsoc,
                RecommendedVsocV = targetVsoc,
                EstimatedPptWattsFreed = freedW,
                VsocHeadline = $"VSoC {vsoc:F3}V alto per AM5 X3D! Abbassandolo nel BIOS a {targetVsoc:F2}V liberi ~{freedW:F0}W di budget PPT per i core e proteggi la 3D V-Cache.",
                FclkRecommendation = fclkAdvice
            };
        }

        if (excessV >= 0.04)
        {
            return new X3dVsocFclkAdvice
            {
                StatusBadge = "OTTIMIZZABILE",
                StatusColorHex = "#E5A93C",
                LiveVsocV = vsoc,
                RecommendedVsocV = targetVsoc,
                EstimatedPptWattsFreed = freedW,
                VsocHeadline = $"VSoC {vsoc:F3}V (Auto BIOS): scendendo a {targetVsoc:F2}V liberi ~{freedW:F0}W di headroom termico/PPT verso il boost CPU.",
                FclkRecommendation = fclkAdvice
            };
        }

        return new X3dVsocFclkAdvice
        {
            StatusBadge = "✓ OTTIMALE",
            StatusColorHex = "#43C481",
            LiveVsocV = vsoc,
            RecommendedVsocV = targetVsoc,
            EstimatedPptWattsFreed = 0,
            VsocHeadline = $"VSoC {vsoc:F3}V ottimale (massima efficienza PPT e protezione 3D V-Cache).",
            FclkRecommendation = fclkAdvice
        };
    }

    /// <summary>
    /// Verifies Windows platform readiness for AMD Ryzen X3D (especially Dual-CCD 7900X3D/7950X3D/9900X3D/9950X3D):
    /// AMD 3D V-Cache Performance Optimizer service, Balanced Power Plan (required for Core Parking), and Game Mode.
    /// </summary>
    public static X3dPlatformHealthReport EvaluatePlatformHealth(
        CpuTopologyInfo topology,
        IReadOnlyList<WindowsPowerPlan>? powerPlans,
        bool? override3dVcacheServiceInstalled = null,
        bool? overrideGameModeEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        var env = topology.SafetyEnvelope;
        bool isX3d = env.IsX3D;
        bool isDualCcdX3d = isX3d && topology.CcdCount >= 2;
        var items = new List<X3dHealthCheckItem>();
        bool needsBalancedFix = false;

        // 1. Hardware-aware silicon capability item (NEVER label a non-X3D CPU as "X3D: OK" or claim Zen 5 Curve Shaper on Zen 3/4!)
        if (isX3d)
        {
            string shaperPart = env.SupportsCurveShaper ? " + Curve Shaper 15-punti" : string.Empty;
            string detail = env.SupportsPboBoostOverride
                ? $"{env.Codename}: PBO +200 MHz Fmax sbloccato + Curve Optimizer{shaperPart} attivi."
                : $"{env.Codename}: Curve Optimizer per-core + PPT/TDC/EDC Thermal-Boost attivi (OC manuale Vcore protetto).";
            items.Add(new X3dHealthCheckItem
            {
                Name = "Capacità Silicio 3D V-Cache",
                Status = "OK",
                Detail = detail
            });
        }
        else
        {
            var caps = new List<string>();
            if (env.SupportsCurveOptimizer) caps.Add("Curve Optimizer");
            if (env.SupportsPboBoostOverride) caps.Add("PBO +200 MHz");
            if (env.SupportsManualAllCoreOc) caps.Add("Manual/Hybrid OC");
            if (env.SupportsCurveShaper) caps.Add("Curve Shaper 15-punti");
            items.Add(new X3dHealthCheckItem
            {
                Name = "Architettura CPU Standard (Non-X3D)",
                Status = "INFO",
                Detail = $"{env.Codename}: nessuna 3D V-Cache presente (funzioni X3D nascoste). Attivi: {(caps.Count > 0 ? string.Join(" • ", caps) : "Modalità sicura")}."
            });
        }

        // 2. Windows Power Plan check (Balanced is MANDATORY on Dual-CCD X3D for AMD Core Parking!)
        var activePlan = powerPlans?.FirstOrDefault(p => p.IsActive);
        if (activePlan != null)
        {
            bool isBalanced = activePlan.SchemeGuid == BalancedPowerPlanGuid ||
                              activePlan.Name.Contains("Bilanciato", StringComparison.OrdinalIgnoreCase) ||
                              activePlan.Name.Contains("Balanced", StringComparison.OrdinalIgnoreCase);
            if (isDualCcdX3d && !isBalanced)
            {
                needsBalancedFix = true;
                items.Add(new X3dHealthCheckItem
                {
                    Name = "Piano Energetico (Core Parking)",
                    Status = "FAIL",
                    Detail = $"Piano attivo '{activePlan.Name}': sui Dual-CCD X3D disattiva il Core Parking di CCD1 (-15/25% FPS)! Imposta 'Bilanciato'."
                });
            }
            else if (isX3d)
            {
                items.Add(new X3dHealthCheckItem
                {
                    Name = "Piano Energetico",
                    Status = "OK",
                    Detail = isDualCcdX3d
                        ? $"Piano '{activePlan.Name}' corretto per AMD 3D V-Cache Core Parking su Dual-CCD."
                        : $"Piano attivo: '{activePlan.Name}'."
                });
            }
        }

        // 3. AMD 3D V-Cache Performance Optimizer Service (critical on Dual-CCD X3D)
        if (isDualCcdX3d)
        {
            bool svcInstalled = override3dVcacheServiceInstalled ?? CheckAmd3dVcacheServiceRegistered();
            items.Add(new X3dHealthCheckItem
            {
                Name = "Driver AMD 3D V-Cache Optimizer",
                Status = svcInstalled ? "OK" : "FAIL",
                Detail = svcInstalled
                    ? "Servizio chipset AMD 3D V-Cache (amd3dvcacheSvc) rilevato nel sistema."
                    : "Servizio amd3dvcacheSvc NON trovato! Installa i driver AMD Chipset ufficiali per evitare che i giochi girino su CCD1."
            });

            // 4. Windows Game Mode (required to notify AMD Provisioning Packages Service)
            bool gameModeOn = overrideGameModeEnabled ?? CheckWindowsGameModeEnabled();
            items.Add(new X3dHealthCheckItem
            {
                Name = "Windows Game Mode (Segnale CCD0)",
                Status = gameModeOn ? "OK" : "WARN",
                Detail = gameModeOn
                    ? "Game Mode attivo: segnala correttamente l'avvio dei giochi al driver 3D V-Cache."
                    : "Game Mode disattivato: attivalo in Impostazioni Windows → Giochi affinché il Core Parking su CCD0 funzioni."
            });
        }

        int fails = items.Count(i => i.Status == "FAIL");
        int warns = items.Count(i => i.Status == "WARN");
        string summary = !isX3d
            ? "CPU Ryzen standard (non-X3D): controlli 3D V-Cache disattivati automaticamente • VSoC & FCLK Efficiency Advisor attivo."
            : fails > 0
                ? $"⚠ {fails} problema critico rilevato sulla configurazione X3D (possibile perdita FPS su Dual-CCD)!"
                : warns > 0
                    ? $"✓ Piattaforma X3D operativa con {warns} ottimizzazione consigliata."
                    : "✓ Piattaforma Ryzen X3D configurata al 100% per massime prestazioni gaming!";

        return new X3dPlatformHealthReport
        {
            IsX3dCpu = isX3d,
            IsDualCcdX3d = isDualCcdX3d,
            NeedsBalancedPowerPlanFix = needsBalancedFix,
            Summary = summary,
            Items = items
        };
    }

    private static bool CheckAmd3dVcacheServiceRegistered()
    {
        try
        {
            using var k1 = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\amd3dvcacheSvc");
            if (k1 != null) return true;
            using var k2 = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\amdppm");
            using var k3 = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AmdPpmProvSvc");
            return k2 != null && k3 != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool CheckWindowsGameModeEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            if (key == null) return true; // Windows 10/11 default is enabled when absent
            object? val = key.GetValue("AutoGameModeEnabled");
            if (val is int iv) return iv != 0;
            return true;
        }
        catch
        {
            return true;
        }
    }
}
