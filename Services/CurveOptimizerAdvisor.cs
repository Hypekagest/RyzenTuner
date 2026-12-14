using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class CoreCoSearchState
{
    public int? BestVerifiedStableCo { get; set; }
    public int? HighestFailedCo { get; set; }
    public bool HasConverged { get; set; }
    public int PassCount { get; set; }
}

public sealed class AdaptiveCoDecision
{
    public int NextTestOffset { get; init; }
    public int RecommendedFinalOffset { get; init; }
    public bool Converged { get; init; }
    public string QualityBadge { get; init; } = "Da analizzare";
    public string Explanation { get; init; } = string.Empty;
}

/// <summary>
/// Adaptive Coarse-to-Fine Curve Optimizer search engine.
/// Never mislabels a passing core at 0/-2 as "sensitive" — steps aggressively (-5) while passing,
/// backs off cleanly on WHEA/checksum failure, adds a 24/7 safety margin, and classifies silicon quality
/// ONLY once a real limit or the platform floor (-30/-35/-40) is reached.
/// </summary>
public static class CurveOptimizerAdvisor
{
    public static AdaptiveCoDecision EvaluateStep(
        int testedOffset,
        CoreTestResult testResult,
        CoreCoSearchState state,
        RyzenSafetyEnvelope envelope,
        int coarseStep = 5,
        int fineBackoffOnWhea = 5,
        int dailySafetyBuffer = 2)
    {
        state.PassCount++;
        int minFloor = envelope.MinCoOffset;
        int maxCeil = envelope.MaxCoOffset;
        coarseStep = Math.Clamp(coarseStep, 2, 10);
        fineBackoffOnWhea = Math.Clamp(fineBackoffOnWhea, 2, 10);

        if (testResult.Passed)
        {
            // Record the deepest verified stable offset
            if (!state.BestVerifiedStableCo.HasValue || testedOffset < state.BestVerifiedStableCo.Value)
            {
                state.BestVerifiedStableCo = testedOffset;
            }

            // Case A: Reached the platform's maximum negative CO floor cleanly -> Converged!
            if (testedOffset <= minFloor)
            {
                state.HasConverged = true;
                int finalSafe = Math.Clamp(testedOffset, minFloor, maxCeil);
                return new AdaptiveCoDecision
                {
                    NextTestOffset = finalSafe,
                    RecommendedFinalOffset = finalSafe,
                    Converged = true,
                    QualityBadge = ClassifyConvergedCoreQuality(finalSafe),
                    Explanation = $"Stabile fino al limite piattaforma ({finalSafe}) — convergenza raggiunta"
                };
            }

            // Case B: We previously saw a failure deeper than this -> binary/fine converge between failed and passing
            if (state.HighestFailedCo.HasValue)
            {
                int gap = testedOffset - state.HighestFailedCo.Value;
                if (gap <= 2)
                {
                    state.HasConverged = true;
                    int finalSafe = Math.Clamp(testedOffset + dailySafetyBuffer, minFloor, maxCeil);
                    return new AdaptiveCoDecision
                    {
                        NextTestOffset = finalSafe,
                        RecommendedFinalOffset = finalSafe,
                        Converged = true,
                        QualityBadge = ClassifyConvergedCoreQuality(finalSafe),
                        Explanation = $"Limite confermato (stabile a {testedOffset}, margine 24/7 -> {finalSafe})"
                    };
                }

                int mid = Math.Clamp(testedOffset - Math.Max(1, gap / 2), minFloor, maxCeil);
                return new AdaptiveCoDecision
                {
                    NextTestOffset = mid,
                    RecommendedFinalOffset = testedOffset,
                    Converged = false,
                    QualityBadge = "Affinamento...",
                    Explanation = $"Superato a {testedOffset} -> prossimo step fine: {mid}"
                };
            }

            // Case C: Still clean and hasn't found a limit yet -> probe deeper with coarse step (-5 / -10)
            int nextProbe = Math.Clamp(testedOffset - coarseStep, minFloor, maxCeil);
            return new AdaptiveCoDecision
            {
                NextTestOffset = nextProbe,
                RecommendedFinalOffset = nextProbe,
                Converged = false,
                QualityBadge = "Margine attivo",
                Explanation = $"Superato a {testedOffset} -> può scendere ancora (prossimo target: {nextProbe})"
            };
        }

        // Core FAILED (WHEA or checksum mismatch)
        if (!state.HighestFailedCo.HasValue || testedOffset > state.HighestFailedCo.Value)
        {
            state.HighestFailedCo = testedOffset;
        }

        int backoff = testResult.DetectedWheaEvents.Count > 0
            ? Math.Max(fineBackoffOnWhea, 5)
            : Math.Max(fineBackoffOnWhea, 3);

        int relaxed = Math.Clamp(testedOffset + backoff, minFloor, maxCeil);

        if (state.BestVerifiedStableCo.HasValue && state.BestVerifiedStableCo.Value > testedOffset)
        {
            // We already verified a stable point above this failure -> converge cleanly with safety margin
            int safeTarget = Math.Clamp(state.BestVerifiedStableCo.Value + dailySafetyBuffer, minFloor, maxCeil);
            state.HasConverged = true;
            return new AdaptiveCoDecision
            {
                NextTestOffset = safeTarget,
                RecommendedFinalOffset = safeTarget,
                Converged = true,
                QualityBadge = ClassifyConvergedCoreQuality(safeTarget),
                Explanation = $"Instabile a {testedOffset} -> fissato a {safeTarget} (stabile {state.BestVerifiedStableCo.Value} + margine)"
            };
        }

        return new AdaptiveCoDecision
        {
            NextTestOffset = relaxed,
            RecommendedFinalOffset = relaxed,
            Converged = false,
            QualityBadge = "Backoff +CO",
            Explanation = $"Instabile a {testedOffset} -> allentato a {relaxed}"
        };
    }

    public static int ComputeNextRecommendedOffset(
        int currentCoOffset,
        CoreTestResult testResult,
        DiagnosticOptions options,
        RyzenSafetyEnvelope? envelope = null)
    {
        var env = envelope ?? RyzenSafetyEnvelope.ForGeneration(RyzenGeneration.Zen3Vermeer, 6);
        var tempState = new CoreCoSearchState();
        var decision = EvaluateStep(
            currentCoOffset,
            testResult,
            tempState,
            env,
            coarseStep: Math.Max(options.CoStepAggressiveOnPass, 5),
            fineBackoffOnWhea: options.CoStepBackOnFailure);
        return decision.RecommendedFinalOffset;
    }

    public static string ClassifyConvergedCoreQuality(int convergedStableCo) => convergedStableCo switch
    {
        <= -28 => "★ Golden Core",
        <= -20 => "Ottimo Core",
        <= -12 => "Core nella media",
        < 0 => "Core sensibile",
        _ => "Core critico (0)"
    };

    public static string ClassifyCoreQuality(int coOffset, bool hasConverged = false)
    {
        if (!hasConverged)
        {
            return "Margine da esplorare";
        }
        return ClassifyConvergedCoreQuality(coOffset);
    }
}
