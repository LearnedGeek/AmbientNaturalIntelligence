using AniRuntime.Core;
using AniRuntime.Core.Models;
using FluentAssertions;

namespace AniRuntime.Tests;

public class MotivationScorerTests
{
    private static EmotionalState MakeState(
        float warmth = 0.6f, float energy = 0.5f, float worry = 0.2f, float playfulness = 0.5f)
        => new()
        {
            Warmth = warmth, WarmthBaseline = 0.6f,
            Energy = energy, EnergyBaseline = 0.5f,
            Worry = worry, WorryBaseline = 0.2f,
            Playfulness = playfulness, PlayfulnessBaseline = 0.5f,
        };

    [Fact]
    public void Score_HighValence_HighSeverity_ReturnsHigh()
    {
        // High relational valence (close to 1.0) + high severity = very motivated
        var score = MotivationScorer.Score(0.9f, 0.8f, MakeState(warmth: 0.9f, playfulness: 0.8f));
        score.Should().BeGreaterThan(1.2f);
    }

    [Fact]
    public void Score_DetachedValence_LowSeverity_ReturnsLow()
    {
        // PR #226 (2026-12-17): relationalValence is proximity-to-caregiver
        // (0.0 = detached, 1.0 = deeply tied), not polarity-around-0.5.
        // Detached (0.1) + low severity = routine thought, no Relatedness pressure.
        var score = MotivationScorer.Score(0.1f, 0.1f, MakeState());
        score.Should().BeLessThan(0.6f);
    }

    [Fact]
    public void Score_AlwaysWithinBounds()
    {
        // Min case
        var min = MotivationScorer.Score(0.5f, 0f, MakeState());
        min.Should().BeGreaterOrEqualTo(0.3f);

        // Max case
        var max = MotivationScorer.Score(1.0f, 1.0f, MakeState(warmth: 1f, playfulness: 1f));
        max.Should().BeLessOrEqualTo(1.5f);
    }

    [Fact]
    public void Score_HighValence_IncreasesMotivation()
    {
        var baseline = MakeState();
        var low = MotivationScorer.Score(0.5f, 0.5f, baseline);
        var high = MotivationScorer.Score(0.95f, 0.5f, baseline);
        high.Should().BeGreaterThan(low);
    }

    [Fact]
    public void Score_HighSeverity_IncreasesMotivation()
    {
        var baseline = MakeState();
        var low = MotivationScorer.Score(0.7f, 0.1f, baseline);
        var high = MotivationScorer.Score(0.7f, 0.9f, baseline);
        high.Should().BeGreaterThan(low);
    }

    [Fact]
    public void ScoreVector_DetachedThought_HasLowerRelatednessThanCaregiverDirected()
    {
        // PR #226 Devin review (2026-12-17): under the pre-fix polarity fold,
        // a detached thought (valence=0.1) got valenceIntensity=0.8 — higher
        // than a moderately caregiver-tied thought at valence=0.7 (also 0.4).
        // Devin's example: "cold hands" scores 0.1 relational valence, gets
        // ~0.88 Relatedness, wins the dominance comparison, triggers
        // connection emphasis on the next prompt. Regression test: at the
        // SAME severity, detached must score LOWER on Relatedness than
        // caregiver-directed.
        var state = MakeState();
        var detached   = MotivationScorer.ScoreVector(
            relationalValence: 0.1f, severity: 0.5f, state, worldOriginFraction: 0f);
        var caregiverDirected = MotivationScorer.ScoreVector(
            relationalValence: 0.9f, severity: 0.5f, state, worldOriginFraction: 0f);

        detached.Relatedness.Should().BeLessThan(caregiverDirected.Relatedness,
            "proximity classifier is monotonic — detached thoughts must not boost Relatedness");
    }

