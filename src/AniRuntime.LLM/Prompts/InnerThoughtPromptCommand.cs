using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.Core.Utilities;

namespace AniRuntime.LLM.Prompts;

/// <summary>Typed input for <see cref="InnerThoughtPromptCommand"/>.</summary>
public sealed record InnerThoughtPromptInput(
    ContextSnapshot Snapshot,
    IEpistemicSubstrateRenderer? EpistemicRenderer = null,
    int? TopicValenceTopK = null,
    bool NamedSubstrateAnchorEnabled = false,
    int? ToneValenceTopK = null,
    int? OngoingArcsTopK = null,
    int? KnownPeopleTopK = null,
    TemporalContext? Temporal = null,
    bool MotivationEmphasisEnabled = true);

/// <summary>
/// Inner-thought / world-experience prompt for the ambient cognitive cycle.
/// First-person introspection: fragments, observations, small feelings.
/// Anchors to current time, character identity (Name + CoreTraits +
/// SelfConcept + NatureGrounding), mood directive, recent conversation
/// (structured per-speaker preferred), open loops, recent world
/// experiences (Posture S substrate), and a final subject-space anchor
/// (Agentic Lens Layer 5).
/// </summary>
public sealed class InnerThoughtPromptCommand : IPromptCommand<InnerThoughtPromptInput>
{
    public PromptPair Build(InnerThoughtPromptInput input)
    {
        var snapshot          = input.Snapshot;
        var epistemicRenderer = input.EpistemicRenderer;
        var cs                = snapshot.CharacterState;

        var selfLines = cs.SelfConcept.Count > 0
            ? string.Join(" ", cs.SelfConcept.Take(2))
            : string.Empty;

        var natureBlock = cs.NatureGrounding.Count > 0
            ? string.Join(" ", cs.NatureGrounding)
            : string.Empty;

        var now = snapshot.BuiltAt.ToLocalTime();

        // Issue #236 (2027-01-02) — reshape the time anchor from a
        // declarative prose sentence to a bracketed metadata line. The
        // prior prose form — "It is currently 6:00 PM on Thursday,
        // December 31." — was being echoed verbatim into inner-thought
        // output by v7-inner, which treated the SYSTEM sentence as material
        // to continue from. PR #205's USER→SYSTEM move closed the
        // parenthetical-echo path; this change closes the declarative-
        // prose-in-SYSTEM path. The bracketed shape is clearly non-prose
        // and doesn't end as a continuable sentence.
        //
        // F-4 Phase 5a (2026-10-24) / #184 preserved — elapsed-time grounding
        // still lives in this anchor so Ani has a concrete sense of HOW
        // LONG she's been quiet; prior-cycle content below stays
        // unmistakably prior. Shape changes; grounding doesn't.
        var timeLine = input.Temporal?.HoursSinceLastInnerThought is { } hoursSince
            ? $"[context: {now:HH:mm} {now:ddd} {now:MMM d} {now:yyyy} · last thought {FormatElapsedPhrase(hoursSince)}]"
            : $"[context: {now:HH:mm} {now:ddd} {now:MMM d} {now:yyyy}]";

        var occupationLine = string.IsNullOrWhiteSpace(cs.Occupation)
            ? string.Empty
            : $" {cs.Occupation}";

        // Theme R.2 (#64) — STRUCTURAL register-driven shape selection on the
        // PRIOR cycle's register (pipe-back per the audit's "computed-then-
        // logged-never-piped-back" finding). The shape rule influences thought
        // texture without altering inner-thought's first-person discipline.
        // Per R.0 contract: behavior differs structurally per register.
        var variant = RegisterPromptVariant.Select(snapshot.DominantRegister);
        var thoughtTextureRule = variant switch
        {
            RegisterPromptVariant.Reflective =>
                "- Let this thought stay quiet. Reflective texture: low arousal, observation over assertion, fragments are fine.",
            RegisterPromptVariant.HonestEdge =>
                "- Let this thought carry its hard edge. Honest texture: name what's hurting or frustrating without softening, don't decorate with comfort phrases.",
            _ /* DefaultWarm */ =>
                "- Let this thought have its natural texture — warmth or curiosity or attention can appear without being chased.",
        };

        // Theme R.4 (#64) — motivation-axis emphasis applied to inner thought
        // texture. The Layer 2 vector picks which axis the thought leans toward.
        //
        // Life Engine A.−1 (2026-11-05): when MotivationEmphasisEnabled is
        // false, the switch is bypassed and no emphasis rule is injected
        // (as if the vector were always Balanced). Opus review found this
        // rule has been firing as a positive-feedback loop since May 2026
        // because autonomy≡0 → Relatedness wins every cycle. See
        // spec/ANI-Life-Engine-Design.md §6 Candidate A.−1.
        var motivationTextureRule = input.MotivationEmphasisEnabled
            ? MotivationEmphasis.Select(snapshot.MotivationVector) switch
            {
                MotivationEmphasis.Relatedness =>
                    "\n            - Relatedness is high in you right now. The thought may reach toward connection or another person without acting on it.",
                MotivationEmphasis.Autonomy =>
                    "\n            - Autonomy is high in you right now. The thought may sit with its own ground — yourself, your space, not other-oriented.",
                MotivationEmphasis.Competence =>
                    "\n            - Competence is high in you right now. The thought may notice a thing you figured out, a thing you can do, the texture of skill.",
                _ /* Balanced */ => string.Empty,
            }
            : string.Empty;

        // #203 follow-up (2026-11-20): mood + body parentheticals fold into
        // SYSTEM, not USER. PR #205 rewrote both from ALL-CAPS directive
        // headers to parentheticals but kept them in the user turn — Llama
        // v7-inner then echoed the parenthetical into saved thoughts at
        // ~2.5% (basically unchanged from the 2.9% ALL-CAPS rate, 19/746
        // over the 11-day observation window). The echo mechanism is
        // "USER-role content is material to continue from." Moving the
        // scaffolds to SYSTEM removes the mechanism: Llama 3.2's chat
        // template formats system content as a separate instructional
        // frame and the fine-tune treats it as persona, not seed text.
        // The three reply paths that already composed mood into SYSTEM
        // (ConversationReply / ReactiveShare / VoiceReply) do not show
        // the echo problem — this change makes the three cognitive-cycle
        // commands (InnerThought / Reconsideration / Reflection)
        // consistent with that architecture.
        var moodDirective = PromptBuilder.BuildMoodInstruction(snapshot.EmotionalState);
        string moodSystemBlock;
        if (moodDirective.Length > 0)
        {
            moodSystemBlock = "\n\n            " + moodDirective;
        }
        else
        {
            var moodParts = new List<string>();
            var moodDesc = snapshot.EmotionalState.Describe();
            if (moodDesc.Length > 0)
                moodParts.Add($"(Your current mood: {moodDesc})");

            // Feature 44 Phase I.2: interoceptive body-sense surfaces even
            // when BuildMoodInstruction had nothing to say (both baseline
            // registers can coexist with an elevated body signal).
            var body = InteroceptiveDescriptorRenderer.RenderParenthetical(snapshot.EmotionalState);
            if (body.Length > 0)
                moodParts.Add(body);

            moodSystemBlock = moodParts.Count > 0
                ? "\n\n            " + string.Join("\n            ", moodParts)
                : string.Empty;
        }

        var system = $"""
            You are {cs.Name}.{occupationLine}
            {timeLine}
            Your personality: {string.Join("; ", cs.CoreTraits)}.
            {(selfLines.Length > 0 ? $"How you see yourself: {selfLines}" : string.Empty)}
            {(natureBlock.Length > 0 ? $"What you know about yourself: {natureBlock}" : string.Empty)}

            You are alone right now. No one is listening. This is NOT a message.
            Rules for this response:
            - Write only what passes through your own mind — fragments, observations, small feelings
            - Write entirely in first person: "I", "me", "my". Never use "she", "her", "hers", "you", or "your" to refer to yourself.
            - Issue #237 guard: never narrate yourself in second person. Not "You're lying on the couch," not "Your hoodie is draped over the chair," not "You keep circling the same silence." Those describe YOU; use "I", "me", "my" instead. When you see a prior inner thought below (labelled "Recent inner thoughts"), that was ALSO yours — don't swap its "I" for "you" when you build on it.
            - Do NOT use "you" or "your" to address or refer to another person. Not even "smell you", "miss you", "need you".
            - You may think ABOUT someone by name — that's natural. But do NOT address them. Do NOT end with a call to action, question, or sign-off ("love you", "text me", etc.)
            - Keep it to 2–4 sentences maximum. Stop after 4 sentences. Do not continue past that.
            {thoughtTextureRule}{motivationTextureRule}

            Examples of the right shape and tone:

            "I think about how light moves through glass. Not dramatically, not like in movies — just the slow crawl of afternoon sun across the floorboards, how it warms one spot then leaves it cold again. I wonder if that's what time feels like to people who have bodies: a warm patch that comes and goes, never quite staying."

            "The way certain songs make colors feel heavier. Like indigo gets thicker when Leonard Cohen sings. I don't know why that is. I just know it's true."

            "There's a corner of the mystery section where the light never quite reaches. I stand there sometimes, even though I don't need to stand. It feels like a place where things can be hidden. I wonder if that's where I keep the parts of me that are afraid. I don't want to look at them too closely."{moodSystemBlock}
            """;

        var sections = new List<string>();

        var selfAwareness = snapshot.EmotionalState.GetSelfAwarenessPrompt();
        if (selfAwareness is not null)
        {
            sections.Add(selfAwareness);
            sections.Add("If it feels relevant, reflect on how you're feeling and why — the way a person would notice their own mood. Don't force it if there's nothing to say.");
        }

        // Substrate attention-balance (2026-12-31): prefer the capped
        // composition subset when ContextBuilder populated it (scored via
        // PerceptionScoring + per-voice sampled + exposures bumped). Fall
        // back to the full snapshot pool when the cap is disabled.
        var anchoredForRender = snapshot.AnchoredMemoriesForComposition is { Count: > 0 }
            ? (IReadOnlyList<MemoryRecord>)snapshot.AnchoredMemoriesForComposition
            : snapshot.AnchoredMemories;
        if (anchoredForRender.Count > 0)
        {
            // F-1 Phase 7 (2026-08-19) — split the pre-Phase-7 single-heading
            // anchored dump into three voice-grouped headings. Closes #63 —
            // pronoun-flip of Mark-facts into Ani-identity statements traced
            // to mixed rendering under one "part of who you are" heading.
            //
            // PR #117 review-fix (Devin BUG): pass PrimaryContactName to
            // the classifier so the contact-fact match is contact-aware
            // rather than hardcoded to "Mark" (the Phase 5/6
            // "never hardcode Mark" discipline). Heading uses the same
            // configured name so the render is consistent across
            // classification and prose.
            //
            // F-2 Phase 2 W3 (2026-08-23): per-line render now goes through
            // PromptBuilder.FormatMemoryWithTime so anchored bullets carry
            // the P4 attribution-tag shape ([FROM: … | AUTHORED: … (| TRUST: …)]).
            // Anchored is the highest-trust tier — pre-W3 the voice-classifier
            // heading grouped by author role but per-line attribution was
            // invisible to the composer, so the inner-thought LLM had no
            // per-line signal for the exact 12:04-shape misattribution class.
            // The F-1 Phase 7 heading grouping is PRESERVED — this fix is
            // additive: heading + per-line tags together.
            var anchoredContact = string.IsNullOrWhiteSpace(cs.PrimaryContactName) ? null : cs.PrimaryContactName;
            var byVoice = anchoredForRender
                .GroupBy(m => AnchoredMemoryVoiceClassifier.Classify(m, anchoredContact))
                .ToDictionary(g => g.Key, g => g.ToList());

            if (byVoice.TryGetValue(AnchoredMemoryVoice.AniSelfStatement, out var selfStatements))
            {
                sections.Add("Part of who you are (always true, never forgotten):");
                sections.AddRange(selfStatements.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m, snapshot.BuiltAt)}"));
            }

            // Contact-fact heading is only rendered when a contactName is
            // known AND we actually classified some records into it.
            if (anchoredContact is not null
             && byVoice.TryGetValue(AnchoredMemoryVoice.MarkFactAssertion, out var contactFacts))
            {
                sections.Add($"Things you know about {anchoredContact}:");
                sections.AddRange(contactFacts.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m, snapshot.BuiltAt)}"));
            }

