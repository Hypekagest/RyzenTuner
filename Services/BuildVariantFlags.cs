namespace RyzenTuner.Services;

/// <summary>
/// Compile-time UI variant switch:
/// - Standard STABLE / TEST builds: UnifiedAutoTunerHybridUi = false (Auto-Tuner CO and Hybrid OC remain 2 separate tabs).
/// - Test-ui-Modificata build     : UnifiedAutoTunerHybridUi = true  (merges Auto-Tuner CO + Single-Core OC + Dynamic Hybrid OC Profiles Table on 1 unified cockpit page).
/// </summary>
public static class BuildVariantFlags
{
    public const bool UnifiedAutoTunerHybridUi = false;
    public const string VariantTag = "STANDARD";
}
