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

    /// <summary>
    /// Optional isolated directory override used exclusively by automated tests (P2-12) so unit tests
    /// NEVER touch or mutate the user's real %LOCALAPPDATA%\RyzenTuner\Profiles folder.
    /// </summary>
    public static string? TestProfilesDirectoryOverride { get; set; }

    public string ProfilesDirectory { get; }

    public ProfileService(string? customDirectory = null)
    {
        string? effectiveCustom = !string.IsNullOrWhiteSpace(customDirectory) ? customDirectory : TestProfilesDirectoryOverride;
        ProfilesDirectory = ResolveWritableDirectory(effectiveCustom);
        if (string.IsNullOrWhiteSpace(effectiveCustom))
        {
            MigrateLegacyPortableDataIfNeeded(ProfilesDirectory);
        }
    }

    private static string ResolveWritableDirectory(string? customDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            candidates.Add(customDirectory);
        }
        else
        {
            // Shared persistent folder across ALL RyzenTuner versions (never lost when updating!)
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "RyzenTuner", "Profiles"));
            }

            string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(commonAppData))
            {
                candidates.Add(Path.Combine(commonAppData, "RyzenTuner", "Profiles"));
            }
        }

        // Portable fallback if OS AppData is blocked (e.g. sandbox / restricted environment)
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "Profiles"));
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

    private void MigrateLegacyPortableDataIfNeeded(string targetDir)
    {
        try
        {
            string marker = Path.Combine(targetDir, ".migrated_shared_v411");
            if (File.Exists(marker)) return;

            var legacySources = new List<string>();
            string localPortable = Path.Combine(AppContext.BaseDirectory, "Profiles");
            if (!string.Equals(Path.GetFullPath(localPortable).TrimEnd('\\'), Path.GetFullPath(targetDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(localPortable))
            {
                legacySources.Add(localPortable);
            }

            // Also detect sibling Release_*\Profiles folders (e.g., upgrading from Release_v4.0.1 to Release_v4.1.1)
            string? parentDir = Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))?.FullName;
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                var siblingDirs = Directory.GetDirectories(parentDir, "Release_*")
                    .Select(d => Path.Combine(d, "Profiles"))
                    .Where(Directory.Exists)
                    .OrderByDescending(d => Directory.GetFiles(d, "*.json").Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max());
                legacySources.AddRange(siblingDirs);
            }

            foreach (string src in legacySources.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                MigrateFromLegacyDirectory(src);
            }

            File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
        }
        catch
        {
            // Non-fatal: startup continues even if legacy folders are inaccessible
        }
    }

    public int MigrateFromLegacyDirectory(string legacyProfilesDir)
    {
        if (string.IsNullOrWhiteSpace(legacyProfilesDir) || !Directory.Exists(legacyProfilesDir))
            return 0;

        if (string.Equals(Path.GetFullPath(legacyProfilesDir).TrimEnd('\\'), Path.GetFullPath(ProfilesDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return 0;

        int copied = 0;
        foreach (string srcFile in Directory.GetFiles(legacyProfilesDir, "*.json"))
        {
            string fileName = Path.GetFileName(srcFile);
            if (fileName.StartsWith("fleet_submission_", StringComparison.OrdinalIgnoreCase))
                continue;

            string destFile = Path.Combine(ProfilesDirectory, fileName);
            try
            {
                if (!File.Exists(destFile) || File.GetLastWriteTimeUtc(srcFile) > File.GetLastWriteTimeUtc(destFile))
                {
                    File.Copy(srcFile, destFile, overwrite: true);
                    copied++;
                }
            }
            catch
            {
                // Skip locked/unreadable file
            }
        }

        return copied;
    }

    public List<TuningProfile> LoadAllProfiles(int physicalCoreCount, RyzenSafetyEnvelope? safety = null)
    {
        var env = safety ?? RyzenSafetyEnvelope.ForGeneration(RyzenGeneration.Zen3Vermeer, physicalCoreCount);
        var profiles = new List<TuningProfile>();
        if (Directory.Exists(ProfilesDirectory))
        {
            foreach (string file in Directory.GetFiles(ProfilesDirectory, "*.json"))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.StartsWith("_", StringComparison.Ordinal) ||
                    fileName.StartsWith("fleet_submission_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    string json = File.ReadAllText(file);
                    var profile = JsonSerializer.Deserialize<TuningProfile>(json, JsonOptions);
                    if (profile != null && !string.IsNullOrWhiteSpace(profile.Name))
                    {
                        EnsureCoreKeys(profile, physicalCoreCount);
                        if (profile.ManualAllCoreFreqMHz <= 0)
                        {
                            profile.ManualAllCoreFreqMHz = env.DefaultAllCoreFreqMHz;
                            profile.ManualVoltageV = env.DefaultAllCoreVoltageV;
                        }
                        else
                        {
                            profile.ManualAllCoreFreqMHz = env.ClampFrequencyMHz(profile.ManualAllCoreFreqMHz);
                            profile.ManualVoltageV = Math.Round(env.ClampVoltage(profile.ManualVoltageV), 3);
                        }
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
            profiles.AddRange(CreateBuiltInPresets(physicalCoreCount, env));
            foreach (var preset in profiles)
            {
                SaveProfile(preset);
            }
        }

        return profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string ResolveCollisionFreeProfilePath(string profileName, bool forDelete)
    {
        string safeStem = SanitizeFileName(profileName);
        string directPath = Path.Combine(ProfilesDirectory, $"{safeStem}.json");

        // Compute deterministic short SHA-256 tag for exact disambiguation when two distinct names
        // normalize to the same filename stem (e.g., "_settings" vs "profile__settings", "A/B" vs "A_B")!
        byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes((profileName ?? string.Empty).Trim().ToLowerInvariant()));
        string hashTag = Convert.ToHexString(hashBytes, 0, 4).ToLowerInvariant();
        string disambiguatedPath = Path.Combine(ProfilesDirectory, $"{safeStem}_{hashTag}.json");

        if (File.Exists(disambiguatedPath))
        {
            return disambiguatedPath;
        }

        if (File.Exists(directPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<TuningProfile>(File.ReadAllText(directPath), JsonOptions);
                if (existing != null && string.Equals(existing.Name, profileName, StringComparison.OrdinalIgnoreCase))
                {
                    return directPath;
                }
                // P2-07 (T24): Collision detected with a DIFFERENT profile name -> use disambiguated path!
                return disambiguatedPath;
            }
            catch
            {
                return forDelete ? disambiguatedPath : disambiguatedPath;
            }
        }

        return forDelete ? disambiguatedPath : directPath;
    }

    public void SaveProfile(TuningProfile profile)
    {
        profile.UpdatedAtUtc = DateTime.UtcNow;
        Directory.CreateDirectory(ProfilesDirectory);
        string path = ResolveCollisionFreeProfilePath(profile.Name, forDelete: false);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(profile, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public void DeleteProfile(string profileName)
    {
        string path = ResolveCollisionFreeProfilePath(profileName, forDelete: true);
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
        sb.AppendLine($"  RYZENTUNER v{AutoUpdateService.GetCurrentAppVersion()} by Hypekagest © 2026 - GUIDA BIOS / UEFI");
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
            sb.AppendLine("Target All-Core / Hybrid P2:");
            sb.AppendLine($"   - Frequenza All-Core Target : {safeFreq} MHz");
            sb.AppendLine($"   - Tensione Vcore Target     : {safeVolt:F3} V");
            sb.AppendLine();
        }

        sb.AppendLine("Copyright © 2026 Hypekagest — Tutti i diritti riservati. Vietata la distribuzione senza consenso.");
        return sb.ToString();
    }

    public static List<TuningProfile> CreateBuiltInPresets(int physicalCoreCount, RyzenSafetyEnvelope? safety = null)
    {
        var env = safety ?? RyzenSafetyEnvelope.ForGeneration(RyzenGeneration.Zen3Vermeer, physicalCoreCount);

        var stock = new TuningProfile
        {
            Name = "Stock / Safe Baseline",
            Description = $"Valori conservativi di riferimento per {env.Codename} (CO 0 su tutti i core).",
            PptWatts = env.DefaultPptW,
            TdcAmps = env.DefaultTdcA,
            EdcAmps = env.DefaultEdcA,
            MaxBoostOverrideMHz = 0,
            PboScalar = 1,
            ThermalThrottleLimitC = env.DefaultThermalAbortC,
            ManualAllCoreFreqMHz = env.DefaultAllCoreFreqMHz,
            ManualVoltageV = env.DefaultAllCoreVoltageV
        };

        var eco = new TuningProfile
        {
            Name = "Eco 65W + Undervolt -15",
            Description = "Massima efficienza termica e silenziosità (stile Eco Mode AMD).",
            PptWatts = Math.Min(88, env.DefaultPptW),
            TdcAmps = Math.Min(60, env.DefaultTdcA),
            EdcAmps = Math.Min(90, env.DefaultEdcA),
            MaxBoostOverrideMHz = 0,
            PboScalar = 1,
            ThermalThrottleLimitC = Math.Min(78, env.DefaultThermalAbortC),
            ManualAllCoreFreqMHz = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz - 150),
            ManualVoltageV = env.ClampVoltage(env.DefaultAllCoreVoltageV - 0.040)
        };

        var daily = new TuningProfile
        {
            Name = "Daily Undervolt -20",
            Description = $"Punto di partenza consigliato per {env.Codename} con PBO2.",
            PptWatts = env.DefaultPptW,
            TdcAmps = env.DefaultTdcA,
            EdcAmps = env.DefaultEdcA,
            MaxBoostOverrideMHz = 50,
            PboScalar = 1,
            ThermalThrottleLimitC = env.DefaultThermalAbortC,
            ManualAllCoreFreqMHz = env.DefaultAllCoreFreqMHz,
            ManualVoltageV = env.DefaultAllCoreVoltageV
        };

        var perf = new TuningProfile
        {
            Name = "Performance Boost +150",
            Description = "Limiti PBO estesi entro i limiti di sicurezza hardware.",
            PptWatts = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.35)),
            TdcAmps = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.30)),
            EdcAmps = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.30)),
            MaxBoostOverrideMHz = 150,
            PboScalar = 2,
            ThermalThrottleLimitC = Math.Min(env.HardMaxThermalC, env.DefaultThermalAbortC + 3),
            ManualAllCoreFreqMHz = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz + 150),
            ManualVoltageV = env.ClampVoltage(env.RecommendedMaxDailyVoltageV)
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

    public static string GetNextAutoTunerProfileName(
        IEnumerable<TuningProfile> existingProfiles,
        string baseName = "Auto-Tuner Profile")
    {
        var names = new HashSet<string>(
            existingProfiles.Select(p => p.Name.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (!names.Contains(baseName))
            return baseName;

        int index = 2;
        while (names.Contains($"{baseName} {index}"))
        {
            index++;
        }

        return $"{baseName} {index}";
    }

    public static bool IsAutoTunerProfileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        return trimmed.StartsWith("Auto-Tuner Profile", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Gaming OC Auto", StringComparison.OrdinalIgnoreCase);
    }

    public List<ProfileTableRow> LoadProfilesTable(int physicalCoreCount, RyzenSafetyEnvelope safety)
    {
        string path = Path.Combine(ProfilesDirectory, "_profiles_table.json");
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<List<ProfileTableRow>>(json, JsonOptions);
                if (loaded != null && loaded.Count > 0)
                {
                    bool sanitizedAny = false;
                    int minVidMv = (int)Math.Round(safety.MinSafeVoltageV * 1000.0);
                    int maxVidMv = (int)Math.Round(safety.HardMaxVoltageV * 1000.0);

                    foreach (var row in loaded)
                    {
                        for (int i = 0; i < Math.Max(1, physicalCoreCount); i++)
                        {
                            if (!row.PerCoreCo.ContainsKey(i)) row.PerCoreCo[i] = 0;
                            else
                            {
                                int clampedCo = safety.ClampCo(row.PerCoreCo[i]);
                                if (clampedCo != row.PerCoreCo[i]) { row.PerCoreCo[i] = clampedCo; sanitizedAny = true; }
                            }
                        }

                        // Sanitize stale / impossible frequencies or voltages from older versions or swapped CPUs!
                        int clampedFreq = safety.ClampFrequencyMHz(row.TargetFreqMHz);
                        if (clampedFreq != row.TargetFreqMHz)
                        {
                            row.TargetFreqMHz = clampedFreq;
                            sanitizedAny = true;
                        }
                        int clampedVid = Math.Clamp(row.VidMv, minVidMv, maxVidMv);
                        if (clampedVid != row.VidMv)
                        {
                            row.VidMv = clampedVid;
                            sanitizedAny = true;
                        }
                        int clampedThm = Math.Clamp(row.ThermalLimitC, 60, safety.HardMaxThermalC);
                        if (clampedThm != row.ThermalLimitC)
                        {
                            row.ThermalLimitC = clampedThm;
                            sanitizedAny = true;
                        }
                        if (row.IsManualOcRow && !safety.SupportsManualAllCoreOc)
                        {
                            row.Enabled = false;
                        }
                    }

                    if (sanitizedAny)
                    {
                        SaveProfilesTable(loaded);
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to clean defaults
        }

        var defaults = CreateDefaultProfilesTable(physicalCoreCount, safety);
        SaveProfilesTable(defaults);
        return defaults;
    }

    public void SaveProfilesTable(IEnumerable<ProfileTableRow> rows)
    {
        try
        {
            Directory.CreateDirectory(ProfilesDirectory);
            string path = Path.Combine(ProfilesDirectory, "_profiles_table.json");
            File.WriteAllText(path, JsonSerializer.Serialize(rows.ToList(), JsonOptions));
        }
        catch
        {
            // Ignore transient disk write failures
        }
    }

    public static List<ProfileTableRow> CreateDefaultProfilesTable(int physicalCoreCount, RyzenSafetyEnvelope env)
    {
        Dictionary<int, int> UniformCo(int val)
        {
            int clamped = env.ClampCo(val);
            var d = new Dictionary<int, int>();
            for (int i = 0; i < Math.Max(1, physicalCoreCount); i++) d[i] = clamped;
            return d;
        }

        int baseMv = (int)Math.Round(env.DefaultAllCoreVoltageV * 1000.0);
        int peakFreq = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz + 200);
        int midFreq = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz + 100);
        int avxFreq = env.ClampFrequencyMHz(env.DefaultAllCoreFreqMHz - 100);
        int thm = Math.Min(85, env.DefaultThermalAbortC);

        return new List<ProfileTableRow>
        {
            new() { Name = "1T-4T", Enabled = true, VidMv = Math.Min(1325, baseMv + 95), TargetFreqMHz = peakFreq, Dynamic = true, ThermalLimitC = thm, PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, PerCoreCo = UniformCo(-15) },
            new() { Name = "5T-8T", Enabled = true, VidMv = Math.Min(1275, baseMv + 50), TargetFreqMHz = midFreq, Dynamic = true, ThermalLimitC = thm, PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, PerCoreCo = UniformCo(-18) },
            new() { Name = "9T-16T", Enabled = true, VidMv = baseMv + 15, TargetFreqMHz = env.DefaultAllCoreFreqMHz, Dynamic = true, ThermalLimitC = thm, PptWatts = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15)), TdcAmps = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10)), EdcAmps = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15)), PerCoreCo = UniformCo(-20) },
            new() { Name = "ALL (GAME)", Enabled = true, VidMv = baseMv + 40, TargetFreqMHz = midFreq, Dynamic = true, ThermalLimitC = thm, PptWatts = env.ClampPpt((int)Math.Round(env.DefaultPptW * 1.15)), TdcAmps = env.ClampTdc((int)Math.Round(env.DefaultTdcA * 1.10)), EdcAmps = env.ClampEdc((int)Math.Round(env.DefaultEdcA * 1.15)), PerCoreCo = UniformCo(-20) },
            new() { Name = "ALL (AVX2)", Enabled = true, VidMv = Math.Max(1000, baseMv - 80), TargetFreqMHz = avxFreq, Dynamic = true, ThermalLimitC = Math.Max(75, thm - 5), PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, PerCoreCo = UniformCo(-15) },
            new() { Name = "CUSTOM #1", Enabled = true, VidMv = Math.Max(1050, baseMv - 40), TargetFreqMHz = env.DefaultAllCoreFreqMHz, Dynamic = true, ThermalLimitC = thm, PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, PerCoreCo = UniformCo(-15) },
            new() { Name = "CUSTOM #2", Enabled = true, VidMv = Math.Max(1050, baseMv - 40), TargetFreqMHz = env.DefaultAllCoreFreqMHz, Dynamic = true, ThermalLimitC = thm, PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, PerCoreCo = UniformCo(-10) },
            new() { Name = "MANUAL OC", Enabled = false, VidMv = baseMv, TargetFreqMHz = env.DefaultAllCoreFreqMHz, Dynamic = false, ThermalLimitC = env.DefaultThermalAbortC, PptWatts = env.DefaultPptW, TdcAmps = env.DefaultTdcA, EdcAmps = env.DefaultEdcA, IsManualOcRow = true, PerCoreCo = UniformCo(0) }
        };
    }

    public static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder((name ?? string.Empty).Length);
        foreach (char c in (name ?? string.Empty).Trim())
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        string clean = sb.Length == 0 ? "profile" : sb.ToString();
        // P2-07 (T24): User profile names starting with '_' (e.g. "_settings", "_profiles_table", "_tuning_checkpoint")
        // or reserved Windows names MUST NEVER collide with internal system files!
        if (clean.StartsWith("_", StringComparison.Ordinal) ||
            clean.StartsWith("fleet_submission_", StringComparison.OrdinalIgnoreCase) ||
            SecurityHelper.IsReservedWindowsFilename(clean + ".json"))
        {
            clean = "profile_" + clean;
        }
        return clean;
    }
}
