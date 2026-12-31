using System.IO;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public enum CheckpointValidationStatus
{
    Valid,
    InvalidKind,
    CpuMismatch,
    TopologyMismatch,
    Expired,
    MissingPhase
}

public sealed class TuningCheckpoint
{
    public int SchemaVersion { get; set; } = 2;
    public bool Active { get; set; }
    public string TunerKind { get; set; } = string.Empty; // "GamingOc" | "AllCoreOc" | "SingleCoreTableOc"
    public string CpuModelKey { get; set; } = string.Empty;
    public int PhysicalCores { get; set; }
    public string AppVersion { get; set; } = string.Empty;
    public bool LastStableWasVerified { get; set; }
    public int StepMHz { get; set; } = 25;
    public int SecondsPerStep { get; set; } = 12;
    public int ThermalAbortC { get; set; } = 88;
    public string AllCorePresetName { get; set; } = nameof(AllCoreTuningPreset.BalancedDaily);

    public string Phase { get; set; } = string.Empty; // "Stage1Core" | "Stage2Escalate" | "Stage2Verify1" | "Stage2Verify2"
    public int AttemptedFreqMHz { get; set; }
    public double AttemptedVoltageV { get; set; }
    public int LastStableFreqMHz { get; set; }
    public double LastStableVoltageV { get; set; }

    public int AttemptedCoreIndex { get; set; } = -1;
    public int AttemptedCoreCo { get; set; }
    public Dictionary<int, int> VerifiedCoByCore { get; set; } = new();
    public Dictionary<int, int> MeasuredPeakMHzByCore { get; set; } = new();
    public List<int> CompletedStage1Cores { get; set; } = new();

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Atomic crash-recovery checkpoint store flushed to disk BEFORE every SMU frequency/CO change.
/// If a BSOD / black-screen reboot happens mid-test, the next launch automatically knows:
///   - the exact unstable frequency/CO that caused the crash,
///   - the last proven stable frequency & all already-verified per-core CO values,
/// allowing instant recovery or seamless resume at -25 MHz backoff with 2/2 double confirmation.
/// </summary>
public sealed class TuningCheckpointService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string CheckpointFilePath { get; }

    public TuningCheckpointService(string profilesDirectory, string? customPath = null)
    {
        CheckpointFilePath = customPath ?? Path.Combine(profilesDirectory, "_tuning_checkpoint.json");
    }

    public void SaveCheckpoint(TuningCheckpoint checkpoint)
    {
        try
        {
            checkpoint.UpdatedAtUtc = DateTime.UtcNow;
            string? dir = Path.GetDirectoryName(CheckpointFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(checkpoint, JsonOptions);
            string tmpPath = CheckpointFilePath + ".tmp";

            // Write with WriteThrough so OS flushes to physical storage before SMU applies a risky clock
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var sw = new StreamWriter(fs))
            {
                sw.Write(json);
                sw.Flush();
            }

            File.Move(tmpPath, CheckpointFilePath, overwrite: true);
        }
        catch
        {
            // Never crash the tuner if disk is transiently busy
        }
    }

    public TuningCheckpoint? LoadPendingCrashCheckpoint()
    {
        try
        {
            if (!File.Exists(CheckpointFilePath)) return null;
            string json = File.ReadAllText(CheckpointFilePath);
            var cp = JsonSerializer.Deserialize<TuningCheckpoint>(json, JsonOptions);
            return cp != null && cp.Active ? cp : null;
        }
        catch
        {
            return null;
        }
    }

