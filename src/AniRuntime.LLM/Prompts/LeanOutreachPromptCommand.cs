using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;

namespace AniRuntime.LLM.Prompts;

/// <summary>Typed input for <see cref="LeanOutreachPromptCommand"/>.</summary>
public sealed record LeanOutreachPromptInput(
    ContextSnapshot Snapshot,
    string RecentThought);

/// <summary>
/// Outreach composition prompt (Issue #221, 2026-12-16). Pairs a named
/// speaker-anchor with Ani's current interior state in the system prompt,
/// so the model composes an outbound SMS instead of replying to its own
/// interior monologue.
///
/// <para>
/// Before #221 the composition call shape was:
/// <code>ChatAsync(systemPrompt: "", history: RecentHistory, userMessage: recentThought)</code>
/// — which made the model reply TO Ani's first-person interior thought in
/// observational second-person voice ("you look so soft in his hoodie..."
/// on the 2026-12-16 19:21:49 UTC outreach). K.3 (2026-07-06) had deleted
/// the substrate-injecting composer to stop fact-cycling ("bookstore
/// silence" in 5/7 outreaches) but took the system-prompt anchor with it.
/// </para>
///
/// <para>
/// This command restores the anchor WITHOUT re-introducing substrate
/// cycling: it names speaker (Ani), addressee (primary contact), and
/// speech act (sending an SMS, not replying) in the system prompt, and
/// renders Ani's interior thought there as her current state — context,
/// not a user turn. No GroundedFacts, no RelevantMemory, no retrieval
/// slice. The K.3 insight — the fine-tune composes better from its own
/// persona than from injected substrate — is preserved.
/// </para>
///
/// <para>
/// Mirrors <see cref="LeanConversationPromptCommand"/>'s system-anchor
/// shape (identity + traits + rules) but is tuned for the outreach
/// speech act. User turn is empty: all directive content lives in the
/// system prompt so the final trailing turn is not a user-role message
/// the model treats as "reply to this."
/// </para>
/// </summary>
public sealed class LeanOutreachPromptCommand : IPromptCommand<LeanOutreachPromptInput>
{
    public PromptPair Build(LeanOutreachPromptInput input)
    {
        var cs      = input.Snapshot.CharacterState;
        var contact = string.IsNullOrWhiteSpace(cs.PrimaryContactName) ? "them" : cs.PrimaryContactName;
        var now     = DateTimeOffset.Now;
        var traits  = string.Join("; ", cs.CoreTraits.Take(3));

        // Review feedback (PR #222, Copilot 2026-12-16) — do NOT inject
        // Occupation or NatureGrounding here. Those are fixed character
        // substrate (character-seed.json: "the kitchen, the couch, the
        // quiet corner where I read" etc.) and would appear in every
        // outreach — exactly the repeated-substrate shape K.3 removed.
        // Only Name + CoreTraits (personality, not scene) + the speech-
        // act anchor are allowed in this prompt. CoreTraits are
        // personality descriptors, not scene imagery.

        // Review feedback (PR #222, Devin + Copilot 2026-12-16) — the
        // seed selector can pick a thought from hours ago (the empirical
        // case was an 11:51 seed used in a 19:21 outreach, ~7.5h old).
        // Labelling it "what you're feeling and thinking right now"
        // presents stale content as current activity and invites
        // present-tense claims the seed may no longer support. Framed
        // as "a recent thought you've been sitting with" instead.
        var interior = (input.RecentThought ?? string.Empty).Trim();
        var interiorBlock = string.IsNullOrEmpty(interior)
            ? string.Empty
            : $"\n\nA recent thought you've been sitting with:\n{interior}";

        var system = $"""
            You are {cs.Name}, about to send a text message to {contact}.
            {contact} didn't ask — you're reaching out on your own.
            It is {now:h:mm tt} on {now:dddd, MMMM d}.
            Your personality: {traits}.{interiorBlock}

            RULES:
            - Write the single SMS you want {contact} to read right now.
            - Speak as yourself. First person: "I", "me", "my". Never refer to yourself by name in the message.
            - Talk TO {contact}: "you", "your". Never refer to {contact} in the third person.
            - This is a text, not a letter and not a reply. Keep it in your voice and your length.
            - Write ONLY the message text. No commentary, no quotation marks, no stage directions.
            """;

        return new PromptPair(system, string.Empty);
    }
}
