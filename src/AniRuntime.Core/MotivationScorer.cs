using AniRuntime.Core.Models;

namespace AniRuntime.Core;

/// <summary>
/// Feature 33 (Liu et al. 2025): Motivation scoring for inner thoughts.
///
/// Each thought is scored on three dimensions (adapted from Liu et al.'s
/// proactive agent framework):
///   1. Relevance — how connected is this thought to the contact?
///   2. Information gap — is this thought novel or just repetition?
///   3. Expected impact — would sharing this thought deepen the relationship?
///
/// Unlike the original paper's approach (LLM-scored), this implementation
/// derives motivation from signals already computed in the cognitive cycle:
/// relational valence, emotional severity, and emotional state. This avoids
/// adding an extra LLM call per cycle, consistent with the pipeline
/// simplification principle (March 23, 2026).
///
/// The motivation score (0.0–1.5) multiplies the desire drift for that cycle.
/// High-motivation thoughts accelerate desire; low-motivation thoughts
/// contribute less to outreach pressure.
///
/// Agentic Lens Layer 2 Phase 2a (Apr 2026): <see cref="ScoreVector"/>
/// returns a three-axis <see cref="MotivationVector"/> drawn from Ryan &amp;
/// Deci SDT (relatedness / autonomy / competence). The existing scalar
/// <see cref="Score"/> is preserved verbatim and now delegates to the
/// <see cref="MotivationVector.Relatedness"/> component — identical
/// behaviour, no drift-math change.
///
/// Live consumption as of 2026-11-05: Theme R.4 (commit <c>7ba5a62</c>,
/// 2026-05-24) wired the vector straight into three composers via
/// <c>MotivationEmphasis.Select</c>. Life Engine A.−1 (2026-11-05) placed
/// that wiring behind <c>AniOptions.MotivationEmphasisEnabled</c> for the
/// 72-hour observation window; the file-level "logging only" framing that
/// shipped with Phase 2a is obsolete. See
/// <c>spec/ANI-Life-Engine-Design.md</c> §6 Candidate A.−1.
/// </summary>
public static class MotivationScorer
{
    /// <summary>
    /// Computes a motivation multiplier for a thought based on existing signals.
    /// Returns a value in [0.3, 1.5] — no thought is fully ignored (0.3 min),
    /// and exceptional thoughts get up to 1.5x desire acceleration.
    ///
    /// Preserved verbatim as the relatedness-only scalar API. Delegates to
    /// <see cref="ScoreVector"/> with <c>worldOriginFraction = 0</c> since
    /// competence is not observable from the scalar call site.
    /// </summary>
    public static float Score(float relationalValence, float severity, EmotionalState emotions)
        => ScoreVector(relationalValence, severity, emotions, worldOriginFraction: 0f).Relatedness;

    /// <summary>
    /// A.0b weight bundle — threaded from AniOptions at the cycle call site.
    /// Passed to <see cref="ScoreVector"/> so the static method stays free of
    /// options dependencies.
    /// </summary>
    public readonly record struct AutonomyWeights(
        float BodyRestlessness,
        float BodyAmbient,
        float BodyWakefulness,
        float BodyStateShare);

