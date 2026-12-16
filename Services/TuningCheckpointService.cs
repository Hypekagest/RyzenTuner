using System.IO;
using System.Text.Json;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class TuningCheckpoint
{
    public bool Active { get; set; }
    public string TunerKind { get; set; } = string.Empty; // "GamingOc" | "AllCoreOc"
    public string CpuModelKey { get; set; } = string.Empty;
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
    /// Computes the safe resume frequency (-25 MHz below the crashed frequency) for 2/2 verification.
    /// </summary>
    public static int ComputeResumeVerifyFreqMHz(TuningCheckpoint cp, RyzenSafetyEnvelope env)
    {
        int crashed = cp.AttemptedFreqMHz > 500 ? cp.AttemptedFreqMHz : env.DefaultAllCoreFreqMHz;
        int candidate = crashed - 25;
        if (cp.LastStableFreqMHz > 500 && candidate > cp.LastStableFreqMHz + 25)
        {
            candidate = cp.LastStableFreqMHz;
        }
        return env.ClampFrequencyMHz(candidate);
    }

    /// <summary>
    /// Computes the proven safe frequency to load immediately if the user chooses not to resume testing.
    /// </summary>
    public static int ComputeRecoveredSafeFreqMHz(TuningCheckpoint cp, RyzenSafetyEnvelope env)
    {
        if (cp.LastStableFreqMHz > 500)
            return env.ClampFrequencyMHz(cp.LastStableFreqMHz);
        if (cp.AttemptedFreqMHz > 500)
            return env.ClampFrequencyMHz(cp.AttemptedFreqMHz - 25);
        return env.DefaultAllCoreFreqMHz;
    }
}
