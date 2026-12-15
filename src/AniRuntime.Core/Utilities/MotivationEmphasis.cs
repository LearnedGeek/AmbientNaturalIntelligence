using AniRuntime.Core.Models;

namespace AniRuntime.Core.Utilities;

/// <summary>
/// Theme R.4 (2026-05-24, Issue #64) — maps a Layer 2 <see cref="MotivationVector"/>
/// to a dominant emphasis key for composer-side structural branching.
/// Mirror of <see cref="RegisterPromptVariant"/>'s shape — small variant set,
/// deterministic mapping, used by composers to pick code-path branches.
///
/// <para>Threshold rule: an axis is "dominant" when it exceeds the others by
/// a clear margin (<see cref="DominanceMargin"/>). When no axis dominates,
/// the vector is <see cref="Balanced"/>.</para>
/// </summary>
public static class MotivationEmphasis
{
    public const string Relatedness = "relatedness";
    public const string Autonomy    = "autonomy";
    public const string Competence  = "competence";
    public const string Balanced    = "balanced";

    /// <summary>
    /// Margin by which an axis must exceed the others to be considered
    /// dominant. Conservative; after the A.0b normalization strips
    /// Relatedness's 0.3 floor, all three axes share the [0, 1.5] range and
    /// this margin applies symmetrically.
    /// </summary>
    public const float DominanceMargin = 0.15f;

    /// <summary>
    /// Life Engine A.0b (2026-12-15) — Opus 5.5 review caught that
    /// <see cref="MotivationVector.Relatedness"/> ranges [0.3, 1.5] while
    /// Autonomy and Competence range [0, 1.5]. The 0.3 floor is a drift-
    /// modulator concern from the scalar <see cref="MotivationScorer.Score"/>
    /// contract (no thought fully ignored). In the margin-based dominance
    /// comparison here, that floor silently handed Relatedness a 0.3
    /// head start, biasing <see cref="MotivationEmphasis"/> selection toward
    /// Relatedness even when Autonomy/Competence signals were real. Strip
    /// the floor before comparing. Unconditional — this is a bugfix, not a
    /// formula change; it ships regardless of
    /// <c>AniOptions.InputSourcedAutonomyEnabled</c>.
    /// </summary>
    public static string Select(MotivationVector? vector)
    {
        if (vector is not { } v) return Balanced;

        var r = Math.Max(0f, v.Relatedness - 0.3f);
        var a = v.Autonomy;
        var c = v.Competence;

        if (r >= a + DominanceMargin && r >= c + DominanceMargin) return Relatedness;
        if (a >= r + DominanceMargin && a >= c + DominanceMargin) return Autonomy;
        if (c >= r + DominanceMargin && c >= a + DominanceMargin) return Competence;
        return Balanced;
    }
}
