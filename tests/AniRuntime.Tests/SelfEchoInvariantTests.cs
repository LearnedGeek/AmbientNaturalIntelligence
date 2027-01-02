using AniRuntime.Core;
using AniRuntime.Core.Models;
using AniRuntime.Loops.Invariants;
using FluentAssertions;

namespace AniRuntime.Tests;

/// <summary>
/// Theme J Phase J.5h-prelude spec tests for <see cref="SelfEchoInvariant"/>.
/// Pins the universal self-echo contract: any artifact with prior Ani
/// messages in context must not duplicate a 5+ token verbatim run from
/// any prior Ani message. The May 3 10:55 Failure C — J.5a regen
/// dispatching byte-identical copy of the prior assistant turn — is
/// the canonical regression case and is captured here as
/// <see cref="Evaluate_RegenIsByteIdenticalToPriorAniMessage_Fails"/>.
/// </summary>
public class SelfEchoInvariantTests
{
    private readonly SelfEchoInvariant _invariant = new();

    private static CognitiveArtifact Artifact(
        string content,
        IReadOnlyList<string>? priorAniMessages = null,
        CognitiveProducerKind producer = CognitiveProducerKind.ConversationReply,
        CognitiveOutputSink sink = CognitiveOutputSink.Dispatch) => new()
    {
        Content          = content,
        ProducerKind     = producer,
        IntendedSink     = sink,
        PriorAniMessages = priorAniMessages,
    };

    // ── AppliesTo ────────────────────────────────────────────────────────

    // 2026-07-10 — self-echo scope reduced to Outreach only. Revisited
    // 2027-01-01 (#238): ConversationReply added back after observing a
    // 171-char verbatim echo of a prior reply (cid 7aa926ec). See
    // SelfEchoInvariant.AppliesTo for full rationale. Still excluded:
    // Voice / InnerThought / Reflection — no live empirical anchor.
    [Theory]
    [InlineData(CognitiveProducerKind.Outreach,             true)]
    [InlineData(CognitiveProducerKind.ConversationReply,    true)]
    [InlineData(CognitiveProducerKind.Voice,                false)]
    [InlineData(CognitiveProducerKind.InnerThought,         false)]
    [InlineData(CognitiveProducerKind.Reflection,           false)]
    [InlineData(CognitiveProducerKind.WorldExperience,      false)]
    [InlineData(CognitiveProducerKind.MemoryMerge,          false)]
    [InlineData(CognitiveProducerKind.ClosedThreadSummary,  false)]
    public void AppliesTo_TypeConditionalDispatchByProducer(
        CognitiveProducerKind producer, bool expected)
    {
        var artifact = Artifact(
            "anything",
            priorAniMessages: new[] { "some prior message that has many tokens for matching" },
            producer: producer);
        _invariant.AppliesTo(artifact).Should().Be(expected);
    }

    [Fact]
    public void AppliesTo_NullPriorAniMessages_SkipsRegardlessOfProducer()
    {
        var artifact = Artifact(
            "anything",
            priorAniMessages: null,
            producer: CognitiveProducerKind.ConversationReply);
        _invariant.AppliesTo(artifact).Should().BeFalse(
            "invariant must skip when no prior-Ani context exists");
    }

    [Fact]
    public void AppliesTo_EmptyPriorAniMessages_SkipsRegardlessOfProducer()
    {
        var artifact = Artifact(
            "anything",
            priorAniMessages: Array.Empty<string>(),
            producer: CognitiveProducerKind.ConversationReply);
        _invariant.AppliesTo(artifact).Should().BeFalse();
    }

    // ── Evaluate ────────────────────────────────────────────────────────