    public void ClearCheckpoint()
    {
        try
        {
            if (File.Exists(CheckpointFilePath))
            {
                File.Delete(CheckpointFilePath);
            }
            string tmpPath = CheckpointFilePath + ".tmp";
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    /// <summary>
    /// P0-05: Validates checkpoint kind, phase, CPU model, physical core count and age BEFORE any side effect
    /// (profile/ML mutation or tuner routing).
    /// </summary>
    public static (bool IsValid, CheckpointValidationStatus Status, string Reason) ValidateCheckpoint(
        TuningCheckpoint? cp,
        CpuTopologyInfo currentTopology,
        TimeSpan? maxAge = null)
    {
        if (cp == null || !cp.Active)
            return (false, CheckpointValidationStatus.InvalidKind, "Checkpoint assente o non attivo.");

        bool knownKind = cp.TunerKind.Equals("GamingOc", StringComparison.OrdinalIgnoreCase) ||
                         cp.TunerKind.Equals("AllCoreOc", StringComparison.OrdinalIgnoreCase) ||
                         cp.TunerKind.Equals("SingleCoreTableOc", StringComparison.OrdinalIgnoreCase);
        if (!knownKind)
            return (false, CheckpointValidationStatus.InvalidKind, $"Tipo checkpoint sconosciuto o non supportato: '{cp.TunerKind}'.");

        if (string.IsNullOrWhiteSpace(cp.Phase))
            return (false, CheckpointValidationStatus.MissingPhase, "Fase del checkpoint mancante.");

        string currentCpuKey = SiliconMlEngine.ExtractCpuModelKey(currentTopology.ProcessorName);
        if (!string.IsNullOrWhiteSpace(cp.CpuModelKey) &&
            !string.Equals(cp.CpuModelKey, currentCpuKey, StringComparison.OrdinalIgnoreCase))
        {
            return (false, CheckpointValidationStatus.CpuMismatch, $"Checkpoint creato su CPU diversa ('{cp.CpuModelKey}' vs '{currentCpuKey}').");
        }

        if (cp.PhysicalCores > 0 && cp.PhysicalCores != currentTopology.PhysicalCores)
        {
            return (false, CheckpointValidationStatus.TopologyMismatch, $"Topologia core diversa ({cp.PhysicalCores} vs {currentTopology.PhysicalCores} core fisici).");
        }

        TimeSpan limit = maxAge ?? TimeSpan.FromHours(24);
        if (cp.UpdatedAtUtc != default && (DateTime.UtcNow - cp.UpdatedAtUtc) > limit)
        {
            return (false, CheckpointValidationStatus.Expired, $"Checkpoint scaduto (più vecchio di {limit.TotalHours:F0}h).");
        }

        return (true, CheckpointValidationStatus.Valid, "OK");
    }

    /// <summary>
    /// P0-05: Computes safe resume verification frequency starting from a VERIFIED LastStableFreqMHz
    /// (never from an untested AttemptedFreqMHz, and never converting SingleCoreTableOc to All-Core!).
    /// </summary>
    public static int ComputeResumeVerifyFreqMHz(TuningCheckpoint cp, RyzenSafetyEnvelope env)
    {
        if (cp.TunerKind.Equals("SingleCoreTableOc", StringComparison.OrdinalIgnoreCase))
            return env.DefaultAllCoreFreqMHz;

        if (cp.LastStableWasVerified && cp.LastStableFreqMHz > 500)
        {
            return env.ClampFrequencyMHz(cp.LastStableFreqMHz);
        }

        if (cp.LastStableFreqMHz > 500)
        {
            int conservative = cp.AttemptedFreqMHz > 500
                ? Math.Min(cp.LastStableFreqMHz, cp.AttemptedFreqMHz - 25)
                : cp.LastStableFreqMHz;
            return env.ClampFrequencyMHz(conservative);
        }

        return env.DefaultAllCoreFreqMHz;
    }

    /// <summary>
    /// P0-05: Returns ONLY a verified LastStableFreqMHz; NEVER fabricates a "safe" all-core clock from an
    /// untested AttemptedFreqMHz or from a SingleCoreTableOc checkpoint!
    /// </summary>
    public static int ComputeRecoveredSafeFreqMHz(TuningCheckpoint cp, RyzenSafetyEnvelope env)
    {
        if (cp.TunerKind.Equals("SingleCoreTableOc", StringComparison.OrdinalIgnoreCase))
            return env.DefaultAllCoreFreqMHz;
        if (cp.LastStableWasVerified && cp.LastStableFreqMHz > 500)
            return env.ClampFrequencyMHz(cp.LastStableFreqMHz);
        return env.DefaultAllCoreFreqMHz;
    }
}