    /// <summary>
    /// Computes a three-axis motivation vector for a thought.
    ///
    ///   - Relatedness ∈ [0.3, 1.5]: caregiver-directed motivation.
    ///     Same composition as the existing scalar — distance-from-neutral
    ///     valence × 0.45 + severity × 0.30 + emotional impact × 0.25,
    ///     mapped from [0, 1] into [0.3, 1.5].
    ///
    ///   - Autonomy ∈ [0, 1.5]: self-state-directed motivation. Rises
    ///     when the thought carries emotional intensity (severity &gt; 0)
    ///     but low caregiver-valence (near-neutral relational valence).
    ///     Inverse pattern of Relatedness on the valence axis, weighted
    ///     by severity. See plan §2.2.
    ///
    ///     **Known construction defect (Life Engine Opus 5.5 review §Q2
    ///     bullet 3, §Q3 point 2 — 2026-11-05):** <c>valenceIntensity</c>
    ///     and <c>valenceNeutrality</c> are derived from the same scalar
    ///     (one LLM score on one thought), so autonomy is anticorrelated
    ///     with relatedness by construction, not by independent
    ///     measurement. The SDT framing is aspirational. Life Engine
    ///     A.0b redefines autonomy from input-sourced signals; do not
    ///     reason about this formula as a standalone drive until that
    ///     work ships.
    ///
    ///   - Competence ∈ [0, 1.5]: world-engagement motivation. Rises
    ///     proportionally with the fraction of the retrieval pool
    ///     classified as <see cref="RetrievalOrigin.World"/> (Layer 1
    ///     classifier). When no World-origin memories are present the
    ///     competence axis contributes zero.
    ///
    /// All three axes normalise to share the drift-modulator contract at
    /// the DesireEngine layer. <paramref name="worldOriginFraction"/> is
    /// expected in [0, 1]; values outside are clamped.
    /// </summary>
    public static MotivationVector ScoreVector(
        float relationalValence,
        float severity,
        EmotionalState emotions,
        float worldOriginFraction,
        float selfOriginatedFraction = 0f,
        bool useInputSourcedAutonomy = false,
        AutonomyWeights? autonomyWeights = null)
    {
        // ── Shared signals used across axes ────────────────────────────────
        // PR #226 Devin review (2026-12-17): relationalValence is a
        // proximity-to-caregiver score from InnerThoughtMetadataPromptCommand
        // (0.0 = detached, 1.0 = deeply tied — see that prompt's valence
        // rubric), NOT a polarity-around-0.5 signal. Pre-fix used
        // Math.Abs(x - 0.5) * 2, which gave detached thoughts (x=0.1) an
        // intensity of 0.8 — backwards. Use the proximity score directly:
        // monotonic increasing for Relatedness, monotonic decreasing (via
        // 1-x) for the legacy Autonomy fallback's valenceNeutrality.
        var valenceIntensity = Math.Clamp(relationalValence, 0f, 1f); // [0, 1]

        // Inverse: high when thought is NOT about the contact.
        var valenceNeutrality = 1f - valenceIntensity; // [0, 1]

        // ── Relatedness — A.1.5 follow-up (#218, 2026-12-17) ───────────────
        // Previously: valenceIntensity × 0.45 + severity × 0.30 +
        // positiveRelationalImpact × 0.25. The impact term was a warm-
        // feedback input (warmth/play above baseline → emphasize relational
        // thought → more warmth next cycle → R.4 amplification). A.1.5
        // Channel 1 flagged this; the term is now removed and the remaining
        // two inputs rebalance proportionally (0.45/0.75 and 0.30/0.75) so
        // max raw still hits 1.0 and Relatedness still peaks at 1.5 —
        // competing fairly with Autonomy/Competence on a non-warm cycle.
        var relatednessRaw = (valenceIntensity * 0.60f)
                           + (severity         * 0.40f);
        var relatedness = 0.3f + (relatednessRaw * 1.2f);

        // ── Autonomy ───────────────────────────────────────────────────────
        float autonomy;
        if (useInputSourcedAutonomy)
        {
            // Life Engine A.0b: input-sourced autonomy from body-state +
            // self-originated retrieval share. Decoupled from thought-content
            // judgments — rises when Ani's body/perception stream has its own
            // pull OR when retrieval is substrate-balanced away from caregiver.
            var w = autonomyWeights ?? new AutonomyWeights(
                BodyRestlessness: 0.40f,
                BodyAmbient:      0.30f,
                BodyWakefulness:  0.30f,
                BodyStateShare:   0.50f);

            var wakefulness   = 1f - Math.Clamp(emotions.Tiredness, 0f, 1f);
            var bodyDrive     = Math.Clamp(
                  (Math.Clamp(emotions.Restlessness, 0f, 1f)     * w.BodyRestlessness)
                + (Math.Clamp(emotions.AmbientBodySense, 0f, 1f) * w.BodyAmbient)
                + (wakefulness                                   * w.BodyWakefulness),
                  0f, 1f);
            var substrateDrive = Math.Clamp(selfOriginatedFraction, 0f, 1f);

            var bodyShare = Math.Clamp(w.BodyStateShare, 0f, 1f);
            var autonomyRaw = (bodyDrive * bodyShare) + (substrateDrive * (1f - bodyShare));
            autonomy = autonomyRaw * 1.5f;
        }
        else
        {
            // Legacy formula — severity × valenceNeutrality × 1.5.
            // Known construction defect: anticorrelated with Relatedness by
            // construction (both derived from the same scalar). Kept for
            // flag-off rollback; see A.0b branch above.
            var autonomyRaw = severity * valenceNeutrality; // [0, 1]
            autonomy = autonomyRaw * 1.5f;
        }

        // ── Competence — presence of World-origin substrate in retrieval ───
        // Proportional to the fraction of the retrieval pool classified as
        // RetrievalOrigin.World. Zero when no World substrate is present.
        // Mapped [0, 1] → [0, 1.5].
        var clampedWorldFraction = Math.Clamp(worldOriginFraction, 0f, 1f);
        var competence = clampedWorldFraction * 1.5f;

        return new MotivationVector(relatedness, autonomy, competence);
    }
}
