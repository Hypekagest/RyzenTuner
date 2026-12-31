using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class CoreCoSearchState
{
    public int? BestVerifiedStableCo { get; set; }
    public int? HighestFailedCo { get; set; }
    public double BestVerifiedThroughputOps { get; set; }
    public int? BestThroughputCo { get; set; }
    public bool HasConverged { get; set; }
    public bool HitClockStretching { get; set; }
    public int PassCount { get; set; }
}

public sealed class AdaptiveCoDecision
{
    public int NextTestOffset { get; init; }
    public int RecommendedFinalOffset { get; init; }
    public bool Converged { get; init; }
    public bool ClockStretchingDetected { get; init; }
    public string QualityBadge { get; init; } = "Da analizzare";
    public string Explanation { get; init; } = string.Empty;
}

/// <summary>
/// Adaptive Coarse-to-Fine Curve Optimizer search engine (v5.2.2):
/// - Eliminates the final-pass off-by-one bug: NEVER recommends or saves an untested NextTestOffset!
/// - Applies extra headroom (+2) on CPPC Gold Cores (#1 / #2) that hit peak 1T boost bins.
/// - Integrates in-stress throughput regression (Clock Stretching >= 3.5%) so a core that slows down
///   at deeper CO stops and backs off immediately even with 0 WHEA errors.
/// </summary>
public static class CurveOptimizerAdvisor
{
    public const double DefaultStretchRegressionThresholdPct = 3.5;

    public static AdaptiveCoDecision EvaluateStep(
        int testedOffset,
        CoreTestResult testResult,
        CoreCoSearchState state,
        RyzenSafetyEnvelope envelope,
        int coarseStep = 5,
        int fineBackoffOnWhea = 5,
        int dailySafetyBuffer = 2,
        bool isFinalPass = false,
        bool isCppcGoldCore = false,
        double stretchRegressionThresholdPct = DefaultStretchRegressionThresholdPct)
    {
        state.PassCount++;
        int minFloor = envelope.MinCoOffset;
        int maxCeil = envelope.MaxCoOffset;
        coarseStep = Math.Clamp(coarseStep, 2, 10);
        fineBackoffOnWhea = Math.Clamp(fineBackoffOnWhea, 2, 10);
        int effectiveMargin = Math.Max(0, dailySafetyBuffer) + (isCppcGoldCore ? 2 : 0);

        if (testResult.Passed)
        {
            // Check IN-STRESS throughput regression (silent Clock Stretching under heavy FMA3/Cache load!)
            if (testResult.MeasuredThroughputOpsPerSec > 0 && state.BestVerifiedThroughputOps > 0)
            {
                double dropPct = ((state.BestVerifiedThroughputOps - testResult.MeasuredThroughputOpsPerSec) * 100.0) /
                                 state.BestVerifiedThroughputOps;
                if (dropPct >= stretchRegressionThresholdPct && testedOffset < 0)
                {
                    state.HitClockStretching = true;
                    state.HasConverged = true;
                    if (!state.HighestFailedCo.HasValue || testedOffset > state.HighestFailedCo.Value)
                    {
                        state.HighestFailedCo = testedOffset;
                    }

                    int anchorCo = state.BestThroughputCo
                        ?? state.BestVerifiedStableCo
                        ?? Math.Min(0, testedOffset + Math.Max(3, fineBackoffOnWhea));
                    int safeCo = Math.Clamp(Math.Max(anchorCo, testedOffset + 3), minFloor, maxCeil);

                    return new AdaptiveCoDecision
                    {
                        NextTestOffset = safeCo,
                        RecommendedFinalOffset = safeCo,
                        Converged = true,
                        ClockStretchingDetected = true,
                        QualityBadge = $"🏆 Picco IPC (CO {safeCo})",
                        Explanation = $"Clock Stretching rilevato a {testedOffset} (-{dropPct:F1}% throughput reale) → bloccato al picco reale CO {safeCo}"
                    };
                }
            }

            // Record peak verified throughput & deepest verified stable offset
            if (testResult.MeasuredThroughputOpsPerSec > state.BestVerifiedThroughputOps)
            {
                state.BestVerifiedThroughputOps = testResult.MeasuredThroughputOpsPerSec;
                state.BestThroughputCo = testedOffset;
            }
            if (!state.BestVerifiedStableCo.HasValue || testedOffset < state.BestVerifiedStableCo.Value)
            {
                state.BestVerifiedStableCo = testedOffset;
            }

            // Case A: Reached the platform's maximum negative CO floor AND actually tested/passed it!
            if (testedOffset <= minFloor)
            {
                state.HasConverged = true;
                int finalSafe = Math.Clamp(testedOffset + (isCppcGoldCore ? 2 : 0), minFloor, maxCeil);
                string goldNote = isCppcGoldCore ? " (+2 margine Gold Core CPPC)" : string.Empty;
                return new AdaptiveCoDecision
                {
                    NextTestOffset = finalSafe,
                    RecommendedFinalOffset = finalSafe,
                    Converged = true,
                    QualityBadge = ClassifyConvergedCoreQuality(finalSafe),
                    Explanation = $"Verificato fino al limite piattaforma ({testedOffset}){goldNote} → fissato a {finalSafe}"
                };
            }

            // Case B: We previously saw a failure deeper than this -> binary/fine converge between failed and passing
            if (state.HighestFailedCo.HasValue)
            {
                int gap = testedOffset - state.HighestFailedCo.Value;
                if (gap <= 2 || isFinalPass)
                {
                    state.HasConverged = true;
                    int finalSafe = Math.Clamp(testedOffset + effectiveMargin, minFloor, maxCeil);
                    return new AdaptiveCoDecision
                    {
                        NextTestOffset = finalSafe,
                        RecommendedFinalOffset = finalSafe,
                        Converged = true,
                        QualityBadge = ClassifyConvergedCoreQuality(finalSafe),
                        Explanation = $"Limite confermato (stabile a {testedOffset}, margine 24/7 +{effectiveMargin} → {finalSafe})"
                    };
                }

                int mid = Math.Clamp(testedOffset - Math.Max(1, gap / 2), minFloor, maxCeil);
                return new AdaptiveCoDecision
                {
                    NextTestOffset = mid,
                    // RecommendedFinalOffset is ALWAYS the last ACTUALLY verified passing CO, never the untested mid!
                    RecommendedFinalOffset = Math.Clamp(testedOffset + Math.Min(effectiveMargin, 2), minFloor, maxCeil),
                    Converged = false,
                    QualityBadge = "Affinamento...",
                    Explanation = $"Verificato a {testedOffset} → prossimo step fine: {mid}"
                };
            }

            // Case C: Still clean and hasn't found a limit yet
            if (isFinalPass)
            {
                // CRITICAL ANTI-"-30" FIX: On the FINAL pass, NEVER advance to an untested deeper CO!
                // Lock strictly to the deepest ACTUALLY verified CO (+ Gold Core headroom if applicable).
                int finalVerifiedSafe = Math.Clamp(testedOffset + (isCppcGoldCore ? 2 : 0), minFloor, maxCeil);
                return new AdaptiveCoDecision
                {
                    NextTestOffset = finalVerifiedSafe,
                    RecommendedFinalOffset = finalVerifiedSafe,
                    Converged = true,
                    QualityBadge = ClassifyConvergedCoreQuality(finalVerifiedSafe),
                    Explanation = $"Ultimo ciclo superato a {testedOffset} → salvato valore VERIFICATO {finalVerifiedSafe} (mai non testati)"
                };
            }

            int nextProbe = Math.Clamp(testedOffset - coarseStep, minFloor, maxCeil);
            return new AdaptiveCoDecision
            {
                NextTestOffset = nextProbe,
                // Keep RecommendedFinalOffset anchored to testedOffset (verified!), NOT the untested nextProbe!
                RecommendedFinalOffset = Math.Clamp(testedOffset, minFloor, maxCeil),
                Converged = false,
                QualityBadge = "Margine attivo",
                Explanation = $"Verificato a {testedOffset} → prossimo step da testare: {nextProbe}"
            };
        }

        // Core FAILED (WHEA, FFT/FMA3 checksum mismatch, or external tool error)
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
            // We already verified a stable point above this failure -> converge cleanly with 24/7 safety margin
            int safeTarget = Math.Clamp(state.BestVerifiedStableCo.Value + effectiveMargin, minFloor, maxCeil);
            state.HasConverged = true;
            return new AdaptiveCoDecision
            {
                NextTestOffset = safeTarget,
                RecommendedFinalOffset = safeTarget,
                Converged = true,
                QualityBadge = ClassifyConvergedCoreQuality(safeTarget),
                Explanation = $"Instabile a {testedOffset} → fissato a {safeTarget} (stabile {state.BestVerifiedStableCo.Value} + margine {effectiveMargin})"
            };
        }

