using System.Text.RegularExpressions;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Hardware-aware capability matrix derived from the detected AMD Ryzen CPU.
/// Automatically enables ONLY features supported by the installed processor series,
/// hiding irrelevant panels (e.g., Zen 5 Curve Shaper on Ryzen 3000/5000/7000,
/// iGPU Tuner on non-iGPU desktop CPUs, Dual-CCD controls on 1-CCD chips, X3D parking on non-dual-CCD X3D).
/// </summary>
public sealed class CpuCapabilityProfile
{
    public bool SupportsCurveOptimizer { get; init; }
    public bool SupportsCurveShaper15Pt { get; init; }
    public bool SupportsManualOc { get; init; }
    public bool HasDualCcd { get; init; }
    public bool IsDualCcdX3d { get; init; }
    public bool HasIntegratedRadeonGpu { get; init; }
    public bool IsDdr5Platform { get; init; }
    public string AsymmetricOcCardTitle { get; init; } = "OVERCLOCK PER-CORE & CCD0";
    public string PlatformSummaryBadge { get; init; } = string.Empty;
    public string AutoFilteredNotice { get; init; } = string.Empty;

    public static CpuCapabilityProfile Evaluate(CpuTopologyInfo topology, bool? liveIgpuProbeSupported = null)
    {
        var env = topology.SafetyEnvelope;
        string name = topology.ProcessorName ?? string.Empty;

        bool hasDualCcd = topology.CcdCount >= 2;
        bool isDualCcdX3d = env.IsX3D && hasDualCcd;
        bool isDdr5 = topology.Generation >= RyzenGeneration.Zen4Raphael;
        bool supportsCs = env.SupportsCurveShaper; // Only Ryzen 9000 (Zen 5)
        bool supportsCo = env.SupportsCurveOptimizer; // Zen 3 / 4 / 5
        bool supportsManualOc = env.SupportsManualAllCoreOc; // False on locked 5800X3D / 7800X3D

        // Accurate integrated Radeon iGPU detection:
        // - Zen 4/5 AM5 desktop chips include integrated RDNA2 iGPU EXCEPT "F" SKUs (7500F, 8400F, 8700F)
        // - AM4 / AM5 APUs end in G / GE / GT / H / HS / U / HX (5600G, 5700G, 8600G, 8700G, 7840HS...)
        // - Standard AM4 desktop CPUs (Ryzen 3600, 5600, 5600X, 5700X, 5800X, 5800X3D, 5900X, 5950X) have NO iGPU!
        bool isApuSku = Regex.IsMatch(name, @"\b\d{4}(G|GE|GT|H|HS|HX|U)\b", RegexOptions.IgnoreCase) ||
                        name.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase);
        bool isNoIgpuFSku = Regex.IsMatch(name, @"\b\d{4}F\b", RegexOptions.IgnoreCase);
        bool detectedIgpu = isApuSku || (isDdr5 && !isNoIgpuFSku);
        bool hasIgpu = liveIgpuProbeSupported ?? detectedIgpu;

        var hiddenList = new List<string>();
        if (!supportsCs) hiddenList.Add("Zen 5 Curve Shaper 15-punti (solo Ryzen 9000)");
        if (!hasDualCcd) hiddenList.Add("CCD1 Asimmetrico (CPU 1-CCD)");
        if (!isDualCcdX3d) hiddenList.Add("X3D Smart Parking (solo Dual-CCD X3D)");
        if (!hasIgpu) hiddenList.Add("iGPU Radeon Tuner (nessuna iGPU integrata)");
        if (!supportsManualOc) hiddenList.Add("OC Manuale CCD/Core (blocco protezione 3D V-Cache)");

        string memLabel = isDdr5 ? "DDR5 (AM5)" : "DDR4 (AM4)";
        string ccdLabel = hasDualCcd ? $"{topology.CcdCount} CCD" : "1 CCD";
        string gpuLabel = hasIgpu ? "iGPU Radeon" : "No iGPU";

        string badge = $"{env.Codename}  •  {ccdLabel}  •  {memLabel}  •  {gpuLabel}";
        string notice = hiddenList.Count > 0
            ? $"Adattamento automatico CPU attivo — Moduli non applicabili nascosti: {string.Join(", ", hiddenList)}."
            : "Tutte le funzionalità Enthusiast sono supportate e attive su questo processore!";

        return new CpuCapabilityProfile
        {
            SupportsCurveOptimizer = supportsCo,
            SupportsCurveShaper15Pt = supportsCs,
            SupportsManualOc = supportsManualOc,
            HasDualCcd = hasDualCcd,
            IsDualCcdX3d = isDualCcdX3d,
            HasIntegratedRadeonGpu = hasIgpu,
            IsDdr5Platform = isDdr5,
            AsymmetricOcCardTitle = hasDualCcd
                ? "OVERCLOCK ASIMMETRICO PER-CCD (CCD0 / CCD1) & PER-CORE"
                : "OVERCLOCK PER-CORE & CCD0 (SINGLE-CCD)",
            PlatformSummaryBadge = badge,
            AutoFilteredNotice = notice
        };
    }
}