    [Fact]
    public void Score_WarmthAboveBaseline_DoesNotMoveRelatedness()
    {
        // A.1.5 Channel 1 (#218, 2026-12-17): previously warmth above
        // baseline amplified Relatedness via positiveRelationalImpact — a
        // self-output feedback term that created R.4 loop gain. Term is
        // now removed; warmth/playfulness should NOT affect Relatedness.
        var cold = MakeState(warmth: 0.6f, playfulness: 0.5f); // at baselines
        var warm = MakeState(warmth: 0.9f, playfulness: 0.9f); // above baselines
        var scoreCold = MotivationScorer.Score(0.7f, 0.5f, cold);
        var scoreWarm = MotivationScorer.Score(0.7f, 0.5f, warm);
        scoreWarm.Should().Be(scoreCold,
            "warmth/playfulness above baseline must not feed back into Relatedness");
    }

    // ── Feature 42 Phase 2a — ScoreVector three-axis output ─────────────────
    // Ryan & Deci SDT: relatedness / autonomy / competence axes computed from
    // the same per-cycle signals as the scalar. Phase 2a is measurement-only;
    // these tests verify each axis's shape and the delegation contract with
    // the existing scalar API.

    [Fact]
    public void ScoreVector_DelegationContract_ScalarEqualsRelatedness()
    {
        // Contract: MotivationScorer.Score(...) must return the exact same
        // float as MotivationScorer.ScoreVector(..., 0f).Relatedness. The
        // scalar API is preserved verbatim as a thin delegator.
        var state = MakeState(warmth: 0.85f, playfulness: 0.7f);
        var scalar = MotivationScorer.Score(0.8f, 0.6f, state);
        var vector = MotivationScorer.ScoreVector(0.8f, 0.6f, state, worldOriginFraction: 0f);
        vector.Relatedness.Should().Be(scalar);
    }

    [Fact]
    public void ScoreVector_Relatedness_RespectsExistingBounds()
    {
        // Relatedness preserves the original Score() [0.3, 1.5] bounds.
        var min = MotivationScorer.ScoreVector(0.5f, 0f, MakeState(), 0f);
        min.Relatedness.Should().BeGreaterOrEqualTo(0.3f);
        min.Relatedness.Should().BeLessOrEqualTo(1.5f);

        var max = MotivationScorer.ScoreVector(1.0f, 1.0f,
                      MakeState(warmth: 1f, playfulness: 1f), 0f);
        max.Relatedness.Should().BeLessOrEqualTo(1.5f);
    }

    [Fact]
    public void ScoreVector_Autonomy_HighWhenDetachedAndHighSeverity()
    {
        // PR #226 (2026-12-17): peak legacy Autonomy is detached-thought
        // (valence→0) + high severity. Pre-fix used Math.Abs(x-0.5)*2 folding
        // which put the peak at valence=0.5; that was wrong because the
        // classifier emits proximity, not polarity. Valence=0.1 (detached,
        // high severity) now gives valenceNeutrality=0.9 → autonomy ≈ 1.21.
        var vec = MotivationScorer.ScoreVector(
            relationalValence: 0.1f, severity: 0.9f, MakeState(), worldOriginFraction: 0f);
        vec.Autonomy.Should().BeGreaterThan(1.0f);
    }

    [Fact]
    public void ScoreVector_Autonomy_ZeroWhenSeverityZero()
    {
        // No emotional weight → no autonomy pressure regardless of valence.
        var vec = MotivationScorer.ScoreVector(0.5f, 0f, MakeState(), 0f);
        vec.Autonomy.Should().Be(0f);
    }

    [Fact]
    public void ScoreVector_Autonomy_LowWhenCaregiverDirected()
    {
        // Extreme valence (clearly about the contact) → autonomy near zero
        // even with high severity, because the thought is caregiver-directed.
        var vec = MotivationScorer.ScoreVector(
            relationalValence: 0.95f, severity: 0.9f, MakeState(), 0f);
        vec.Autonomy.Should().BeLessThan(0.2f);
    }

    [Fact]
    public void ScoreVector_Autonomy_WithinBounds()
    {
        var min = MotivationScorer.ScoreVector(1f, 0f, MakeState(), 0f);
        min.Autonomy.Should().BeGreaterOrEqualTo(0f);

        // Peak legacy Autonomy: fully-detached thought (valenceNeutrality=1)
        // × full severity → autonomy = 1.5.
        var max = MotivationScorer.ScoreVector(0f, 1.0f, MakeState(), 0f);
        max.Autonomy.Should().BeLessOrEqualTo(1.5f);
    }

