using AniRuntime.Core;
using AniRuntime.Core.Models;
using AniRuntime.LLM;
using AniRuntime.LLM.Prompts;
using FluentAssertions;

namespace AniRuntime.Tests;

/// <summary>
/// Theme R Phase R.6 (2026-05-24, Issue #64) — spec tests pinning the
/// structural contribution-trajectory branch in Outreach + Reply composers.
///
/// Per R.0 contract: high vs low recent volatility produces different
/// prompts. Null trajectory → no extra rule (existing prompt only).
/// </summary>
public class ThemeR6ContributionTrajectoryTests
{
    private static ContextSnapshot SnapshotWith(EmotionalContributionTrajectory? trajectory) => new()
    {
        CharacterState = new CharacterStateDoc
        {
            Name               = "Ani",
            PrimaryContactName = "Mark",
            CoreTraits         = ["warm", "curious"],
            Occupation         = "Bookstore",
        },
        DesireState             = new DesireState(),
        EmotionalState          = new EmotionalState(),
        RecentMemory            = [],
        RelevantMemory          = [],
        OpenLoops               = [],
        Perceptions             = [],
        RecentHistory           = [],
        SimilarRecentThoughts   = [],
        BuiltAt                 = DateTimeOffset.UtcNow,
        ContributionTrajectory  = trajectory,
    };

    private static ConversationThread EmptyThread() => new()
    {
        Id            = Guid.NewGuid(),
        StartedAt     = DateTimeOffset.UtcNow.AddMinutes(-1),
        LastMessageAt = DateTimeOffset.UtcNow,
        InitiatedBy   = Roles.Mark,
        Messages      = [],
    };

    // (Outreach volatility tests removed when OutreachMessagePromptCommand was
    // retired under Theme K.3; Audit Root B 2026-11-05. The Reply branch below
    // exercises the same rule-text through LeanConversationPromptCommand.)

    [Fact]
    public void Reply_NullTrajectory_NoExtraRule()
    {
        // Flag ON but trajectory is null — the switch's property patterns
        // don't match null, falling to _ → empty rule. Exercises the real
        // null guard, not the flag-off path (which has its own coverage).
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(null), EmptyThread(),
            contributionTrajectoryEnabled: true);

        system.Should().NotContain("fluctuating recently");
        system.Should().NotContain("stable recently");
    }

    // ── Reply — volatility branch ─────────────────────────────────

    [Fact]
    public void Reply_HighVolatility_AddsLightTouchRule()
    {
        var trajectory = new EmotionalContributionTrajectory(
            RecentVolatility: 0.6f,
            DominantRegistersRecent: ["Frustration", "Wistful"]);
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(trajectory), EmptyThread(),
            contributionTrajectoryEnabled: true);

        system.Should().Contain("fluctuating recently");
        system.Should().Contain("keep the reply light");
    }

    [Fact]
    public void Reply_LowVolatility_AddsFreshRegisterPermissionRule()
    {
        // A.1.5 Channel 2 (#219, 2026-12-17): low-volatility branch rewritten
        // from lock-endorsing ("confident continuation is fine") to counter-
        // cyclical ("a fresh register is available if the moment warrants").
        var trajectory = new EmotionalContributionTrajectory(
            RecentVolatility: 0.05f,
            DominantRegistersRecent: ["Curiosity"]);
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(trajectory), EmptyThread(),
            contributionTrajectoryEnabled: true);

        system.Should().Contain("stable recently");
        system.Should().Contain("fresh register is available");
        system.Should().NotContain("confident continuation",
            "lock-endorsing wording was the R.6 amplifier — must not reappear");
    }

    [Fact]
    public void Reply_BehaviorDiffers_HighVsLowVolatility()
    {
        var (high, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(new EmotionalContributionTrajectory(0.7f, ["Tenderness"])),
            EmptyThread(), contributionTrajectoryEnabled: true);
        var (low, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(new EmotionalContributionTrajectory(0.1f, ["Tenderness"])),
            EmptyThread(), contributionTrajectoryEnabled: true);

        high.Should().NotBe(low);
    }

    // ── Boundary case at threshold (0.4 exact) ──────────────────────

    [Fact]
    public void Trajectory_VolatilityAtThreshold_TreatedAsLow()
    {
        // Threshold rule: > 0.4 is high, <= 0.4 is low.
        var trajectory = new EmotionalContributionTrajectory(
            RecentVolatility: 0.4f,
            DominantRegistersRecent: ["Tenderness"]);
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(trajectory), EmptyThread(),
            contributionTrajectoryEnabled: true);

        system.Should().Contain("stable recently",
            "0.4 exact is the boundary; treated as low (stable)");
    }

    // ── A.1.5 Channel 2 (#219) — default-off regression pins ──────────
    // These pin the three independent default sites so reverting any one
    // back to `true` would fail a test. Without them, the explicit-flag
    // tests above stay green even if the default flips.

    [Fact]
    public void AniOptions_ContributionTrajectoryEnabled_DefaultIsFalse()
    {
        new AniOptions().ContributionTrajectoryEnabled.Should().BeFalse(
            "A.1.5 Channel 2: default must stay off until the rewritten "
            + "low-volatility wording is dogfood-validated (issue #219).");
    }

    [Fact]
    public void LeanConversationPromptInput_ContributionTrajectoryEnabled_DefaultIsFalse()
    {
        var input = new LeanConversationPromptInput(
            Snapshot: SnapshotWith(null),
            Thread: EmptyThread());

        input.ContributionTrajectoryEnabled.Should().BeFalse(
            "record param default must match AniOptions default (#219).");
    }

    [Fact]
    public void PromptBuilder_WithNonNullTrajectory_AndDefaultFlag_InjectsNoRule()
    {
        // Non-null trajectory + default flag arg (no explicit value) → the
        // trajectory switch must NOT fire. Pins the PromptBuilder param
        // default alongside the two above.
        var trajectory = new EmotionalContributionTrajectory(
            RecentVolatility: 0.1f,
            DominantRegistersRecent: ["Tenderness"]);
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(trajectory), EmptyThread());

        system.Should().NotContain("stable recently");
        system.Should().NotContain("fluctuating recently");
        system.Should().NotContain("fresh register is available");
    }
}