        return new AdaptiveCoDecision
        {
            NextTestOffset = relaxed,
            RecommendedFinalOffset = relaxed,
            Converged = false,
            QualityBadge = "Backoff +CO",
            Explanation = $"Instabile a {testedOffset} → allentato a {relaxed} (da verificare)"
        };
    }

    /// <summary>
    /// Guarantees that after any diagnostic run finishes (even early or with few passes),
    /// a core is NEVER persisted with an untested deeper CO offset.
    /// </summary>
    public static int ResolveFinalVerifiedSafeOffset(
        CoreCoSearchState? state,
        int fallbackCurrentCo,
        RyzenSafetyEnvelope envelope,
        bool isCppcGoldCore,
        int dailySafetyBuffer = 2)
    {
        int minFloor = envelope.MinCoOffset;
        int maxCeil = envelope.MaxCoOffset;
        if (state == null) return Math.Clamp(fallbackCurrentCo, minFloor, maxCeil);

        if (state.BestVerifiedStableCo.HasValue)
        {
            int verified = state.BestVerifiedStableCo.Value;
            int margin = state.HighestFailedCo.HasValue || state.HitClockStretching
                ? Math.Max(0, dailySafetyBuffer) + (isCppcGoldCore ? 2 : 0)
                : (isCppcGoldCore ? 2 : 0);
            int candidate = Math.Clamp(verified + margin, minFloor, maxCeil);
            // If we never verified anything deeper than candidate, cap to candidate (never deeper than BestVerifiedStableCo!)
            return Math.Max(verified, candidate);
        }

        // No passing step recorded -> stay conservative (at least +5 relaxed from any failure, capped at 0)
        if (state.HighestFailedCo.HasValue)
        {
            return Math.Clamp(Math.Min(0, state.HighestFailedCo.Value + 5), minFloor, maxCeil);
        }

        return Math.Clamp(fallbackCurrentCo, minFloor, maxCeil);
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
        return decision.NextTestOffset;
    }

    public static string ClassifyConvergedCoreQuality(int convergedStableCo) => convergedStableCo switch
    {
        <= -26 => "★ Golden Core",
        <= -18 => "Ottimo Core",
        <= -10 => "Core nella media",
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