    [Fact]
    public void ScoreVector_Competence_ZeroWhenNoWorldSubstrate()
    {
        // No World-origin memories in retrieval pool → no competence pressure.
        var vec = MotivationScorer.ScoreVector(0.7f, 0.5f, MakeState(), worldOriginFraction: 0f);
        vec.Competence.Should().Be(0f);
    }

    [Fact]
    public void ScoreVector_Competence_ProportionalToWorldFraction()
    {
        var quarter = MotivationScorer.ScoreVector(0.5f, 0.5f, MakeState(), 0.25f);
        var half    = MotivationScorer.ScoreVector(0.5f, 0.5f, MakeState(), 0.50f);
        var full    = MotivationScorer.ScoreVector(0.5f, 0.5f, MakeState(), 1.00f);

        half.Competence.Should().BeGreaterThan(quarter.Competence);
        full.Competence.Should().BeGreaterThan(half.Competence);
        full.Competence.Should().BeLessOrEqualTo(1.5f);
    }

    [Fact]
    public void ScoreVector_Competence_ClampsOutOfRangeWorldFraction()
    {
        // Caller mistakes (fraction > 1 or negative) must not propagate as
        // out-of-range axis values. Clamped internally.
        var over  = MotivationScorer.ScoreVector(0.5f, 0.5f, MakeState(), 2.5f);
        var under = MotivationScorer.ScoreVector(0.5f, 0.5f, MakeState(), -0.3f);
        over.Competence.Should().BeLessOrEqualTo(1.5f);
        under.Competence.Should().BeGreaterOrEqualTo(0f);
    }

    [Fact]
    public void ScoreVector_AxesAreIndependent()
    {
        // Relatedness and autonomy should both respond to their own signals
        // without forcing the other to zero. Competence is independent of
        // both valence and severity.
        var caregiver = MotivationScorer.ScoreVector(0.9f, 0.8f, MakeState(warmth: 0.9f), 0.5f);
        caregiver.Relatedness.Should().BeGreaterThan(1.0f);
        caregiver.Competence.Should().BeGreaterThan(0.5f);
        // Autonomy still has a signal here because severity is nonzero even
        // though valence is extreme — it's just small.
        caregiver.Autonomy.Should().BeGreaterOrEqualTo(0f);
    }

    // ── Life Engine A.0b — input-sourced autonomy ──────────────────────────
    // Issue #212 (2026-12-15). Autonomy no longer derives from
    // severity × valenceNeutrality (judgment-on-locked-output); it combines
    // body-state (Restlessness + AmbientBodySense + (1-Tiredness)) with the
    // share of retrieval classified as self-originated (OwnOutput + Anchored).

    private static EmotionalState MakeStateBody(
        float tiredness = 0.2f, float restlessness = 0.2f,
        float grounded = 0.5f, float ambient = 0.3f)
    {
        var s = MakeState();
        s.Tiredness = tiredness;
        s.Restlessness = restlessness;
        s.Groundedness = grounded;
        s.AmbientBodySense = ambient;
        return s;
    }

    [Fact]
    public void ScoreVector_InputSourcedAutonomy_HighBodyDrive_ProducesHighAutonomy()
    {
        // With default BodyStateShare=0.5, body-only autonomy caps at 0.75
        // (0.5 share × 1.5 scale). Max out body state, expect above 0.6.
        var state = MakeStateBody(tiredness: 0.1f, restlessness: 0.9f, ambient: 0.8f);
        var vec = MotivationScorer.ScoreVector(
            0.5f, 0.1f, state, worldOriginFraction: 0f,
            selfOriginatedFraction: 0f, useInputSourcedAutonomy: true);
        vec.Autonomy.Should().BeGreaterThan(0.6f);
    }

    [Fact]
    public void ScoreVector_InputSourcedAutonomy_BothSignalsHigh_ProducesMaxAutonomy()
    {
        // Both body-state AND self-origin-share maxed → autonomy approaches 1.5.
        var state = MakeStateBody(tiredness: 0.0f, restlessness: 1.0f, ambient: 1.0f);
        var vec = MotivationScorer.ScoreVector(
            0.5f, 0.1f, state, worldOriginFraction: 0f,
            selfOriginatedFraction: 1.0f, useInputSourcedAutonomy: true);
        vec.Autonomy.Should().BeGreaterThan(1.4f);
    }

