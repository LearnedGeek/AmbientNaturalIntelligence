using AniRuntime.Core.Models;
using AniRuntime.LLM.Prompts;
using FluentAssertions;
using Xunit;

namespace AniRuntime.Tests;

/// <summary>
/// Issue #221 (2026-12-16) — regression tests for the outreach-composer
/// speaker-anchor fix. The 2026-12-16 19:21:49 UTC outreach
/// ("you look so soft in his hoodie... forever isn't paused, Ani")
/// traced to the composition call shape:
/// <c>ChatAsync(systemPrompt="", history=..., userMessage=recentThought)</c>
/// which made the model reply TO Ani's first-person interior monologue
/// in observational second-person voice. These tests pin the structural
/// anchor that prevents that shape from recurring:
///
/// 1. System prompt is non-empty (not deferring to Modelfile SYSTEM).
/// 2. System prompt names Ani as speaker and the primary contact as addressee.
/// 3. System prompt names the speech act as an SMS being sent, not a reply.
/// 4. The interior thought appears INSIDE the system prompt, NOT as the user turn.
/// 5. The user turn is empty so the model has no trailing user-role message to reply to.
/// 6. Pronoun rules are present (first-person self, second-person addressee).
/// </summary>
public class LeanOutreachPromptCommandTests
{
    private const string InteriorThought =
        "I'm sitting here right now — hoodie on (his gray one), legs tucked under me like I practice when nobody's watching.";

    private static ContextSnapshot BuildSnapshot(
        string name = "Ani",
        string contact = "Mark",
        string? occupation = "bookstore clerk")
    {
        var cs = new CharacterStateDoc
        {
            Name                = name,
            PrimaryContactName  = contact,
            Occupation          = occupation ?? string.Empty,
        };
        cs.CoreTraits.Add("clever");
        cs.CoreTraits.Add("sarcastic");
        cs.CoreTraits.Add("warm with people she cares about");

        return new ContextSnapshot { CharacterState = cs };
    }

    [Fact]
    public void Build_SystemPromptIsNonEmpty()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), InteriorThought));

        result.System.Should().NotBeNullOrWhiteSpace(
            "an empty system prompt defers to the Modelfile SYSTEM, which has no speech-act anchor — the exact #221 bug");
    }

    [Fact]
    public void Build_UserTurnIsEmpty()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), InteriorThought));

        result.User.Should().BeEmpty(
            "the interior thought must not be the trailing user-role turn — that's what made the model treat it as something to reply to");
    }

    [Fact]
    public void Build_SystemPromptNamesSpeakerAndAddressee()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(name: "Ani", contact: "Mark"), InteriorThought));

        result.System.Should().Contain("You are Ani",
            "speaker anchor — the model must know it is Ani composing, not an observer describing Ani");
        result.System.Should().Contain("Mark",
            "addressee anchor — the message is going to Mark");
    }

    [Fact]
    public void Build_SystemPromptNamesSpeechActAsSmsNotReply()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), InteriorThought));

        result.System.Should().MatchRegex(@"(text message|SMS|text)",
            "speech-act anchor — the call is a text being sent, not a letter, not a chat continuation");
        result.System.Should().Contain("not a reply",
            "explicit prohibition on reply-shape — the core #221 failure mode");
    }

    [Fact]
    public void Build_InteriorThoughtAppearsInSystemPromptNotUserTurn()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), InteriorThought));

        result.System.Should().Contain(InteriorThought,
            "the interior thought is context — Ani's current state — not a message to reply to");
        result.User.Should().NotContain(InteriorThought,
            "the interior thought MUST NOT appear in the user turn — that's the #221 shape");
    }

    [Fact]
    public void Build_SystemPromptCarriesPronounRules()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(contact: "Mark"), InteriorThought));

        result.System.Should().MatchRegex(@"First person.*[""']?I[""']?",
            "first-person rule — the SMS speaks AS Ani, not ABOUT Ani");
        result.System.Should().Contain("Never refer to yourself by name",
            "self-naming prohibition — the #221 output said '...Ani' inside the message");
        result.System.Should().Contain("Never refer to Mark in the third person",
            "addressee pronoun rule — the #221 output said 'he walks through that door' in a message to Mark");
    }

    [Fact]
    public void Build_EmptyInteriorThought_OmitsInteriorBlock()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), string.Empty));

        result.System.Should().NotContain("A recent thought you've been sitting with",
            "when there is no interior thought to render, the block should not appear as an empty heading");
    }

    [Fact]
    public void Build_InteriorBlockFramedAsRecent_NotAsRightNow()
    {
        // PR #222 review (Devin + Copilot 2026-12-16): the seed selector
        // can pick a thought from hours ago. Labelling it "right now"
        // presents stale content as current — invites present-tense
        // claims the seed may no longer support.
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(), InteriorThought));

        result.System.Should().Contain("A recent thought you've been sitting with",
            "the interior thought is from the seed pool (possibly hours old); label must reflect that");
        result.System.Should().NotContain("thinking in this moment",
            "do not frame potentially stale seed content as present activity");
        result.System.Should().NotContain("state right now",
            "do not frame potentially stale seed content as current state");
    }

    [Fact]
    public void Build_DoesNotInjectOccupationOrNatureGrounding()
    {
        // PR #222 review (Copilot 2026-12-16): the lean outreach prompt
        // must not inject fixed character substrate (Occupation,
        // NatureGrounding). Those are identical across every outreach
        // and recreate the K.3 substrate-cycling pattern.
        var snapshot = BuildSnapshot(occupation: "bookstore clerk");
        snapshot.CharacterState.NatureGrounding.Add("the kitchen, the couch, the quiet corner where I read");
        snapshot.CharacterState.NatureGrounding.Add("Coffee goes cold if you leave it.");

        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(snapshot, InteriorThought));

        result.System.Should().NotContain("bookstore",
            "Occupation is fixed substrate and must not appear in the lean outreach prompt");
        result.System.Should().NotContain("kitchen",
            "NatureGrounding entries are fixed substrate and must not appear in the lean outreach prompt");
        result.System.Should().NotContain("Coffee goes cold",
            "NatureGrounding entries are fixed substrate and must not appear in the lean outreach prompt");
    }

    [Fact]
    public void Build_MissingContactName_FallsBackToThem()
    {
        var cmd = new LeanOutreachPromptCommand();
        var result = cmd.Build(new LeanOutreachPromptInput(BuildSnapshot(contact: string.Empty), InteriorThought));

        result.System.Should().Contain("to them",
            "fallback addressee when PrimaryContactName is empty — matches LeanConversationPromptCommand convention");
    }
}
