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
        // Post-fix: stripping-and-rescaling the floor makes it a 0.0-vs-0.0
        // tie → Balanced.
        var vec = new MotivationVector(Relatedness: 0.30f, Autonomy: 0.0f, Competence: 0.0f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }

    [Fact]
    public void Select_RealRelatednessSignal_StillWins()
    {
        // Raw relatedness 1.0 → stripped 0.7 → rescaled 0.875.
        // autonomy 0.1; margin 0.775 > DominanceMargin (0.15) → Relatedness.
        var vec = new MotivationVector(1.0f, 0.1f, 0.1f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Relatedness);
    }

    [Fact]
    public void Select_AutonomySlightlyAboveRelatednessFloor_NowWins()
    {
        // Relatedness at the raw floor (0.3) normalizes to 0.0.
        // Autonomy 0.40 beats it by 0.40 → Autonomy wins.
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
        // Relatedness 0.78 → stripped 0.48 → rescaled 0.60.
        // Autonomy / Competence 0.55. Margin 0.05 < 0.15 → Balanced.
        var vec = new MotivationVector(Relatedness: 0.78f, Autonomy: 0.55f, Competence: 0.55f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }

    // Copilot PR #213 regression: maximal relatedness vs maximal autonomy
    // used to incorrectly select autonomy because the post-floor-strip
    // Relatedness span [0, 1.2] was narrower than Autonomy's [0, 1.5].
    // After rescale, max-vs-max is a tie → Balanced.
    [Fact]
    public void Select_EqualMaximalRelatednessAndAutonomy_ReturnsBalanced()
    {
        var vec = new MotivationVector(Relatedness: 1.5f, Autonomy: 1.5f, Competence: 0f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }

    [Fact]
    public void Select_EqualMaximalAllThreeAxes_ReturnsBalanced()
    {
        var vec = new MotivationVector(Relatedness: 1.5f, Autonomy: 1.5f, Competence: 1.5f);
        MotivationEmphasis.Select(vec).Should().Be(MotivationEmphasis.Balanced);
    }
}