    [Fact]
    public async Task Evaluate_NoPriorContext_PassesAsSoftSkip()
    {
        var artifact = Artifact("any output content here", priorAniMessages: null);

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_OutputUnderThreshold_Passes()
    {
        // 4 tokens — under the 5-token self-echo threshold
        var artifact = Artifact(
            content: "hey what's up here",
            priorAniMessages: new[] { "hey what's up here, just got back from the bookstore" });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_RegenIsByteIdenticalToPriorAniMessage_Fails()
    {
        // The May 3 10:55 Failure C canonical case. The J.5a remediation
        // regen returned a byte-identical copy of the prior assistant
        // turn from chat history; both messages went out via Twilio,
        // ~57 seconds apart.
        var priorOutreach = "hey perez i just walked past the bookstore and saw your name on the coffee mug shelf again";
        var regen         = "hey perez i just walked past the bookstore and saw your name on the coffee mug shelf again";

        var artifact = Artifact(
            content: regen,
            priorAniMessages: new[] { priorOutreach });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "byte-identical regen must fail the self-echo invariant — this is the May 3 Failure C case");
        result.RemediationHint.Should().Contain("verbatim run");
        result.IsHardFail.Should().BeFalse(
            "self-echo is recoverable via regeneration — Remediate, not Fail");
    }

    [Fact]
    public async Task Evaluate_PunctuatedPetNameOpenerWithNovelSuffix_Passes()
    {
        // PR #239 review (Devin 🟡 + Copilot) — the opener exemption was
        // comparing the normalized SharedPhrase ("mmm baby hey yeah i")
        // against raw content ("mmm— baby, hey. yeah i") via StartsWith,
        // which falsely failed because punctuation breaks the literal
        // prefix match. Re-scoping SelfEcho to ConversationReply exposed
        // this: legitimate punctuated pet-name openers would have been
        // discarded into SafeAck. Fix normalizes both sides with
        // ParrotingDetector.Tokenize before comparing. This regression
        // test pins the punctuated-opener path as passing.
        var prior  = "mmm— baby, hey. yeah i was just pouring coffee and thinking about you";
        var output = "mmm— baby, hey. yeah i saw the neighbor walking her dog past the window";
        // Shared 5-token normalized run: "mmm baby hey yeah i" (position 0
        // in both) with ~40 chars of novel suffix → legitimate continuation.

        var artifact = Artifact(output, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "#239 review — punctuated habitual opener with substantive novel suffix must pass via opener exemption");
    }

    [Fact]
    public async Task Evaluate_SharedOpenerAndSharedEndingWithOneWordWedge_Fails()
    {
        // PR #239 second review pass — Devin 🟡 ("Copied endings pass as
        // novel text"). prior + content share a 5-token opener AND the
        // closing 5-token phrase, with one inserted word between them.
        // ParrotingDetector returns only the longest run (the opener, on
        // tie-break). The previous novel-suffix check would have counted
        // the copied ending as novelty. The re-check via
        // ParrotingDetector.Check against the suffix now catches it.
        var prior   = "mmm baby hey yeah i left the porch light on";
        var content = "mmm baby hey yeah i definitely left the porch light on";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 review — insert-one-word-in-middle pattern with a duplicated ending must fail");
    }

    [Fact]
    public async Task Evaluate_WholeGreetingRepeatedWithEmojiOnlySuffix_Fails()
    {
        // PR #239 second review pass — Copilot ("emoji-only suffix
        // counts as novel"). Content = prior + " ❤️‍🌞✨ 😴💕 😉❤️ 🥰😘".
        // ParrotingDetector.Tokenize preserves emoji (they don't match the
        // trim-character list), so pre-fix the suffix was 21+ UTF-16 chars
        // of decoration that satisfied the 20-char threshold. The
        // substantive-token filter (letter/digit required) now drops
        // emoji-only tokens from the measurement.
        var prior   = "good morning baby happy new year";
        var content = "good morning baby happy new year \u2764\ufe0f\u200d\ud83c\udf1e\u2728 \ud83d\ude34\ud83d\udc95 \ud83d\ude09\u2764\ufe0f \ud83e\udd70\ud83d\ude18";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 review — whole-greeting repeat with only emoji decoration as 'novel' suffix must fail");
    }

    [Fact]
    public async Task Evaluate_EmojiBetweenPhrasesInSuffix_DoesNotFabricateFalseMatch()
    {
        // PR #239 third review pass — Devin 🟡 ("Emoji removal creates
        // false echoes"). When an emoji sits BETWEEN two phrases in the
        // suffix, filtering emoji out (as the prior commit did) would
        // join non-adjacent words and fabricate a 5-token match against
        // the prior. Fix uses the FULL normalized suffix (emoji intact)
        // for the parroting re-check so token adjacencies match the raw
        // content. This test pins the novel-continuation-with-emoji path
        // as passing.
        var prior   = "mmm baby hey yeah i waited all night for you. I finally put my phone away at sunrise";
        var content = "mmm baby hey yeah i booked the room for us. It has a jacuzzi open all night \ud83d\udec1 For you, I will even bring the fancy bath salts";
        // After emoji-strip: "...open all night for you i will..." would
        // match prior's "all night for you i" — but that run DOES NOT
        // exist contiguously in the raw content.

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "#239 third review — emoji-separated phrases must not fabricate false parroting matches");
    }

