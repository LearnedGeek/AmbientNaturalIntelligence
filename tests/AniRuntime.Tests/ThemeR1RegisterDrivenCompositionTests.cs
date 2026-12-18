using AniRuntime.Core;
using AniRuntime.Core.Models;
using AniRuntime.Core.Utilities;
using AniRuntime.LLM;
using FluentAssertions;

namespace AniRuntime.Tests;

/// <summary>
/// Theme R Phase R.1 (2026-05-24, Issue #64) — spec tests pinning the
/// structural register-driven branch in
/// <see cref="PromptBuilder.BuildLeanConversationPrompt"/>.
/// (The Outreach composer branch was retired under Theme K.3 and its tests
/// were removed in Audit Root B 2026-11-05.)
///
/// <para>
/// R.0 contract: "Behavior must differ when input differs." These tests
/// verify the system prompt text varies across the three variant keys
/// (<see cref="RegisterPromptVariant.DefaultWarm"/>,
/// <see cref="RegisterPromptVariant.Reflective"/>,
/// <see cref="RegisterPromptVariant.HonestEdge"/>). Null /
/// unrecognized register → default-warm shape (existing prompt).
/// </para>
///
/// <para>
/// These tests do NOT assert model behavior — only that the prompt the
/// model sees differs structurally per register. Empirical validation
/// of behavior change is via production observation per R.1 acceptance.
/// </para>
/// </summary>
public class ThemeR1RegisterDrivenCompositionTests
{
    private static ContextSnapshot SnapshotWith(string? register) => new()
    {
        CharacterState = new CharacterStateDoc
        {
            Name               = "Ani",
            PrimaryContactName = "Mark",
            CoreTraits         = ["warm", "curious"],
            Occupation         = "Bookstore",
        },
        DesireState           = new DesireState(),
        EmotionalState        = new EmotionalState(),
        RecentMemory          = [],
        RelevantMemory        = [],
        OpenLoops             = [],
        Perceptions           = [],
        RecentHistory         = [],
        SimilarRecentThoughts = [],
        BuiltAt               = DateTimeOffset.UtcNow,
        DominantRegister      = register,
    };

    private static ConversationThread EmptyThread() => new()
    {
        Id            = Guid.NewGuid(),
        StartedAt     = DateTimeOffset.UtcNow.AddMinutes(-1),
        LastMessageAt = DateTimeOffset.UtcNow,
        InitiatedBy   = Roles.Mark,
        Messages      = [],
    };

    // ── RegisterPromptVariant.Select mapping ─────────────────────────────

    [Theory]
    // Canonical RegisterFamily names (QwenRegisterClassifier output).
    [InlineData("Tenderness",   RegisterPromptVariant.DefaultWarm)]
    [InlineData("Playfulness",  RegisterPromptVariant.DefaultWarm)]
    [InlineData("Delight",      RegisterPromptVariant.DefaultWarm)]
    [InlineData("Curiosity",    RegisterPromptVariant.DefaultWarm)]
    [InlineData("Warmth",       RegisterPromptVariant.DefaultWarm)]
    [InlineData("Existential",  RegisterPromptVariant.Reflective)]
    [InlineData("Concern",      RegisterPromptVariant.Reflective)]
    [InlineData("Longing",      RegisterPromptVariant.HonestEdge)]
    [InlineData("Yearning",     RegisterPromptVariant.HonestEdge)]
    [InlineData("Hurt",         RegisterPromptVariant.HonestEdge)]
    // Canonical Resilience is intentionally unmapped — steadfast-under-
    // adversity doesn't cleanly fit any current variant. Pinned here so
    // the documented fallback behavior is caught if it drifts. Filed as
    // follow-up for a focused call (#220 thread).
    [InlineData("Resilience",   RegisterPromptVariant.DefaultWarm)]
    // Legacy aliases (pre-canonical taxonomy).
    [InlineData("Desire",       RegisterPromptVariant.DefaultWarm)]
    [InlineData("Wistful",      RegisterPromptVariant.Reflective)]
    [InlineData("Frustration",  RegisterPromptVariant.HonestEdge)]
    // Null / unrecognized fallback.
    [InlineData(null,           RegisterPromptVariant.DefaultWarm)]
    [InlineData("",             RegisterPromptVariant.DefaultWarm)]
    [InlineData("Unclassified", RegisterPromptVariant.DefaultWarm)]
    public void Select_MapsRegisterToVariantKey(string? register, string expectedVariant)
    {
        RegisterPromptVariant.Select(register).Should().Be(expectedVariant);
    }

    // ── LeanConversationPrompt — structural branch ────────────────────────
    // (OutreachMessagePrompt tests removed when the composer was retired under
    // Theme K.3; Audit Root B 2026-11-05. Outreach register effect now comes
    // from the fine-tuned model's response to the user prompt, not a composer
    // branch, so there is no composer-level assertion to carry forward.)

    [Fact]
    public void LeanConversation_DefaultWarmRegister_UsesDefaultEnergyRule()
    {
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Tenderness"), EmptyThread());

        system.Should().Contain("Match the energy and length of the conversation.");
        system.Should().NotContain("lean quieter");
        system.Should().NotContain("don't soften what's true");
    }

    [Fact]
    public void LeanConversation_ReflectiveRegister_UsesQuieterEnergyRule()
    {
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Existential"), EmptyThread());

        system.Should().Contain("lean quieter");
        system.Should().Contain("Silence-shaped replies are fine",
            "reflective variant must allow short / quiet replies in reply mode");
    }

    [Fact]
    public void LeanConversation_HonestEdgeRegister_UsesHonestEnergyRule()
    {
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Longing"), EmptyThread());

        system.Should().Contain("don't soften what's true");
        system.Should().Contain("No warm-decoration over honest feeling");
    }

    [Fact]
    public void LeanConversation_BehaviorDiffers_AcrossThreeVariants()
    {
        var (warmSystem, _)       = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Playfulness"), EmptyThread());
        var (reflectiveSystem, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Wistful"), EmptyThread());
        var (edgeSystem, _)       = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith("Frustration"), EmptyThread());

        warmSystem.Should().NotBe(reflectiveSystem);
        warmSystem.Should().NotBe(edgeSystem);
        reflectiveSystem.Should().NotBe(edgeSystem);
    }

    [Fact]
    public void LeanConversation_NullRegister_DefaultsToDefaultEnergyRule()
    {
        var (system, _) = PromptBuilder.BuildLeanConversationPrompt(
            SnapshotWith(null), EmptyThread());

        system.Should().Contain("Match the energy and length of the conversation.",
            "null register must default to existing warm-shape (no regression for cold-start state)");
    }
}
