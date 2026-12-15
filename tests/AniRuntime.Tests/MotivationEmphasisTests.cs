using AniRuntime.Core.Models;
using AniRuntime.Core.Utilities;
using FluentAssertions;

namespace AniRuntime.Tests;

// Life Engine A.0b (2026-12-15, Issue #212) — Opus 5.5 review caught that
// MotivationVector.Relatedness ranges [0.3, 1.5] while Autonomy and Competence
// range [0, 1.5]. The 0.3 floor is a drift-modulator concern from the scalar
// MotivationScorer.Score contract. In MotivationEmphasis.Select's margin
// comparison that floor silently handed Relatedness a 0.3 head start.
// This test pins the normalization that strips the floor before compare.
public class MotivationEmphasisTests
{
    [Fact]
    public void Select_NullVector_ReturnsBalanced()
        => MotivationEmphasis.Select(null).Should().Be(MotivationEmphasis.Balanced);

    [Fact]
    public void Select_PreNormalization_RelatednessFloorNoLongerWinsAgainstEqualAutonomy()
    {
        // Pre-fix: relatedness 0.3 (the floor) beat autonomy 0.0 by the
        // DominanceMargin because the floor was compared unnormalized.
        // Post-fix: stripping the floor makes it a 0.0-vs-0.0 tie → Balanced.
        var vec = new MotivationVector(Relatedness: 0.30f, Autonomy: 0.0f, Competence: 0.0f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }

    [Fact]
    public void Select_RealRelatednessSignal_StillWins()
    {
        // Normalization must not break the case where Relatedness genuinely
        // dominates. Raw relatedness of 1.0 → normalized 0.7; autonomy 0.1;
        // margin 0.6 > DominanceMargin (0.15) → Relatedness.
        var vec = new MotivationVector(1.0f, 0.1f, 0.1f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Relatedness);
    }

    [Fact]
    public void Select_AutonomySlightlyAboveRelatednessFloor_NowWins()
    {
        // Pre-fix: autonomy 0.4 vs relatedness 0.3 vs competence 0 →
        // 0.4 - 0.3 = 0.10 margin, below DominanceMargin → Balanced.
        // Post-fix: normalized relatedness is 0.0 → autonomy 0.4 beats by
        // 0.40 margin, above threshold → Autonomy wins.
        var vec = new MotivationVector(Relatedness: 0.30f, Autonomy: 0.40f, Competence: 0.0f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Autonomy);
    }

    [Fact]
    public void Select_CompetenceSlightlyAboveRelatednessFloor_NowWins()
    {
        // Symmetric check for Competence.
        var vec = new MotivationVector(Relatedness: 0.30f, Autonomy: 0.0f, Competence: 0.40f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Competence);
    }

    [Fact]
    public void Select_BalancedVector_ReturnsBalanced()
    {
        // All three axes near equal → no dominance.
        var vec = new MotivationVector(Relatedness: 0.90f, Autonomy: 0.55f, Competence: 0.55f);
        // Normalized relatedness = 0.60; autonomy/competence = 0.55. Margin
        // 0.05 < 0.15 → Balanced.
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }
}