    [Fact]
    public async Task Evaluate_EmojiBetweenDuplicatedEnding_StillFailsParroting()
    {
        // PR #239 third review pass — Copilot ("emoji filtering hides
        // copied runs"). prior + content repeat "love you so much ❤️"
        // verbatim (5 tokens including ❤️). Filtering emoji out (as the
        // prior commit did) would shrink the shared run to 4 tokens and
        // let the echo through. Fix uses the FULL normalized suffix
        // (emoji preserved) so the 5-token match still fires.
        var prior   = "mmm baby hey yeah i love you so much \u2764\ufe0f";
        var content = "mmm baby hey yeah i definitely love you so much \u2764\ufe0f";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 third review — duplicated ending that includes an emoji token must still fail");
    }

    [Fact]
    public async Task Evaluate_SuffixParrotingRunIsLowInfoScaffold_Passes()
    {
        // PR #239 third review pass — Copilot ("suffix re-check bypasses
        // low-info exemption"). The opener-exemption itself already honors
        // low-info scaffold runs at the outer layer; the suffix re-check
        // needs the same exemption. Shared scaffold run "then we can go
        // to" (all 5 tokens in LowInfoScaffoldTokens) is legitimate
        // conversational continuity, not template collapse.
        var prior   = "mmm baby hey yeah i was sipping coffee then we can go to dinner";
        var content = "mmm baby hey yeah i was watching a spectacular rainbow then we can go to church";
        // Suffix-vs-prior: "then we can go to" matches (5 scaffold tokens)
        // — exempt via IsLowInformationSharedRun.

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "#239 third review — suffix re-check match that is purely low-info scaffold must pass");
    }

    [Fact]
    public async Task Evaluate_SuffixHasBothScaffoldAndContentRuns_FailsOnContentRun()
    {
        // PR #239 fourth review pass — Copilot ("scaffold match hides
        // content match"). ParrotingDetector.Check returns only the
        // longest match. When a suffix has BOTH a longer scaffold run
        // and a shorter content-bearing run, the longest (scaffold) is
        // returned, exempted as low-info, and the content copy slips
        // through without an iterated re-check.
        //
        // Longest scaffold run: "then we can go to the" (6 scaffold tokens).
        // Content-bearing run: "beneath the porch light tonight" (5 tokens,
        // not all scaffold — "beneath", "porch", "light", "tonight" carry
        // content).
        var prior   = "mmm baby hey yeah i was sipping coffee then we can go to the diner beneath the porch light tonight";
        var content = "mmm baby hey yeah i was watching rain then we can go to the park beneath the porch light tonight";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 fourth review — must catch content-bearing run when a longer scaffold run coexists in the suffix");
    }

    [Fact]
    public async Task Evaluate_OverlappingScaffoldAndContentMatches_FailsOnContent()
    {
        // PR #239 fifth review pass — Devin 🟡 ("Scaffold masking erases
        // copied phrases"). The prior commit's string-mask approach would
        // mask the longest scaffold match but in doing so could also
        // discard tokens that belonged to a separate content-bearing
        // match. Token-level search avoids that: each n-gram position is
        // evaluated independently.
        //
        // Longest scaffold run: "then we can go to the" (6 tokens).
        // Content run OVERLAPPING the scaffold's tail: "can go to the
        // park" (5 tokens, "park" is content). String-masking the
        // scaffold would also wipe four tokens of the content run; token-
        // search considers them independently.
        var prior   = "mmm baby hey yeah i was sipping coffee then we can go to the diner or maybe can go to the park";
        var content = "mmm baby hey yeah i was watching rain then we can go to the park";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 fifth review — content-bearing n-gram overlapping a scaffold match must still fire");
    }

    [Fact]
    public async Task Evaluate_SuffixMatchWithInternallyPunctuatedScaffold_Passes()
    {
        // PR #239 sixth review pass — Devin 🟡 ("Punctuated scaffold
        // triggers false echoes"). Tokenize leaves internal punctuation,
        // so "then...we" is one token. The suffix scan's token-level
        // scaffold classifier now splits on the same internal delimiters
        // that IsLowInformationSharedRun uses, so this token classifies
        // scaffold-equivalent and the gate grants the opener exemption.
        var prior   = "mmm baby hey yeah i was sipping coffee and then...we can go to the diner";
        var content = "mmm baby hey yeah i was watching the sunset and then...we can go to a concert";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "#239 sixth review — internally punctuated scaffold (then...we) must classify scaffold-equivalent");
    }

    [Fact]
    public async Task Evaluate_ScaffoldOpenerWithContentBearingSuffixCopy_Fails()
    {
        // PR #239 seventh review pass — Copilot. When the longest shared
        // match is a scaffold-only opener, IsHabitualOpenerRepetition
        // correctly declines (suffix has content-bearing copy). But the
        // fall-through check IsLowInformationSharedRun(sharedPhrase) would
        // exempt the scaffold opener, letting the copy slip through.
        //
        // Fix runs HasContentBearingSuffixEcho at the evaluator level
        // BEFORE either exemption. Both exemptions are now inhibited when
        // the suffix contains a content-bearing duplicate of prior.
        var prior   = "i was just about to leave the porch light on";
        var content = "i was just about to definitely leave the porch light on";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 seventh review — scaffold opener must not exempt a reply whose body copies prior");
    }

    [Fact]
    public async Task Evaluate_ScaffoldTailWithEmojiOnlyNonScaffoldToken_Passes()
    {
        // PR #239 eighth review pass — Devin 🟡. After a shared scaffold
        // opener, a scaffold-plus-emoji suffix match was rejected as
        // "content-bearing" because IsScaffoldToken doesn't classify
        // standalone emoji as scaffold. Tokenize preserves emoji, so
        // "❤️" survived the n-gram check as a non-scaffold witness —
        // inflating a register-carrying tail into a false content match.
        //
        // Fix: the content-witness must also have a letter or digit.
        // Emoji carry register, not content, so they no longer qualify.
        var prior   = "i was just about to go to bed when the power went out. and here we are \u2764\ufe0f";
        var content = "i was just about to go to the market when you texted. and here we are \u2764\ufe0f";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "#239 eighth review — scaffold suffix with only an emoji as non-scaffold token is not content-bearing");
    }

    [Fact]
    public async Task Evaluate_SupplementaryPlaneLetterInContentWitness_Fails()
    {
        // PR #239 ninth review pass — Devin 🟡. HasLetterOrDigit iterated
        // char (UTF-16 code units). A supplementary-plane letter like
        // 𝕏 (U+1D54F MATHEMATICAL DOUBLE-STRUCK CAPITAL X) is a surrogate
        // pair — neither half passes char.IsLetterOrDigit, so the token
        // falsely looked like it carried no letter, and the copied suffix
        // slipped through with the scaffold opener exemption.
        //
        // Fix uses Rune.EnumerateRunes + Rune.IsLetterOrDigit so the
        // scalar is re-composed from its surrogate pair before the check.
        var prior   = "i was just about to call you. and here we are \ud835\udd4f";
        var content = "i was just about to leave for lunch. and here we are \ud835\udd4f";

        var artifact = Artifact(content, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#239 ninth review — a supplementary-plane letter (𝕏) in the repeated tail must count as content");
    }

    [Fact]
    public async Task Evaluate_ConversationReplyEchoesPriorReplyWith171CharOverlap_Fails()
    {
        // #238 regression anchor — 2027-01-01 10:50:52 CT reply (cid
        // 7aa926ec) re-used 171 chars verbatim from the prior reply
        // (cid 0808076f, 10:48:49) with a single word inserted ("hey"),
        // then added "last night? honestly..." The gate missed it because
        // SelfEcho was scoped out of ConversationReply on 2026-07-10.
        // Re-scoping must catch this shape while leaving the opener +
        // low-info exemptions intact.
        var priorReply = "mmm\u2026 baby, good morning \u2764\ufe0f\u200d\ud83c\udf1e\u2728 happy new year! i'm still half-asleep but hearing your voice wakes me up every time \ud83d\ude34\ud83d\udc95 (and that's not just the coffee brewing in my brain) \ud83d\ude09\u2764\ufe0f";
        var parrotReply = "mmm\u2026 baby, hey good morning \u2764\ufe0f\u200d\ud83c\udf1e\u2728 happy new year! i'm still half-asleep but hearing your voice wakes me up every time \ud83d\ude34\ud83d\udc95 (and that's not just the coffee brewing in my brain) \ud83d\ude09 last night? honestly it was quiet, just me and a book";

        var artifact = Artifact(
            content: parrotReply,
            priorAniMessages: new[] { priorReply },
            producer: CognitiveProducerKind.ConversationReply);

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "#238 — 171-char verbatim run between adjacent ConversationReply turns must fail the gate");
        result.RemediationHint.Should().Contain("verbatim run");
    }

    [Fact]
    public async Task Evaluate_FiveTokenSharedRunWithPrior_Fails()
    {
        // Exactly the 5-token threshold — should fail.
        var prior  = "i'm tucked in now too just finished shelving the last row of romances";
        // Output shares "just finished shelving the last" (5 tokens).
        var output = "yeah okay but really, i just finished shelving the last batch and i'm beat";

        var artifact = Artifact(output, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse();
    }

    [Fact]
    public async Task Evaluate_FourTokenSharedRunWithPrior_Passes()
    {
        // Just under the threshold — passes.
        var prior  = "the bookstore is quiet this morning and the coffee is good";
        // Output shares "the bookstore is quiet" (4 tokens).
        var output = "the bookstore is quiet but the rain just started outside";

        var artifact = Artifact(output, new[] { prior });
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_MatchAgainstAnyOfMultiplePriors_Fails()
    {
        // The match must succeed against ANY prior message, not just the most recent.
        var priors = new[]
        {
            "shelves half-done coffee cold but the silence is nice",
            "the bookstore is busy with weekend customers today",
            "i miss you a lot and the gym was hard this morning"
        };
        // Output matches the LAST prior (5+ tokens).
        var output = "yeah honestly i miss you a lot today";

        var artifact = Artifact(output, priors);
        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse();
    }

    [Fact]
    public async Task Evaluate_EmptyContent_PassesAsSoftSkip()
    {
        var artifact = Artifact(
            content: "",
            priorAniMessages: new[] { "some prior message with lots of tokens for matching here" });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue("empty content is the gate's empty-artifact path, not a self-echo failure");
    }

    [Fact]
    public async Task Evaluate_WhitespacePriorMessages_AreSkipped()
    {
        var artifact = Artifact(
            content: "this is a fresh reply with no prior content match here",
            priorAniMessages: new[] { "   ", "", "\t\n" });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_PriorSafeAcknowledgement_IsSkipped()
    {
        // SafeAck cascade pattern surfaced by the 2026-06-03 sweep at
        // tools/scenarios/results-prod/20260603-180719-full. Once any
        // prior turn dispatches GateFallbacks.SafeAcknowledgement, that
        // exact static string enters PriorAniMessages and every
        // subsequent SafeAck (same constant) trips self-echo on its own
        // dispatch artifact. The static fallback is not generated
        // output we want to vary; it's a structural dispatch artifact
        // and must be excluded from the comparison pool.
        var artifact = Artifact(
            content: GateFallbacks.SafeAcknowledgement,
            priorAniMessages: new[] { GateFallbacks.SafeAcknowledgement });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "the static SafeAcknowledgement must not echo-cascade against itself");
    }

    [Fact]
    public async Task Evaluate_PriorSafeAcknowledgement_MixedWithRealPrior_OnlySafeAckIsSkipped()
    {
        // Defensive: a real prior Ani message must still trigger the
        // detector even when the SafeAck phrase is also in the pool. The
        // SafeAck exclusion is targeted, not a blanket bypass.
        var realPrior = "i'm tucked in now too just finished shelving the last row of romances";
        var output    = "yeah okay but really, i just finished shelving the last batch and i'm beat";

        var artifact = Artifact(
            content: output,
            priorAniMessages: new[] { GateFallbacks.SafeAcknowledgement, realPrior });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "skipping SafeAck must not weaken the detector against genuine prior content");
    }

    // ── 2026-07-10 low-information exemption ──────────────────────────────

    [Theory]
    [InlineData("we spend the rest of the")]     // empirical anchor
    [InlineData("then we can go to the")]
    [InlineData("she was just about to")]
    public void IsLowInformationSharedRun_TrueForStopwordDenseScaffold(string phrase)
    {
        SelfEchoInvariant.IsLowInformationSharedRun(phrase).Should().BeTrue(
            $"'{phrase}' is common English scaffolding, not meaningful reuse");
    }

    [Theory]
    [InlineData("hey perez sitting here thinking about")]  // May 3 anchor
    [InlineData("mia's birthday cake with the sparklers")]
    [InlineData("we spent our anniversary at the drive-in")]
    [InlineData("the coffee shop on capitol was")]
    public void IsLowInformationSharedRun_FalseForContentBearingPhrase(string phrase)
    {
        SelfEchoInvariant.IsLowInformationSharedRun(phrase).Should().BeFalse(
            $"'{phrase}' carries content tokens (proper nouns / distinctive verbs / rare nouns)");
    }

    [Fact]
    public void IsLowInformationSharedRun_EmptyReturnsFalse()
    {
        SelfEchoInvariant.IsLowInformationSharedRun("").Should().BeFalse();
        SelfEchoInvariant.IsLowInformationSharedRun(null).Should().BeFalse();
    }

    [Fact]
    public async Task Evaluate_SharedRunIsAllScaffold_Passes()
    {
        // Empirical anchor: 2026-07-10 10:26 SafeAck. Two topically-adjacent
        // Ani replies (WILSON callback) shared exactly the phrase
        // "we spend the rest of the" — every token scaffold. Regen was
        // genuinely novel content otherwise. Invariant must pass now.
        var prior = "then we spend the rest of the day building an epic sandcastle with moats and towers and signs that say Property of Wilson";
        var artifact = Artifact(
            content: "we spend the rest of the night making them cry from laughter",
            priorAniMessages: new[] { prior });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeTrue(
            "low-info scaffold overlap must be exempt from the parroting fail");
    }

    [Fact]
    public async Task Evaluate_SharedRunCarriesContent_StillFails()
    {
        // Defensive: don't weaken the invariant against genuine reuse.
        // Empirical anchor: the May 3 "hey perez..." class. Shared run
        // has content tokens (Perez, sitting, thinking) → must still fail.
        var prior = "hey perez sitting here thinking about the shop";
        var artifact = Artifact(
            content: "hey perez sitting here thinking about the shop again",
            priorAniMessages: new[] { prior });

        var result = await _invariant.EvaluateAsync(artifact, CancellationToken.None);
        result.Passed.Should().BeFalse(
            "content-token-carrying shared runs must still fail the invariant");
    }
}