    [Fact]
    public void ScoreVector_InputSourcedAutonomy_HighSelfOriginShare_ProducesHighAutonomy()
    {
        var state = MakeStateBody(tiredness: 0.9f, restlessness: 0.1f, ambient: 0.1f);
        var vec = MotivationScorer.ScoreVector(
            0.5f, 0.1f, state, worldOriginFraction: 0f,
            selfOriginatedFraction: 1.0f, useInputSourcedAutonomy: true);
        vec.Autonomy.Should().BeGreaterThan(0.6f);
    }

    [Fact]
    public void ScoreVector_InputSourcedAutonomy_LowOnBothAxes_ProducesLowAutonomy()
    {
        var state = MakeStateBody(tiredness: 0.95f, restlessness: 0.05f, ambient: 0.1f);
        var vec = MotivationScorer.ScoreVector(
            0.5f, 0.9f, state, worldOriginFraction: 0f,
            selfOriginatedFraction: 0.05f, useInputSourcedAutonomy: true);
        vec.Autonomy.Should().BeLessThan(0.3f);
    }

    [Fact]
    public void ScoreVector_InputSourcedAutonomy_DecoupledFromSeverityAndValence()
    {
        // The whole point of A.0b: autonomy no longer depends on the
        // severity × valenceNeutrality product (judgments on locked output).
        // Holding body-state + self-origin-share constant, varying
        // severity/valence must leave autonomy unchanged.
        var state = MakeStateBody(tiredness: 0.3f, restlessness: 0.5f, ambient: 0.4f);
        var a1 = MotivationScorer.ScoreVector(
            0.1f, 0.1f, state, 0f,
            selfOriginatedFraction: 0.3f, useInputSourcedAutonomy: true).Autonomy;
        var a2 = MotivationScorer.ScoreVector(
            0.9f, 0.9f, state, 0f,
            selfOriginatedFraction: 0.3f, useInputSourcedAutonomy: true).Autonomy;
        a1.Should().BeApproximately(a2, 0.0001f);
    }

    [Fact]
    public void ScoreVector_LegacyFormula_UnchangedWhenFlagOff()
    {
        // Backward-compat: existing call sites that do NOT pass the A.0b
        // params still hit the severity × valenceNeutrality × 1.5 formula.
        // PR #226 (2026-12-17): valenceNeutrality is now 1 - proximity
        // (monotonic) rather than 1 - |x-0.5|×2 (polarity fold). The pre-fix
        // expected value (0.45) pinned the fold; updated to the proximity
        // semantics the classifier actually emits.
        var state = MakeState();
        var legacy = MotivationScorer.ScoreVector(0.7f, 0.5f, state, 0.2f);
        // Legacy formula: autonomy = severity × valenceNeutrality × 1.5
        //                = 0.5 × (1 - 0.7) × 1.5 = 0.5 × 0.3 × 1.5 = 0.225
        legacy.Autonomy.Should().BeApproximately(0.225f, 0.001f);
    }

    [Fact]
    public void ScoreVector_AutonomyWeights_Override_ChangesOutput()
    {
        // Confirm weights thread through from AniOptions.
        var state = MakeStateBody(tiredness: 0.5f, restlessness: 1.0f, ambient: 0.0f);
        var defaults = MotivationScorer.ScoreVector(
            0.5f, 0.1f, state, 0f,
            selfOriginatedFraction: 0f, useInputSourcedAutonomy: true);
        var restlessnessHeavy = MotivationScorer.ScoreVector(
            0.5f, 0.1f, state, 0f,
            selfOriginatedFraction: 0f, useInputSourcedAutonomy: true,
            autonomyWeights: new MotivationScorer.AutonomyWeights(
                BodyRestlessness: 1.0f, BodyAmbient: 0f, BodyWakefulness: 0f,
                BodyStateShare: 1.0f));
        restlessnessHeavy.Autonomy.Should().BeGreaterThan(defaults.Autonomy);
    }
}
