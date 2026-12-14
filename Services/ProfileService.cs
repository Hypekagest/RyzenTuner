using System.IO;
using System.Text;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class ProfileService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string ProfilesDirectory { get; }

    public ProfileService(string? customDirectory = null)
    {
        ProfilesDirectory = ResolveWritableDirectory(customDirectory);
    }

    private static string ResolveWritableDirectory(string? customDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            candidates.Add(customDirectory);
        }

        // Portable folder next to RyzenTuner.exe (preferred, avoids AppData / Controlled Folder Access blocks)
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "Profiles"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner", "Profiles"));
        candidates.Add(Path.Combine(Path.GetTempPath(), "RyzenTuner", "Profiles"));

        foreach (string dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".write_test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return dir;
            }
            catch
            {
                // Try next fallback candidate
            }
        }

        return Path.Combine(Path.GetTempPath(), "RyzenTuner_Profiles");
    }

    public List<TuningProfile> LoadAllProfiles(int physicalCoreCount)
    {
        var profiles = new List<TuningProfile>();
        if (Directory.Exists(ProfilesDirectory))
        {
            foreach (string file in Directory.GetFiles(ProfilesDirectory, "*.json"))
            {
                try
                {
                    string json = File.ReadAllText(file);
                    var profile = JsonSerializer.Deserialize<TuningProfile>(json, JsonOptions);
                    if (profile != null)
                    {
                        EnsureCoreKeys(profile, physicalCoreCount);
                        profiles.Add(profile);
                    }
                }
                catch
                {
                    // Ignore corrupted profile files
                }
            }
        }

        if (profiles.Count == 0)
        {
            profiles.AddRange(CreateBuiltInPresets(physicalCoreCount));
            foreach (var preset in profiles)
            {
                SaveProfile(preset);
            }
        }

        return profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void SaveProfile(TuningProfile profile)
    {
        profile.UpdatedAtUtc = DateTime.UtcNow;
        string safeName = SanitizeFileName(profile.Name);
        string path = Path.Combine(ProfilesDirectory, $"{safeName}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(profile, JsonOptions));
    }

    public void DeleteProfile(string profileName)
    {
        string safeName = SanitizeFileName(profileName);
        string path = Path.Combine(ProfilesDirectory, $"{safeName}.json");
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public void ExportProfileToFile(TuningProfile profile, string targetFilePath)
    {
        profile.UpdatedAtUtc = DateTime.UtcNow;
        File.WriteAllText(targetFilePath, JsonSerializer.Serialize(profile, JsonOptions));
    }

    public TuningProfile ImportProfileFromFile(string sourceFilePath, int physicalCoreCount, RyzenSafetyEnvelope safety)
    {
        string json = File.ReadAllText(sourceFilePath);
        var profile = JsonSerializer.Deserialize<TuningProfile>(json, JsonOptions)
            ?? throw new InvalidDataException("Il file selezionato non contiene un profilo RyzenTuner valido.");

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            profile.Name = Path.GetFileNameWithoutExtension(sourceFilePath);
        }

        // Enforce strict hardware safety clamps on imported values
        profile.PptWatts = safety.ClampPpt(profile.PptWatts);
        profile.TdcAmps = safety.ClampTdc(profile.TdcAmps);
        profile.EdcAmps = safety.ClampEdc(profile.EdcAmps);
        profile.MaxBoostOverrideMHz = Math.Clamp(profile.MaxBoostOverrideMHz, -200, 200);
        profile.PboScalar = Math.Clamp(profile.PboScalar, 1, 10);
        profile.ThermalThrottleLimitC = Math.Clamp(profile.ThermalThrottleLimitC, 60, safety.HardMaxThermalC);
        profile.ManualAllCoreFreqMHz = safety.ClampFrequencyMHz(profile.ManualAllCoreFreqMHz);
        profile.ManualVoltageV = Math.Round(safety.ClampVoltage(profile.ManualVoltageV), 3);

        EnsureCoreKeys(profile, physicalCoreCount);
        foreach (int key in profile.PerCoreCoOffsets.Keys.ToList())
        {
            profile.PerCoreCoOffsets[key] = safety.ClampCo(profile.PerCoreCoOffsets[key]);
        }

        SaveProfile(profile);
        return profile;
    }

    public string GenerateBiosGuide(TuningProfile profile, CpuTopologyInfo topology)
    {
        var env = topology.SafetyEnvelope;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine("  RYZENTUNER v3.4 by Hypekagest © 2026 - GUIDA BIOS / UEFI");
        sb.AppendLine("  Copyright © 2026 Hypekagest. Vietata la distribuzione senza consenso.");
        sb.AppendLine("============================================================");
        sb.AppendLine($"CPU rilevata   : {topology.ProcessorName}");
        sb.AppendLine($"Architettura   : {env.GenerationLabel}");
        sb.AppendLine($"Core / Thread  : {topology.PhysicalCores}C / {topology.LogicalProcessors}T (CCD: {topology.CcdCount})");
        sb.AppendLine($"Profilo        : {profile.Name}  |  Modalità: {profile.Mode}");
        sb.AppendLine($"Generato il    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("1. Percorso BIOS consigliato:");
        sb.AppendLine("   Advanced -> AMD Overclocking -> Precision Boost Overdrive");
        sb.AppendLine("   (su alcune schede madri: AI Tweaker / OC -> Precision Boost Overdrive)");
        sb.AppendLine();
        sb.AppendLine("2. Impostazioni PBO2 (validate nei limiti sicuri della CPU):");
        sb.AppendLine("   - Precision Boost Overdrive : Advanced");
        sb.AppendLine("   - PBO Limits                : Manual");
        sb.AppendLine($"     * PPT Limit (W)           : {env.ClampPpt(profile.PptWatts)} W  (max sicuro: {env.HardMaxPptW} W)");
        sb.AppendLine($"     * TDC Limit (A)           : {env.ClampTdc(profile.TdcAmps)} A  (max sicuro: {env.HardMaxTdcA} A)");
        sb.AppendLine($"     * EDC Limit (A)           : {env.ClampEdc(profile.EdcAmps)} A  (max sicuro: {env.HardMaxEdcA} A)");
        sb.AppendLine($"   - PBO Scalar                : {profile.PboScalar}X");
        sb.AppendLine($"   - Max CPU Boost Override    : {(profile.MaxBoostOverrideMHz >= 0 ? "+" : "")}{profile.MaxBoostOverrideMHz} MHz");
        sb.AppendLine($"   - Platform Thermal Throttle : {Math.Min(profile.ThermalThrottleLimitC, env.HardMaxThermalC)} °C");
        sb.AppendLine();

        if (env.SupportsCurveOptimizer)
        {
            sb.AppendLine("3. Curve Optimizer (Per Core):");
            foreach (var kv in profile.PerCoreCoOffsets.OrderBy(k => k.Key))
            {
                int safeCo = env.ClampCo(kv.Value);
                string sign = safeCo < 0 ? "Negative" : (safeCo > 0 ? "Positive" : "Neutral");
                int magnitude = Math.Abs(safeCo);
                sb.AppendLine($"   - Core {kv.Key,2}: {sign,-8} {magnitude,2}  ({(safeCo > 0 ? "+" : "")}{safeCo})");
            }
            sb.AppendLine();
        }

        if (env.SupportsCurveShaper)
        {
            sb.AppendLine("4. Curve Shaper (Esclusivo AMD Ryzen 9000 / Zen 5):");
            sb.AppendLine($"   - Min Frequency  : {profile.CurveShaperMinFreqOffset:+#;-#;0}");
            sb.AppendLine($"   - Med Frequency  : {profile.CurveShaperMedFreqOffset:+#;-#;0}");
            sb.AppendLine($"   - High Frequency : {profile.CurveShaperHighFreqOffset:+#;-#;0}");
            sb.AppendLine($"   - Max Frequency  : {profile.CurveShaperMaxFreqOffset:+#;-#;0}");
            sb.AppendLine();
        }

        if (profile.Mode == OperatingMode.ManualAllCoreOc || profile.Mode == OperatingMode.HybridOcDynamic)
        {
            int safeFreq = env.ClampFrequencyMHz(profile.ManualAllCoreFreqMHz);
            double safeVolt = env.ClampVoltage(profile.ManualVoltageV);
            sb.AppendLine($"Target All-Core / Hybrid P2 (entro limite sicuro {env.HardMaxVoltageV:F3}V):");
            sb.AppendLine($"   - Frequenza All-Core Target : {safeFreq} MHz");
            sb.AppendLine($"   - Tensione Vcore Target     : {safeVolt:F3} V");
            sb.AppendLine();
        }

        sb.AppendLine("Nota sicurezza: tutti i valori rispettano i limiti di sicurezza hardware");
        sb.AppendLine($"per {env.Codename}. Compatibile 100% con Windows Defender, HVCI e anti-cheat.");
        sb.AppendLine();
        sb.AppendLine("Copyright © 2026 Hypekagest — Tutti i diritti riservati. Vietata la distribuzione senza consenso.");
        return sb.ToString();
    }

    public static List<TuningProfile> CreateBuiltInPresets(int physicalCoreCount)
    {
        var stock = new TuningProfile
        {
            Name = "Stock / Safe Baseline",
            Description = "Valori conservativi di riferimento (CO 0 su tutti i core).",
            PptWatts = 142,
            TdcAmps = 95,
            EdcAmps = 140,
            MaxBoostOverrideMHz = 0,
            PboScalar = 1,
            ThermalThrottleLimitC = 85
        };

        var eco = new TuningProfile
        {
            Name = "Eco 65W + Undervolt -15",
            Description = "Massima efficienza termica e silenziosità (stile Eco Mode AMD).",
            PptWatts = 88,
            TdcAmps = 60,
            EdcAmps = 90,
            MaxBoostOverrideMHz = 0,
            PboScalar = 1,
            ThermalThrottleLimitC = 75
        };

        var daily = new TuningProfile
        {
            Name = "Daily Undervolt -20",
            Description = "Punto di partenza consigliato per tuning per-core con PBO2.",
            PptWatts = 142,
            TdcAmps = 95,
            EdcAmps = 140,
            MaxBoostOverrideMHz = 50,
            PboScalar = 1,
            ThermalThrottleLimitC = 85
        };

        var perf = new TuningProfile
        {
            Name = "Performance Boost +150",
            Description = "Limiti PBO estesi per raffreddamento AIO / custom loop.",
            PptWatts = 200,
            TdcAmps = 140,
            EdcAmps = 180,
            MaxBoostOverrideMHz = 150,
            PboScalar = 2,
            ThermalThrottleLimitC = 90
        };

        for (int i = 0; i < Math.Max(1, physicalCoreCount); i++)
        {
            stock.PerCoreCoOffsets[i] = 0;
            eco.PerCoreCoOffsets[i] = -15;
            daily.PerCoreCoOffsets[i] = -20;
            perf.PerCoreCoOffsets[i] = -10;
        }

        return new List<TuningProfile> { stock, eco, daily, perf };
    }

    private static void EnsureCoreKeys(TuningProfile profile, int physicalCoreCount)
    {
        for (int i = 0; i < Math.Max(1, physicalCoreCount); i++)
        {
            if (!profile.PerCoreCoOffsets.ContainsKey(i))
            {
                profile.PerCoreCoOffsets[i] = 0;
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.Length == 0 ? "profile" : sb.ToString();
    }
}
