using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class ShareableProfilePayload
{
    public string ProfileName { get; set; } = string.Empty;
    public string SourceCpuName { get; set; } = string.Empty;
    public RyzenGeneration SourceGeneration { get; set; }
    public int SourcePhysicalCores { get; set; }
    public OperatingMode Mode { get; set; }
    public int PptWatts { get; set; }
    public int TdcAmps { get; set; }
    public int EdcAmps { get; set; }
    public int ThermalLimitC { get; set; }
    public int PboScalar { get; set; }
    public int BoostOverrideMHz { get; set; }
    public int ManualAllCoreFreqMHz { get; set; }
    public double ManualVoltageV { get; set; }
    public Dictionary<int, int> PerCoreCoOffsets { get; set; } = new();
    public RadeonTuningProfile? RadeonProfile { get; set; }
}

public sealed class ShareableProfileEnvelope
{
    public int SchemaVersion { get; set; } = 1;
    public string AppVersion { get; set; } = string.Empty;
    public DateTime ExportedUtc { get; set; } = DateTime.UtcNow;
    public ShareableProfilePayload Payload { get; set; } = new();
    public string IntegritySha256 { get; set; } = string.Empty;
}

public sealed class ShareableProfileImportResult
{
    public bool Success { get; init; }
    public TuningProfile? ImportedCpuProfile { get; init; }
    public RadeonTuningProfile? ImportedRadeonProfile { get; init; }
    public IReadOnlyList<string> SafetyClampsApplied { get; init; } = Array.Empty<string>();
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Exports and imports shareable .rtprofile hardware tuning files with SHA-256 integrity verification
/// and strict fail-safe clamping against the destination CPU's RyzenSafetyEnvelope.
/// </summary>
public static class ShareableProfileService
{
    private static readonly JsonSerializerOptions CanonicalOptions = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions PrettyOptions = new() { WriteIndented = true };

    public static string ComputePayloadHash(ShareableProfilePayload payload)
    {
        string canonical = JsonSerializer.Serialize(payload, CanonicalOptions);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash);
    }

    public static string ExportToFile(
        string filePath,
        CpuTopologyInfo topology,
        TuningProfile cpuProfile,
        RadeonTuningProfile? radeonProfile = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(cpuProfile);

        var payload = new ShareableProfilePayload
        {
            ProfileName = cpuProfile.Name,
            SourceCpuName = topology.ProcessorName,
            SourceGeneration = topology.Generation,
            SourcePhysicalCores = topology.PhysicalCores,
            Mode = cpuProfile.Mode,
            PptWatts = cpuProfile.PptWatts,
            TdcAmps = cpuProfile.TdcAmps,
            EdcAmps = cpuProfile.EdcAmps,
            ThermalLimitC = cpuProfile.ThermalThrottleLimitC,
            PboScalar = cpuProfile.PboScalar,
            BoostOverrideMHz = cpuProfile.MaxBoostOverrideMHz,
            ManualAllCoreFreqMHz = cpuProfile.ManualAllCoreFreqMHz,
            ManualVoltageV = Math.Round(cpuProfile.ManualVoltageV, 3),
            PerCoreCoOffsets = new Dictionary<int, int>(cpuProfile.PerCoreCoOffsets),
            RadeonProfile = radeonProfile
        };

        var envelope = new ShareableProfileEnvelope
        {
            SchemaVersion = 1,
            AppVersion = AutoUpdateService.GetCurrentAppVersion(),
            ExportedUtc = DateTime.UtcNow,
            Payload = payload,
            IntegritySha256 = ComputePayloadHash(payload)
        };

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(filePath, JsonSerializer.Serialize(envelope, PrettyOptions), new UTF8Encoding(false));
        return filePath;
    }

    public static ShareableProfileImportResult ImportFromFile(
        string filePath,
        CpuTopologyInfo targetTopology,
        RadeonGpuSafetyEnvelope? targetRadeonSafety = null)
    {
        ArgumentNullException.ThrowIfNull(targetTopology);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new ShareableProfileImportResult { Success = false, Message = "File .rtprofile non trovato." };
        }

        ShareableProfileEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ShareableProfileEnvelope>(File.ReadAllText(filePath), PrettyOptions);
        }
        catch (Exception ex)
        {
            return new ShareableProfileImportResult { Success = false, Message = $"File .rtprofile corrotto o non valido: {ex.Message}" };
        }

        if (envelope?.Payload == null || string.IsNullOrWhiteSpace(envelope.IntegritySha256))
        {
            return new ShareableProfileImportResult { Success = false, Message = "Struttura .rtprofile incompleta o priva di firma integrità SHA-256." };
        }

        string expectedHash = ComputePayloadHash(envelope.Payload);
        if (!string.Equals(expectedHash, envelope.IntegritySha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new ShareableProfileImportResult { Success = false, Message = "⚠ Integrità SHA-256 fallita: il file .rtprofile è stato alterato o corrotto." };
        }

        var safety = targetTopology.SafetyEnvelope;
        var p = envelope.Payload;
        var clamps = new List<string>();

        if (p.SourceGeneration != targetTopology.Generation)
        {
            clamps.Add($"Generazione diversa ({p.SourceGeneration} → {targetTopology.Generation}): limiti ricalibrati automaticamente");
        }

        var mode = p.Mode;
        if (mode == OperatingMode.ManualAllCoreOc && !safety.SupportsManualAllCoreOc)
        {
            mode = OperatingMode.Pbo2CurveOptimizer;
            clamps.Add("Manual OC bloccato su questa CPU (es. X3D) → convertito in PBO2+CO");
        }

        int ppt = safety.ClampPpt(p.PptWatts);
        int tdc = safety.ClampTdc(p.TdcAmps);
        int edc = safety.ClampEdc(p.EdcAmps);
        if (ppt != p.PptWatts || tdc != p.TdcAmps || edc != p.EdcAmps)
            clamps.Add($"PBO clampato ai limiti CPU ({ppt}W/{tdc}A/{edc}A)");

        int thermal = Math.Clamp(p.ThermalLimitC, 65, safety.HardMaxThermalC);
        int freq = safety.ClampFrequencyMHz(p.ManualAllCoreFreqMHz);
        double volt = Math.Round(safety.ClampVoltage(p.ManualVoltageV), 3);
        if (freq != p.ManualAllCoreFreqMHz || Math.Abs(volt - p.ManualVoltageV) > 0.002)
            clamps.Add($"Manual OC clampato a {freq} MHz @ {volt:F3}V");

        var adaptedCo = new Dictionary<int, int>();
        int coClampedCount = 0;
        for (int c = 0; c < targetTopology.PhysicalCores; c++)
        {
            int rawCo = p.PerCoreCoOffsets.TryGetValue(c, out int val) ? val : 0;
            int clampedCo = safety.ClampCo(rawCo);
            if (clampedCo != rawCo) coClampedCount++;
            adaptedCo[c] = clampedCo;
        }
        if (coClampedCount > 0)
            clamps.Add($"CO clampato su {coClampedCount} core al range {safety.MinCoOffset}..+{safety.MaxCoOffset}");

        var importedCpu = new TuningProfile
        {
            Name = string.IsNullOrWhiteSpace(p.ProfileName) ? "Imported Profile" : $"{p.ProfileName} (Import)",
            Description = $"Importato da {p.SourceCpuName} il {DateTime.Now:yyyy-MM-dd HH:mm}",
            Mode = mode,
            PptWatts = ppt,
            TdcAmps = tdc,
            EdcAmps = edc,
            ThermalThrottleLimitC = thermal,
            PboScalar = Math.Clamp(p.PboScalar, 1, 10),
            MaxBoostOverrideMHz = Math.Clamp(p.BoostOverrideMHz, 0, 200),
            ManualAllCoreFreqMHz = freq,
            ManualVoltageV = volt,
            PerCoreCoOffsets = adaptedCo,
            UpdatedAtUtc = DateTime.UtcNow
        };

        RadeonTuningProfile? importedGpu = null;
        if (p.RadeonProfile != null && targetRadeonSafety != null)
        {
            int minCore = Math.Clamp(p.RadeonProfile.MinCoreClockMHz, targetRadeonSafety.MinCoreClockMHz, targetRadeonSafety.HardMaxCoreClockMHz);
            int maxCore = Math.Clamp(p.RadeonProfile.MaxCoreClockMHz, minCore, targetRadeonSafety.HardMaxCoreClockMHz);
            importedGpu = new RadeonTuningProfile
            {
                Name = p.RadeonProfile.Name,
                MinCoreClockMHz = minCore,
                MaxCoreClockMHz = maxCore,
                CoreVoltageOrOffsetMv = Math.Clamp(p.RadeonProfile.CoreVoltageOrOffsetMv, targetRadeonSafety.MinSafeVoltageMv, targetRadeonSafety.MaxSafeVoltageMv),
                VramClockMHz = Math.Clamp(p.RadeonProfile.VramClockMHz, 1000, targetRadeonSafety.HardMaxVramClockMHz),
                VramFastTiming = p.RadeonProfile.VramFastTiming,
                PowerLimitPercent = Math.Clamp(p.RadeonProfile.PowerLimitPercent, targetRadeonSafety.MinPowerLimitPct, targetRadeonSafety.MaxPowerLimitPct),
                ZeroRpmEnabled = p.RadeonProfile.ZeroRpmEnabled,
                FixedFanSpeedEnabled = p.RadeonProfile.FixedFanSpeedEnabled,
                FixedFanSpeedPercent = Math.Clamp(p.RadeonProfile.FixedFanSpeedPercent, 25, 100),
                CustomFanCurveEnabled = p.RadeonProfile.CustomFanCurveEnabled,
                FanTempsC = (int[])p.RadeonProfile.FanTempsC.Clone(),
                FanSpeedsPct = (int[])p.RadeonProfile.FanSpeedsPct.Clone()
            };
        }

        string msg = clamps.Count == 0
            ? $"✓ Profilo '{importedCpu.Name}' importato e verificato (SHA-256 OK, 0 clamp necessari)."
            : $"✓ Profilo '{importedCpu.Name}' importato con adattamenti sicurezza: {string.Join(" | ", clamps)}";

        return new ShareableProfileImportResult
        {
            Success = true,
            ImportedCpuProfile = importedCpu,
            ImportedRadeonProfile = importedGpu,
            SafetyClampsApplied = clamps,
            Message = msg
        };
    }
}