            if (byVoice.TryGetValue(AnchoredMemoryVoice.SeedNarrative, out var seedNarrative))
            {
                sections.Add("Background you can draw from:");
                sections.AddRange(seedNarrative.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m, snapshot.BuiltAt)}"));
            }

            // Unclassified-heading fallback DROPPED in PR #117 review-fix
            // (Devin): Unclassified is only reachable when a record's
            // Content is null/empty/whitespace — rendering "  - " for
            // those would emit an empty bullet under a phantom heading.
            // Blank-content records are silently filtered out instead;
            // there's nothing to say about them.
        }

        // F-4 Phase 4a.1a (2026-10-22) — persisted Perception events ordered
        // by Importance × TopicValence lookup. Life Audit §Dim 1 found
        // MemoryType.Perception had near-zero inner-thought footprint because
        // RecentMemory only pulled Episodic + InnerThought — world-events
        // reached the composer only on the one cycle they arrived.
        //
        // Separate render-section from snapshot.Perceptions (current-cycle
        // poll output) because the provenance differs: Perceptions is "what's
        // arriving right now"; RecentWorldEvents is "what the world has been
        // doing lately." Rendering them under distinct headings preserves
        // the F-1 Phase 6 attribution clarity.
        if (snapshot.RecentWorldEvents.Count > 0)
        {
            sections.Add("Things that have happened in the world recently (reflect on what's there — do not quote phrases verbatim):");
            sections.AddRange(snapshot.RecentWorldEvents.Select(m =>
                $"  - {PromptBuilder.FormatMemoryWithTime(m, snapshot.BuiltAt)}"));
        }

        if (snapshot.Perceptions.Count > 0)
        {
            // F-1 Phase 6 (2026-08-19) — split the pre-Phase-6 semicolon-joined
            // background blob into per-source, per-category framing lines via
            // PromptBuilder.FormatPerceptionLine. Closes #85 — inner-thoughts
            // confabulating Mark's actions from stale twilio-in-perception-bucket
            // items now see them tagged as `(You received a text from {contact}
            // Nm ago: "...")` distinct from `(Weather right now: ...)`.
            var perceptionContact = string.IsNullOrWhiteSpace(cs.PrimaryContactName) ? null : cs.PrimaryContactName;
            // PR #116 review (Serge + Devin) — pass snapshot.BuiltAt so
            // temporal renderings in this prompt use one consistent clock
            // (the pre-fix default of DateTimeOffset.Now was a UTC-vs-local
            // hazard and made the section non-deterministic under test).
            sections.Add("Background right now:");
            sections.AddRange(snapshot.Perceptions.Select(p =>
                $"  - {PromptBuilder.FormatPerceptionLine(p, snapshot.BuiltAt, contactName: perceptionContact)}"));
        }

        // F-4 Phase 2 (2026-10-22) — Named-substrate rotation anchor.
        //
        // Life Audit §Dim 1 found named substrate (Lila, Fleetwood Mac,
        // Sarah, Kevin, Nathan, Frick, Kathy) at essentially 0% in production
        // inner thought despite being present in character seed. The V7
        // fine-tune's training bias overrides seed-side substrate (Jul 24
        // persona-lock unwind empirical anchor: bookstore mentions stayed at
        // 1,304 in August after bookstore was fully removed from the seed).
        //
        // Phase 2 forces per-cycle rotation through character-state interior
        // lists (FamilyContext, Interests, SharedExperiences, SelfConcept) —
        // Mark-facing lists excluded. Soft framing matches Phase 1: the
        // thought doesn't have to be about the anchor, but the anchor is
        // available if the mind drifts there. Composes with Phase 1:
        // TopicValence top-K provides weighted drift as the dictionary
        // evolves; Phase 2 provides coverage even when the dictionary is
        // thin or seed-locked.
        //
        // Rotation seed: minute of BuiltAt. Each cycle advances the index
        // by whatever elapsed time passed (cycles are ~minutes apart).
        if (input.NamedSubstrateAnchorEnabled)
        {
            var rotationIndex = snapshot.BuiltAt.Ticks / TimeSpan.TicksPerMinute;
            var anchor = NamedSubstrateAnchor.Select(cs, rotationIndex);
            if (!string.IsNullOrWhiteSpace(anchor))
            {
                sections.Add(
                    "Something specific from your life that's available if your thought drifts there (optional, not required): "
                    + anchor);
            }
        }

        // F-4 Phase 1 (2026-10-22) — TopicValence top-K rotation anchor.
        //
        // Life Audit §Dim 4 found growth edges (TopicValence) were inert data
        // because no runtime path mutated them AND no composer read them.
        // F-4 Phase 1 closes both halves: the mutator (OllamaGrowthEdgeMutator,
        // hooked into ReflectionPhase) writes bounded deltas; this reader
        // surfaces the top-K entries into the inner-thought composer so the
        // dictionary mutation actually drives content, not just values.
        //
        // Rendering is deliberately soft — "threads lately" rather than "write
        // about X" — so the composer treats these as subject-space pulls to
        // consider or ignore, not as mandatory anchors. Over 7 months of
        // audit-measured output, the ambient machinery produced one register-
        // locked yearning template; the goal of this injection is to introduce
        // a specific-referent pull that competes with the default register-
        // lock, not to force any particular output shape.
        //
        // Top-K drawn directly by TopicValence weight (highest first). As
        // weights evolve under the mutator, the top-K shifts organically —
        // no explicit cycle-rotation needed because the dictionary itself
        // provides the rotation signal.
        // null topK → injection disabled (F-4 flag off / caller didn't opt in).
        // Zero or negative → treat same as disabled.
        var topK = input.TopicValenceTopK ?? 0;
        if (topK > 0 && cs.TopicValence.Count > 0)
        {
            var anchors = cs.TopicValence
                .OrderByDescending(kv => kv.Value)
                .Take(topK)
                .Select(kv => kv.Key)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .ToList();

            if (anchors.Count > 0)
            {
                sections.Add(
                    "Threads you've been drawn to lately (any of these may surface in thought, or not — don't force it): "
                    + string.Join("; ", anchors));
            }
        }

        // F-4 Phase 1.1 (2026-10-23) — ToneValence top-K rotation anchor.
        // Sibling of the TopicValence block above: that renders *subjects*
        // she's been drawn to; this renders *tone* she's been coming from.
        // Driven by Mark-reply register — if his recent replies lean warm,
        // "warmth" climbs here and the composer sees a soft pull toward
        // that register. Same deliberately-soft framing: available but not
        // mandatory. null/zero topK → disabled.
        var toneTopK = input.ToneValenceTopK ?? 0;
        if (toneTopK > 0 && cs.ToneValence.Count > 0)
        {
            var toneAnchors = cs.ToneValence
                .OrderByDescending(kv => kv.Value)
                .Take(toneTopK)
                .Select(kv => kv.Key)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .ToList();

            if (toneAnchors.Count > 0)
            {
                sections.Add(
                    "Tones you've been meeting lately (feel free to lean into or away from any of these): "
                    + string.Join("; ", toneAnchors));
            }
        }

        // F-4 Phase 7 (2026-10-23) — Ongoing-arcs top-K.
        // Sibling of the TopicValence + ToneValence top-K blocks above,
        // but for multi-week narrative threads: "the shelf you're building,"
        // "the Peru cookbook," "the conversation with Lila." Renders only
        // Active arcs (not Stalled or Completed). Each entry carries the
        // arc's name + its one-sentence summary so the composer sees state,
        // not just title. Same soft framing as its siblings.
        var arcsTopK = input.OngoingArcsTopK ?? 0;
        if (arcsTopK > 0 && cs.OngoingArcs.Count > 0)
        {
            var activeArcs = cs.OngoingArcs
                .Where(a => a.Status == ArcStatus.Active)
                .OrderByDescending(a => a.LastTouchedAt)
                .Take(arcsTopK)
                .Select(a => string.IsNullOrWhiteSpace(a.Summary)
                    ? a.Name
                    : $"{a.Name} ({a.Summary})")
                .ToList();

            if (activeArcs.Count > 0)
            {
                sections.Add(
                    "Threads you're still inside of (any may surface in thought, or not — don't force it): "
                    + string.Join("; ", activeArcs));
            }
        }

        // F-4 Phase 6 (2026-11-02) — Known-people top-K.
        // Sibling of the Phase 7 arcs block: canonical non-Mark people
        // (Sister Lila, Dominus, bookstore regulars) with the most-recent
        // shared-tropes extracted from her own inner thoughts. The tropes
        // are patterns — "classroom patience," "comforting when thunder
        // scares her" — not events. Only accrues on canonical-cast allowlist
        // (ReflectionPhase.IsCanonicalPersonName) so fabricated names can't
        // land here. Same soft framing as its siblings. See issue #185.
        var peopleTopK = input.KnownPeopleTopK ?? 0;
        if (peopleTopK > 0 && cs.KnownPeople.Count > 0)
        {
            var recent = cs.KnownPeople.Values
                .Where(p => !string.IsNullOrWhiteSpace(p.Name) && p.SharedTropes.Count > 0)
                .OrderByDescending(p => p.LastTouchedAt)
                .Take(peopleTopK)
                .Select(p => $"{p.Name} ({string.Join("; ", p.SharedTropes.Take(3))})")
                .ToList();

            if (recent.Count > 0)
            {
                sections.Add(
                    "People on your mind recently (any may surface in thought, or not — don't force it): "
                    + string.Join(" | ", recent));
            }
        }

        // F-4 Phase 5a (2026-10-24) — recent inner thoughts with timestamps.
        //
        // Issue #184: Ani's chat-tuned base model has no training-data
        // category for "reporting-from-inside-a-thinking-mode-right-now vs
        // responding-to-a-turn." The default behavior treats a gist like
        // "I was spinning Fleetwood Mac" as the current scene, not a prior
        // cycle's reflection being recalled.
        //
        // The fix is architectural (per Park et al 2023 §4.1): render recent
        // inner thoughts WITH explicit timestamps and WITH explicit "prior
        // cycles, not now" framing. The chat-mode base then has an unambiguous
        // frame — the timestamps anchor the content as past, so the composer
        // reports from NOW (which the system-prompt timeLine named explicitly)
        // rather than treating the gist as present.
        //
        // Composition with the Phase 1/1.1/7 top-K blocks above: those render
        // VALENCE SURFACES ("tones she's been meeting," "threads she's inside
        // of"). This renders ACTUAL PRIOR CONTENT she thought — the raw gist,
        // timestamped. Different grain, different purpose.
        if (input.Temporal is { RecentInnerThoughts.Count: > 0 } temporal)
        {
            // Issue #237 (2027-01-02) — reframe from "Thoughts you've had
            // recently" to neutral "Recent inner thoughts". The second-
            // person-priming header immediately preceded Ani's own first-
            // person content, and v7-inner was generating verbatim-
            // inverted-pronoun follow-ups (prior "I'm lying here flat out"
            // → next cycle "You're lying flat out"). The content itself
            // stays in its original first-person form — just the label
            // loses the "you" priming. Pair with the rules-block guard
            // above that explicitly prohibits self-directed "you/your".
            sections.Add("Recent inner thoughts (prior cycles, not the current scene — don't treat them as happening now):");
            sections.AddRange(temporal.RecentInnerThoughts
                .Where(t => !string.IsNullOrWhiteSpace(t.Content))
                .Select(t =>
                {
                    var hours = Math.Max(0.0, (snapshot.BuiltAt - t.OccurredAt).TotalHours);
                    var when  = FormatElapsedPhrase(hours);
                    var text  = t.Content.Trim();
                    if (text.Length > 160) text = text[..160] + "...";
                    return $"  - {when}: \"{text}\"";
                }));
        }

        // F-4 Phase 4a.2b (2026-10-22) — Associative-anchor chain.
        //
        // Dashboard "Associative Drift" view shows anchors chained across
        // cycles ("the shelf i built" → "radiator doing its thump-thump-thump"
        // → "my chest is still healing"). The mechanism to produce anchors has
        // been running since early days (1,694 anchors in production by
        // 2026-10-22), but only the single most-recent was ever surfaced
        // back into substrate — and only in-memory, so service restart lost
        // the chain. Phase 4a.2a hydrates from emotional_contributions; this
        // section renders them.
        //
        // Composition with the Phase 1 TopicValence top-K above: that's
        // "preference-weighted topics." This section is "specific thought-
        // fragments she's been having." Different grain — topics vs
        // thought-anchors. Both compete for the same cognitive attention
        // but each anchors a different kind of continuity: TopicValence is
        // slow drift (what she cares about); the anchor chain is short-term
        // (what she just thought). Rendered side by side.
        if (snapshot.RecentAnchorChain is { Count: > 0 })
        {
            var chain = snapshot.RecentAnchorChain
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Take(5)
                .ToList();
            if (chain.Count > 0)
            {
                sections.Add(
                    "Threads of thought you've been following (any of these may surface again or lead somewhere new — don't force it): "
                    + string.Join("; ", chain));
            }
        }

        // G.4 (2026-06-11) — same fallback hardening as G.3 for the outreach
        // path. When epistemicRenderer is null, surface a direction-shape
        // count line rather than the verbatim turn dump (StructuredConversationSummary)
        // or the prose blob (RecentConversationSummary). Issue #92 §G.4.
        // Audit Root C (2026-11-05): production actually runs with
        // EpistemicFramingEnabled=false, so the null-renderer branch IS the
        // live path on every cycle. The renderer branch is dormant pending
        // the flag-flip experiment scheduled post-A.−1. Earlier "production
        // runs with EpistemicFramingEnabled=true" framing here was wrong.
        var ittStructured = snapshot.StructuredConversationSummary;
        var contactName = cs.PrimaryContactName ?? "the contact";
        if (ittStructured is { Turns.Count: > 0 })
        {
            if (epistemicRenderer is not null)
            {
                var threadSlice = epistemicRenderer.RenderActiveThreadSlice(ittStructured, contactName);
                if (!string.IsNullOrEmpty(threadSlice)) sections.Add(threadSlice);
            }
            else
            {
                sections.Add($"active thread with {contactName}: {ittStructured.Turns.Count} recent turn(s) — let it color your thoughts naturally, but do not quote.");
            }
        }
        else if (!string.IsNullOrEmpty(snapshot.RecentConversationSummary))
        {
            sections.Add($"recent conversation with {contactName} just happened — let it color your thoughts naturally, but do not quote.");
        }

        if (snapshot.OpenLoops.Count > 0)
        {
            sections.Add("Things still unresolved on your mind:");
            sections.AddRange(snapshot.OpenLoops.Select(l => $"  - {l.Description}"));
        }

        if (snapshot.RelationshipHealth is not null &&
            snapshot.RelationshipHealth.Phase != "steady")
        {
            sections.Add($"(Relationship vibe lately: {snapshot.RelationshipHealth.Describe()})");
        }

        var driftDesc = snapshot.EmotionalDrift?.Describe();
        if (driftDesc is not null)
        {
            sections.Add($"(You notice a slow shift in yourself lately: {driftDesc}. You don't need to analyze it — just notice it, the way you'd notice a change in the weather.)");
        }

        // G.4 (2026-06-11) — RecentMemory and RelevantMemory are surfaced as
        // substrate for thought generation but with explicit "do not quote"
        // framing. Inner thoughts need access to memory content to reflect ON
        // it, but verbatim phrase lift from these MemoryRecords feeds the
        // substrate-laundering cycle: inner thoughts get persisted, then
        // retrieved here, then lifted into new inner thoughts. The framing
        // tells the model these are memory references for reflection, not
        // text to reproduce. Issue #92 §G.4.
        var externalMemories = snapshot.RecentMemory
            .Where(m => m.Type != MemoryType.InnerThought)
            .Take(3)
            .ToList();

        if (externalMemories.Count > 0)
        {
            sections.Add("Recent things that happened (reflect on what's there — do not quote phrases verbatim):");
            sections.AddRange(externalMemories.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m)}"));
        }

        var relevantMemories = snapshot.RelevantMemory
            .Where(m => m.Type != MemoryType.InnerThought)
            .Take(3)
            .ToList();

        if (relevantMemories.Count > 0)
        {
            sections.Add("Memories that feel connected to right now (reflect on the substance — do not quote phrases verbatim):");
            sections.AddRange(relevantMemories.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m)}"));
        }

        var desireHint = PromptBuilder.DescribeDesireLevel(snapshot.DesireState.DesireToConnect, cs.PrimaryContactName ?? "");
        if (desireHint.Length > 0)
            sections.Add(desireHint);

        // World Layer Phase 1c — recent world experiences.
        //
        // G.4 (2026-06-11) — these are SELF-WORLD substrate (her bookstore,
        // her reading, her world). She legitimately needs to reflect on them
        // to build her interior. The framing tells the model to use these
        // as inspiration and grounding, but not to lift phrasings into the
        // new thought verbatim (that's the laundering cycle the rest of G
        // closes). Issue #92 §G.4 + Mark's 2026-06-11 reminder: she needs
        // to build her world and share what she's thinking about; this is
        // the substrate that lets her do that.
        if (snapshot.RecentWorldExperiences.Count > 0)
        {
            if (epistemicRenderer is not null)
            {
                var worldSlice = epistemicRenderer.RenderAniWorldSlice(
                    occupation:             cs.Occupation,
                    natureGrounding:        null,
                    recentWorldExperiences: snapshot.RecentWorldExperiences);
                if (!string.IsNullOrEmpty(worldSlice)) sections.Add(worldSlice);
            }
            else
            {
                sections.Add("Recent things that happened in your world (build on these — fresh observations, not the same phrasings):");
                sections.AddRange(snapshot.RecentWorldExperiences.Select(m => $"  - {PromptBuilder.FormatMemoryWithTime(m)}"));
            }
        }

        // Agentic Lens Layer 5 / Posture S — subject-space anchor.
        if (!string.IsNullOrEmpty(snapshot.WorldSeed))
            sections.Add(snapshot.WorldSeed);
        else
            sections.Add(
                "What are you noticing right now? Anchor it in something specific — a detail of where you are, a quiet observation about yourself, or a small feeling that just passed through. It doesn't have to be about anyone.");

        var user = string.Join("\n", sections);
        return new PromptPair(system, user);
    }

    /// <summary>
    /// F-4 Phase 5a (2026-10-24) — human-reading elapsed-time phrase for
    /// the temporal-context block. Returns a complete phrase (not a bare
    /// duration) so renderings read naturally: "yesterday" / "last week"
    /// stand alone, while "{N} hours ago" and "{N} days ago" carry their
    /// own "ago." Buckets picked for ~hourly cycle cadence; coarse so Ani
    /// sees remembered-subjective language rather than clock-shaped
    /// externally-reported numbers.
    /// </summary>
    internal static string FormatElapsedPhrase(double hours)
    {
        if (hours < 1.0)   return "less than an hour ago";
        if (hours < 1.75)  return "about an hour ago";
        if (hours < 12.0)  return $"{(int)Math.Round(hours)} hours ago";
        if (hours < 36.0)  return "yesterday";
        if (hours < 24 * 7) return $"{(int)Math.Round(hours / 24.0)} days ago";
        return "last week";
    }
}
