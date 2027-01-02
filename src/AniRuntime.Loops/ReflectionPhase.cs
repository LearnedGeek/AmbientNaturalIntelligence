using System.Text.Json;
using AniRuntime.Core;
using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.LLM;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AniRuntime.Loops;

/// <summary>
/// Feature 32: Periodic reflection synthesis (Park et al.-inspired).
///
/// Every N cognitive cycles, synthesizes recent memories into higher-order
/// relational observations: "Mark's been checking on me a lot this week."
/// These become high-quality retrieval targets that produce more personal
/// conversation and feed the emergence layer with relational patterns.
///
/// Extracted as a separate phase (SRP) following the PerceptionPhase and
/// InnerThoughtPhase pattern.
/// </summary>
public class ReflectionPhase
{
    private readonly IOllamaClient _ollama;
    private readonly IMemoryPersistence _persist;
    private readonly IMemorySearch _search;
    private readonly AniOptions _options;
    private readonly ICognitiveOutputGate? _outputGate;
    private readonly IReflectionGistService? _gistService;
    private readonly IGrowthEdgeMutator? _growthEdges;
    private readonly IMemoryAnalytics? _analytics;
    private readonly IArcExtractor? _arcExtractor;
    private readonly IPersonTropeExtractor? _personTropeExtractor;
    private readonly ILogger<ReflectionPhase> _log;
    private int _cyclesSinceLastReflection;

    public ReflectionPhase(
        IOllamaClient ollama,
        IMemoryPersistence persist,
        IMemorySearch search,
        IOptions<AniOptions> options,
        ILogger<ReflectionPhase> log,
        ICognitiveOutputGate? outputGate = null,
        IReflectionGistService? gistService = null,
        IGrowthEdgeMutator? growthEdges = null,
        IMemoryAnalytics? analytics = null,
        IArcExtractor? arcExtractor = null,
        IPersonTropeExtractor? personTropeExtractor = null)
    {
        _ollama = ollama;
        _persist = persist;
        _search = search;
        _options = options.Value;
        _outputGate = outputGate;
        _gistService = gistService;
        _growthEdges = growthEdges;
        _analytics = analytics;
        _arcExtractor = arcExtractor;
        _personTropeExtractor = personTropeExtractor;
        _log = log;
    }

    /// <summary>
    /// Phase 6 v1.2 R1 (2026-05-18): decay-driven trigger.
    ///
    /// When <see cref="AniOptions.CompressionEnabled"/> is on, reflection
    /// fires every cognitive cycle. <see cref="RunReflectionAsync"/>
    /// pulls decay-eligible records via
    /// <c>IMemoryPersistence.GetDecayEligibleAsync</c> and early-returns
    /// when fewer than 3 are available, so the per-cycle cost when there
    /// is nothing to compress is one cheap SQL query. This decouples
    /// reflection from the wall-clock cycle interval and ties it to the
    /// existing decay scoring — reflection happens when substrate has
    /// actually aged past the importance × recency threshold, not on a
    /// 6-hour schedule. See
    /// <c>docs/spec/design/ANI-MemoryReform-Design.md</c> v1.2 R1.
    ///
    /// When <see cref="AniOptions.CompressionEnabled"/> is off, the legacy
    /// cycle-counter path runs (rollback shape for the v1 behaviour:
    /// recent-N selection, no soft-delete, fixed ReflectionCycleInterval).
    /// </summary>
    public async Task<bool> TryRunAsync(
        CharacterStateDoc characterState, CancellationToken ct)
    {
        // F-5 Phase 2 (2026-08-24) — phase scope tag so log lines emitted
        // inside reflection synthesis + compression render as
        // [cid:.../Reflection] and are filterable by phase across cycles.
        using var phaseScope = _log.BeginScope(
            new Dictionary<string, object> { ["CyclePhase"] = "Reflection" });

        if (!_options.ReflectionEnabled) return false;

        if (!_options.CompressionEnabled)
        {
            // Legacy v1 cycle-counter trigger — preserved as flag-off rollback.
            _cyclesSinceLastReflection++;
            if (_cyclesSinceLastReflection < _options.ReflectionCycleInterval)
                return false;
            _cyclesSinceLastReflection = 0;
        }

        try
        {
            await RunReflectionAsync(characterState, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reflection synthesis failed — continuing without reflection");
            return false;
        }
    }

    /// <summary>
    /// Phase 6 v1.2 retroactive scan (May 17, 2026) — force-runs ONE
    /// compression batch immediately, bypassing the cycle-counter rate
    /// limit. Used by the retroactive-compression admin endpoint to drive
    /// many batches in sequence and clear accumulated substrate generated
    /// under the pre-v1.2 architecture (~10K records in the production
    /// snapshot, of which the oldest meet the decay-eligibility predicate).
    ///
    /// Does NOT reset the periodic <c>_cyclesSinceLastReflection</c> counter
    /// so periodic reflection continues on its own schedule. Returns true
    /// if at least one summary was saved this batch (caller uses to detect
    /// "no more eligible records — stop looping").
    /// </summary>
    public async Task<bool> ForceRunOnceAsync(
        CharacterStateDoc characterState, CancellationToken ct)
    {
        if (!_options.ReflectionEnabled)
        {
            _log.LogInformation("ForceRunOnceAsync: skipped (ReflectionEnabled=false)");
            return false;
        }

        try
        {
            // 2026-05-17 evening fix: ask RunReflectionAsync directly for
            // the saved count. The prior before/after-count heuristic was
            // unreliable once reflection records could be Compressed —
            // source flips out of the visible count masked new gists being
            // added. Direct signal is correct: "did synthesis save gists."
            var saved = await RunReflectionAsync(characterState, ct).ConfigureAwait(false);
            _log.LogInformation(
                "ForceRunOnceAsync: completed (gists_saved={Saved})", saved);
            return saved > 0;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "ForceRunOnceAsync: failed — continuing (next batch can retry)");
            return false;
        }
    }

    /// <summary>
    /// Runs one reflection synthesis cycle. Returns the count of gists
    /// actually saved this cycle (0 if no eligible records, no parseable
    /// synthesis, or all observations skipped). The caller uses this to
    /// determine "did this cycle produce work." Driver scripts terminate
    /// after N consecutive zero-gist returns.
    ///
    /// 2026-05-17 evening fix: the prior signal (count delta of
    /// reflection-source records before/after via GetByTypeAsync, which
    /// excludes Compressed tier) was unreliable once the relaxed predicate
    /// allowed reflection records to be Compressed — sources flipping out
    /// of the visible count masked new gists being added. Returning the
    /// actual saved count direct from the synthesis loop is the correct
    /// signal: "did this cycle do productive work."
    /// </summary>
    private async Task<int> RunReflectionAsync(
        CharacterStateDoc characterState, CancellationToken ct)
    {
        // Phase 6 v1.2 R1 (May 17, 2026): when CompressionEnabled, select
        // decay-eligible records for compression. Falls back to GetRecentAsync
        // when the flag is off (legacy/rollback path). The decay-driven
        // selection criterion + post-synthesis soft-delete (R2 below) close
        // the May 17 substrate-feedback-loop finding: routine background
        // records get compressed instead of accumulating as new substrate.
        // See docs/spec/design/ANI-MemoryReform-Design.md v1.2.
        var recentMemories = _options.CompressionEnabled
            ? (await _persist.GetDecayEligibleAsync(10, ct).ConfigureAwait(false)).ToList()
            : (await _persist.GetRecentAsync(10, ct).ConfigureAwait(false)).ToList();

        if (recentMemories.Count < 3)
        {
            _log.LogDebug(
                "Reflection skipped — only {Count} {Source} memories (need at least 3)",
                recentMemories.Count,
                _options.CompressionEnabled ? "decay-eligible" : "recent");
            return 0;
        }

        var contact = characterState.PrimaryContactName ?? "Mark";

        // F-2 Phase 2 W2 (2026-08-23): pass MemoryRecord instances directly
        // instead of projecting through .Content. Pre-W2 the caller stripped
        // AttributedTo/Provenance/SourceName before the reflection composer
        // saw the sources — the C4 "compression pipe erases attribution"
        // finding from the F-2 Phase 2 audit. The command renders each
        // source with the P4 attribution-tag shape so the composer can
        // preserve per-source authorship in its gist output.
        var (system, user) = PromptBuilder.BuildReflectionSynthesisPrompt(
            characterState.Name, contact, recentMemories);

        // Phase 6 v1.2 R3 (May 17, 2026) — JSON-mode synthesis.
        //
        // R3.0 used InnerMonologueChatJsonAsync (ani-v7-inner). The 2026-05-17
        // out-of-band probe showed ani-v7-inner producing malformed JSON
        // (multiple "summaries" keys, one per source memory) and echoing
        // verbatim source content into the "shape" field — the fine-tune's
        // training pulls toward Ani's first-person inner-thought register
        // and per-utterance output, which is exactly the wrong tool for
        // compression-style summarization.
        //
        // R3.1 (May 17, 2026, same-day refinement): switched to the local
        // utility model (Qwen 14B, configured as LocalVerifierModelTag).
        // Qwen is general-purpose and not fine-tuned for any specific voice,
        // so it respects both the JSON schema and the compression-style
        // instruction without fighting training. Same model as the frontier
        // verifier — already pre-pulled on the server, no new infra needed.
        var synthesisModel = string.IsNullOrWhiteSpace(_options.LocalVerifierModelTag)
            ? "qwen3:14b"
            : _options.LocalVerifierModelTag;

        var response = await _ollama.ChatJsonWithModelAsync(
            synthesisModel, system, Array.Empty<ChatMessage>(), user, ct, keepAlive: "0")
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(response))
        {
            _log.LogDebug("Reflection synthesis returned empty response");
            return 0;
        }

        // Parse the structured JSON output. On parse failure, log and skip —
        // do NOT fall back to line-split (the v1 path), because that defeats
        // the entire purpose of R3 (forcing the model out of inner-thought
        // register via structural output constraint). A parse failure is a
        // signal to investigate the prompt or model, not to silently degrade
        // back to the old behavior.
        var observations = ParseReflectionSummaries(response);
        if (observations.Count == 0)
        {
            var preview = response.Length > 200 ? response[..200] + "..." : response;
            _log.LogWarning(
                "Reflection synthesis produced no usable summaries (parse failure or empty array). Raw response preview: {Preview}",
                preview);
            return 0;
        }

        var sourceIds = recentMemories.Select(m => m.Id).ToList();

        // Check ALL existing Semantic memories to avoid duplicating what we already know.
        // The reflection synthesis regenerates the same profile facts each cycle
        // ("About Mark: Learning Spanish", "Shared experience: Duck Norris").
        // Previous fix used GetRecentAsync(100) which missed existing records because
        // they weren't in the top 100 most recent across all types. Now queries
        // Semantic type directly — guaranteed to find all existing profile facts.
        var existingProfiles = (await _search.GetByTypeAsync(MemoryType.Semantic, 500, ct)
                .ConfigureAwait(false))
            .Select(m => m.Content.Length >= 50 ? m.Content[..50] : m.Content)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // J.5d (May 1, 2026) — gate evaluation context. Build once for the
        // whole batch (recent contact messages + recent Ani output) so each
        // observation is evaluated against the same conversational state.
        // Cheap to compute and identical across observations within a cycle.
        var gateContext = _outputGate is not null && _options.ReflectionOutputGateEnabled
            ? BuildGateContext(recentMemories, contact)
            : default;

        var saved = 0;
        var gateDropped = 0;
        var savedGistIds = new List<Guid>(); // Phase 6 v1.2 R2: tracked for soft-delete post-loop
        foreach (var observation in observations)
        {
            // Phase 6 v1.2 follow-on (2026-05-17 evening): the existingProfiles
            // 50-char-prefix dedup was originally designed to prevent old-shape
            // reflections from regenerating profile facts like "About Mark:
            // Learning Spanish" cycle after cycle. With v1.2-shape gists
            // (content prefix "[topic:") the same dedup over-fires because
            // many distinct gists share opening tokens ("[topic: warmth...",
            // "[topic: tender...") — empirically caused the 2026-05-17
            // 19:30 scan to terminate at iter=9 instead of draining the
            // 1654-record eligible pool. Fix: skip the prefix-dedup for
            // v1.2-shape output; each compression-cycle gist captures a
            // distinct slice and should not be deduped against prior gists.
            // Old-shape repetition prevention is preserved for legacy-path
            // observations.
            var prefix = observation.Length >= 50 ? observation[..50] : observation;
            var isV12Shape = observation.StartsWith("[topic:", StringComparison.OrdinalIgnoreCase);
            if (!isV12Shape && existingProfiles.Contains(prefix))
            {
                _log.LogDebug("Reflection: skipping duplicate '{Prefix}...'", prefix[..Math.Min(40, prefix.Length)]);
                continue;
            }

            // J.5d gate evaluation. Per-observation; on Remediate or Fail
            // we drop the observation (no regen — reflection observations
            // are independent, dropping the suspect line is safer than
            // re-rolling and getting a different fabrication). Other
            // observations from the same cycle that pass continue to save.
            if (_outputGate is not null && _options.ReflectionOutputGateEnabled)
            {
                var artifact = new CognitiveArtifact
                {
                    Content                 = observation,
                    ProducerKind            = CognitiveProducerKind.Reflection,
                    IntendedSink            = CognitiveOutputSink.PersistedSummary,
                    ContactName             = contact,
                    ContactRecentMessages   = gateContext.ContactMessages,
                    PriorAniMessages        = gateContext.AniMessages,
                };

                try
                {
                    var verdict = await _outputGate.EvaluateAsync(artifact, ct).ConfigureAwait(false);
                    if (verdict.Verdict != OutputGateVerdict.Pass)
                    {
                        _log.LogWarning(
                            "J.5d reflection gate {Verdict} [{Fired}] — dropping observation: \"{Preview}\" — hint: {Hint}",
                            verdict.Verdict, string.Join(",", verdict.FiredInvariants),
                            observation.Length > 80 ? observation[..80] + "..." : observation,
                            verdict.RemediationHint);
                        gateDropped++;
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex,
                        "J.5d reflection gate threw — saving observation uncovered (gate failure must NOT block reflection persistence).");
                }
            }

            // Phase 3 atomic save (2026-05-17, data-layer refactor).
            // EF path: atomic SaveReflectionGistAndCompressAsync — one
            // SaveChangesAsync transaction covers gist insert + source
            // tier UPDATEs + compressed_into link inserts. Fixes the v1
            // composition bug where Feature 30 dedup-merge orphaned the
            // gistId and caused MarkCompressedAsync's FK insert to roll
            // back the whole batch's source UPDATEs.
            //
            // Legacy path preserved as fallback while the new pattern
            // proves out in production.
            // F-3 U5 (2026-08-24) — pass the source records themselves
            // rather than just their IDs. Both gist-save paths now build
            // per-source ContentClaims from these records and wire them
            // through the ClaimBearingEmission envelope at the wrap site.
            var sourceRecordsForBatch = (IReadOnlyList<MemoryRecord>)recentMemories;
            Guid? savedGistId = null;
            var useEfPath = _options.UseEfReflectionGistService
                            && _gistService is not null
                            && _options.CompressionEnabled;

            if (useEfPath)
            {
                try
                {
                    savedGistId = await _gistService!.SaveReflectionGistAndCompressAsync(
                        observation, sourceRecordsForBatch, EpistemicTier.Interior, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex,
                        "EfReflectionGistService failed for observation — falling back to legacy split path");
                }
            }

            if (savedGistId is null)
            {
                savedGistId = await SaveLegacyAsync(observation, sourceRecordsForBatch, ct)
                    .ConfigureAwait(false);
            }

            if (savedGistId is not null)
            {
                existingProfiles.Add(prefix);
                saved++;
                savedGistIds.Add(savedGistId.Value);
            }
        }

        _log.LogInformation(
            "Reflection synthesis: generated {Count} observations from {SourceCount} {SelectionMode} memories ({Saved} new, {Skipped} duplicates skipped, {GateDropped} gate-dropped, compression={Compression})",
            observations.Count,
            recentMemories.Count,
            _options.CompressionEnabled ? "decay-eligible" : "recent",
            saved,
            observations.Count - saved - gateDropped,
            gateDropped,
            _options.CompressionEnabled ? "on" : "off");

        // F-4 Phase 1 (2026-10-22) — growth-edge mutation.
        // Life Audit §Dim 4 found TopicValence/ToneValence identical to seed
        // values after 7+ months because no code path writes to them.
        // Reflection is the natural home: the reflection synthesis already
        // clustered recentMemories into a gist, so the topic-salience signal
        // is maximal at this exact point in the cycle. The mutator extracts
        // bounded deltas and mutates characterState in-place; we then
        // persist via SaveCharacterStateAsync so the mutation survives the
        // cycle (GetCharacterStateAsync re-reads from DB on next cycle).
        //
        // Gated on GrowthEdgesEnabled; opt-dep (null mutator → skip entirely)
        // so test fixtures that don't need growth-edge coverage still work.
        // State mutations across Phase 1/1.1/7/6 share one persist step at
        // the end. Each mutator gates on its OWN feature flag; growth-edges
        // being off only disables Phase 1/1.1 — Phase 7 arcs (PR #192) and
        // Phase 6 known-people (PR #189) run as independent siblings below.
        var result        = GrowthEdgeUpdateResult.Empty;
        var toneResult    = GrowthEdgeUpdateResult.Empty;
        var arcsMutated   = false;
        var peopleMutated = false;

        if (_options.GrowthEdgesEnabled && _growthEdges is not null && saved > 0)
        {
            try
            {
                // F-4 Phase 4a.2c (2026-10-22) — hand the mutator the recent
                // anchor stream alongside recent thoughts. Analytics is optional
                // (test fixtures and legacy wirings may not have it); when
                // absent or disabled, falls through to LLM-only pathway.
                IReadOnlyList<string>? recentAnchors = null;
                if (_options.AnchorPromotionEnabled && _analytics is not null)
                {
                    try
                    {
                        recentAnchors = await _analytics
                            .GetRecentAssociativeAnchorsAsync(
                                Math.Max(1, _options.AnchorPromotionWindowSize), ct)
                            .ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Fail-open: anchor retrieval failure leaves recentAnchors
                        // null; the LLM pathway still runs. Same discipline as
                        // the ContextBuilder anchor-chain retrieval block.
                        _log.LogWarning(ex,
                            "F4_GROWTH_EDGE_UPDATE anchor retrieval failed — falling back to LLM-only pathway");
                    }
                }

                result = await _growthEdges
                    .UpdateTopicValenceAsync(characterState, recentMemories, ct, recentAnchors)
                    .ConfigureAwait(false);

                // F-4 Phase 1.1 (2026-10-23) — ToneValence sibling. Pulls a
                // small window of recent Episodic records attributed to Mark,
                // classifies each via IRegisterClassifier, and mutates
                // ToneValence under the same bounded-delta discipline.
                // Gated on ToneGrowthEdgesEnabled; empty-pool / unavailable
                // paths are no-ops.
                if (_options.ToneGrowthEdgesEnabled)
                {
                    IReadOnlyList<MemoryRecord> markReplies = Array.Empty<MemoryRecord>();
                    try
                    {
                        var window = Math.Max(1, _options.ToneGrowthEdgeMarkReplyWindow);
                        var recent = await _search.GetByTypeAsync(
                            MemoryType.Episodic, window, ct).ConfigureAwait(false);
                        markReplies = recent
                            .Where(r => r.AttributedTo == AttributedTo.Mark)
                            .ToList();
                    }
                    catch (InvalidOperationException ex)
                    {
                        _log.LogWarning(ex,
                            "F4_TONE_UPDATE Mark-reply retrieval failed — skipping ToneValence this cycle");
                    }

                    if (markReplies.Count > 0)
                    {
                        toneResult = await _growthEdges
                            .UpdateToneValenceAsync(characterState, markReplies, ct)
                            .ConfigureAwait(false);
                    }
                }

            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                // Fail-open: EF SaveChanges surfaces most persistence errors
                // (DbContext state faults, concurrency conflicts, invalid
                // upsert shape) through InvalidOperationException at the
                // IMemoryPersistence boundary. Narrower-than-Exception catch
                // satisfies the pre-push checklist §4 while preserving the
                // design intent (growth-edge failures never fail the
                // reflection cycle — the gist is already durable, and the
                // next cycle's growth-edge pass will retry).
                //
                // Not catching DbUpdateException explicitly: AniRuntime.Loops
                // intentionally doesn't depend on Microsoft.EntityFrameworkCore
                // (that's in AniRuntime.Memory). If EF leaks a DbUpdateException
                // that isn't a subclass of IOE, it propagates — which is the
                // right call: a persistence shape failure the Memory layer
                // couldn't contain is a bug that should surface in logs, not
                // get swallowed silently.
                _log.LogWarning(ex,
                    "F4_GROWTH_EDGE_UPDATE persistence/state fault — reflection gist still saved");
            }
        }

        // Issue #215 (2026-12-15, PR #216) — fetch anchored memories + a
        // fresh recent-record pool for both arc + person-trope extractors.
        //
        // GetDecayEligibleAsync (the source for recentMemories) excludes
        // anchored records AND returns oldest-first by decay-weight. Two
        // consequences the extractor substrate must correct for:
        //   (1) foundation memories like "Kathy" are invisible — fetched
        //       separately via GetAnchoredMemoriesAsync.
        //   (2) recent perceptions and recent inner thoughts that are NOT
        //       yet decay-eligible never reach the extractor at all. This
        //       starves the extractor of current engagement evidence and
        //       is what PR #216 Copilot review called "expand extractor
        //       inputs beyond the decay batch." Fix: supplement the decay
        //       batch with a recent-N fetch per type, union + Id-dedup
        //       before extractor substrate selection.
        //
        // Gated on the expanded-substrate flag + either consumer being
        // enabled; empty list on failure (fail-open: extractors see only
        // the decay batch).
        IReadOnlyList<MemoryRecord> anchoredForExtractors = Array.Empty<MemoryRecord>();
        IReadOnlyList<MemoryRecord> extractorRecentPool = recentMemories;
        var needsAnchors =
            _options.OngoingArcsExtractorSubstrateExpanded
            && ((_options.OngoingArcsEnabled && _arcExtractor is not null)
                || (_options.KnownPeopleEnabled && _personTropeExtractor is not null))
            && saved > 0
            && recentMemories.Count > 0;
        if (needsAnchors)
        {
            try
            {
                anchoredForExtractors = (await _search
                    .GetAnchoredMemoriesAsync(ct)
                    .ConfigureAwait(false))
                    .ToList();
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex,
                    "F4_ARC_EXTRACT anchored-memory fetch failed — extractors run without anchors this cycle");
            }

            // Fetch recent Perception + InnerThought + Episodic records
            // outside the decay batch so newer engagement evidence can
            // crowd out stale anchors during selection
            // (SelectArcExtractorSubstrate orders newest-first before
            // truncating to the window).
            //
            // Issue #215 (2027-01-02) — Episodic added. Outbound outreaches
            // persist as Episodic at OutreachPipeline.cs:432, reactive
            // shares at ReactiveShareService.cs:215, inbound conversation
            // messages at SqliteConversationService.cs:271. Ani's own
            // initiated communication is part of her life and should
            // inform ArcState the same way her inner thoughts do.
            var fetchSize = Math.Max(
                Math.Max(_options.OngoingArcsReflectionWindow, _options.KnownPeopleReflectionWindow),
                10) * 2;
            try
            {
                var freshPerceptions = await _search
                    .GetByTypeAsync(MemoryType.Perception, fetchSize, ct)
                    .ConfigureAwait(false);
                var freshInnerThoughts = await _search
                    .GetByTypeAsync(MemoryType.InnerThought, fetchSize, ct)
                    .ConfigureAwait(false);
                var freshEpisodic = await _search
                    .GetByTypeAsync(MemoryType.Episodic, fetchSize, ct)
                    .ConfigureAwait(false);

                var byId = new Dictionary<Guid, MemoryRecord>();
                foreach (var r in recentMemories)
                    byId[r.Id] = r;
                foreach (var r in freshPerceptions.Where(r => !byId.ContainsKey(r.Id)))
                    byId[r.Id] = r;
                foreach (var r in freshInnerThoughts.Where(r => !byId.ContainsKey(r.Id)))
                    byId[r.Id] = r;
                foreach (var r in freshEpisodic.Where(r => !byId.ContainsKey(r.Id)))
                    byId[r.Id] = r;

                extractorRecentPool = byId.Values.ToList();
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex,
                    "F4_ARC_EXTRACT fresh-pool fetch failed — extractors see only the decay batch + anchors");
            }
        }

        // F-4 Phase 7 (2026-10-23) — ongoing-arcs extraction and mutation.
        // Independent of GrowthEdgesEnabled: Phase 7 writes to OngoingArcs,
        // not TopicValence/ToneValence, and must stay reachable when growth-
        // edges are disabled. Hoisted out of the growth-edges gate on
        // 2026-11-02 (PR #190) to match the Phase 6 structural fix from PR
        // #189; Devin + Copilot surfaced the same bug shape there. Scans
        // the reflection window for multi-week narrative threads; mentions
        // update or create entries on CharacterStateDoc.OngoingArcs. Arcs
        // not touched for the configured stall threshold transition to
        // Stalled; soft-capped at MaxActive. Issue #190.
        if (_options.OngoingArcsEnabled
            && _arcExtractor is not null
            && saved > 0
            && recentMemories.Count > 0)
        {
            try
            {
                arcsMutated = await ApplyArcExtractionAsync(
                    characterState, extractorRecentPool, anchoredForExtractors, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex,
                    "F4_ARC_EXTRACT persistence/state fault — reflection gist still saved");
            }
        }

        // F-4 Phase 6 (2026-11-02) — non-Mark relationship evolution.
        // Independent of GrowthEdgesEnabled: Phase 6 writes to KnownPeople,
        // not TopicValence/ToneValence, and must stay reachable when growth-
        // edges are disabled. Gated on its own KnownPeopleEnabled flag +
        // extractor availability + a non-empty reflection window. See the
        // review on PR #189 (Devin + Copilot both flagged the earlier
        // nesting under GrowthEdgesEnabled). Issue #185.
        if (_options.KnownPeopleEnabled
            && _personTropeExtractor is not null
            && saved > 0
            && recentMemories.Count > 0)
        {
            try
            {
                peopleMutated = await ApplyPersonTropeExtractionAsync(
                    characterState, extractorRecentPool, anchoredForExtractors, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex,
                    "F4_PERSON_TROPE_EXTRACT persistence/state fault — reflection gist still saved");
            }
        }

        // Unified persist step. Each phase's own flag controls whether it
        // ran; this just serializes the resulting state once if anything
        // actually changed. Failure here is fail-open — gist is already
        // durable, next cycle retries.
        var anyChanged =
            result.KeysUpdated > 0 || result.NewKeysAdded > 0 || result.KeysPruned > 0 ||
            toneResult.KeysUpdated > 0 || toneResult.NewKeysAdded > 0 || toneResult.KeysPruned > 0 ||
            arcsMutated || peopleMutated;

        if (anyChanged)
        {
            try
            {
                await _persist.SaveCharacterStateAsync(characterState, ct).ConfigureAwait(false);
                _log.LogInformation(
                    "F4_GROWTH_EDGE_PERSISTED topic(updated={TU} added={TA} pruned={TP}) tone(updated={OU} added={OA} pruned={OP}) arcs={ArcCount} people={PeopleCount} totals(topic={TC} tone={OC})",
                    result.KeysUpdated, result.NewKeysAdded, result.KeysPruned,
                    toneResult.KeysUpdated, toneResult.NewKeysAdded, toneResult.KeysPruned,
                    characterState.OngoingArcs.Count,
                    characterState.KnownPeople.Count,
                    characterState.TopicValence.Count, characterState.ToneValence.Count);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex,
                    "F4_CHARACTER_STATE_PERSIST failure — mutations held in memory, next cycle retries");
            }
        }

        return saved;
    }

    /// <summary>
    /// Legacy gist-save path — used when the EF reflection-gist service
    /// is not available (flag off or DI not wired). Composes
    /// <c>IMemoryPersistence.SaveAsync</c> + <c>MarkCompressedAsync</c>
    /// across method boundaries with separate transactions. Known to
    /// silently fail when Feature 30 dedup-merge orphans the gistId
    /// (see docs/spec/ANI-Data-Layer-UoW-Repository-Refactor-Plan.md).
    ///
    /// Returns the saved gistId on success, null on failure. Failure
    /// here is non-fatal: the caller logs and moves on to the next
    /// observation in the batch.
    /// </summary>
    private async Task<Guid?> SaveLegacyAsync(
        string observation,
        IReadOnlyList<MemoryRecord> sources,
        CancellationToken ct)
    {
        var gistId = Guid.NewGuid();
        var sourceGuids = sources.Where(m => m is not null).Select(m => m.Id).ToList();

        // F-2 Phase 1 P6 (2026-08-22) — reflection synthesis is Ani-composed
        // over source records; author verified, source descriptor points at
        // the reflection process (source-links to the underlying gists live
        // in the memory_links table separately).
        //
        // F-3 U5 (2026-08-24) — construct the composer emission first, then
        // project the attribution triple from it. When source records are
        // present, upgrade to ClaimBearingEmission so per-source attribution
        // flows through the envelope. Mirrors the EF path (see
        // EfReflectionGistService.BuildPerSourceClaims for the mechanical
        // claim-construction rationale).
        var now = DateTimeOffset.UtcNow;
        var perSourceClaims = ComposerEmissionExtensions.BuildPerSourceClaims(sources);
        IComposerEmission<string> gistEmission = perSourceClaims.Count > 0
            ? new ClaimBearingEmission<string>(
                Content:          observation,
                ComposerRole:     CognitiveProducerKind.Reflection,
                EmittedAt:        now,
                AttributedTo:     AttributedTo.Ani,
                AttributionTrust: "verified",
                Claims:           perSourceClaims)
            : ComposerEmissionExtensions.AniEmission(
                content:      observation,
                composerRole: CognitiveProducerKind.Reflection,
                emittedAt:    now);
        var reflectionAttribution = gistEmission.ToAttributionTriple();

        var record = new MemoryRecord
        {
            Id                = gistId,
            Type              = MemoryType.Semantic,
            Content           = gistEmission.Content,
            Importance        = 0.8f,
            RelationalValence = 0.5f,
            SourceName        = "reflection",
            Provenance        = EpistemicTier.Interior,
            AttributedTo               = reflectionAttribution.AttributedTo,
            AttributedAt               = reflectionAttribution.AttributedAt,
            AttributedSourceRecordId   = reflectionAttribution.SourceRecordId,
            AttributedSourceDescriptor = reflectionAttribution.SourceDescriptor,
            AttributionTrust           = reflectionAttribution.Trust,
        };

        try
        {
            await _persist.SaveAsync(record, ct).ConfigureAwait(false);
            record.LogAttribution(_log);
            if (perSourceClaims.Count > 0)
            {
                _log.LogInformation(
                    "F3_CLAIM_EMITTED producer=Reflection.Legacy gistId={GistId} claimsCount={Count}",
                    gistId, perSourceClaims.Count);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "SaveLegacyAsync: SaveAsync failed for gist {GistId}", gistId);
            return null;
        }

        if (_options.CompressionEnabled && sourceGuids.Count > 0)
        {
            try
            {
                await _persist.MarkCompressedAsync(sourceGuids, gistId, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "SaveLegacyAsync: MarkCompressedAsync failed for gist {GistId} (the legacy bug) — gist saved but sources may not be Compressed",
                    gistId);
                // Don't fail the operation — gist is durable.
            }
        }

        return gistId;
    }

    /// <summary>
    /// Issue #215 (A.1.5 Channel 5 fix, 2026-12-15) — selects the substrate
    /// the arc + person-trope extractors see. Legacy behavior (flag OFF):
    /// InnerThought-only, taking the trailing window. Expanded behavior
    /// (flag ON): union of perceptions + anchored seeds + world-experience
    /// records + a capped share of non-world-experience InnerThought,
    /// deduped by Id, taking the first <paramref name="window"/> records.
    ///
    /// The cap on InnerThought share throttles the arc-generator feedback
    /// loop identified by Opus §8 Decision 6 — arcs no longer emerge
    /// exclusively from Ani's own prior cognition — without severing the
    /// narrative signal entirely (she still needs some of her own reflection
    /// as grounding for multi-week thread detection).
    ///
    /// Anchored records are passed in separately because
    /// <c>GetDecayEligibleAsync</c> (the primary source for
    /// <paramref name="recentMemories"/>) excludes anchored records to
    /// protect foundation memories from compression. Callers fetch anchors
    /// via <c>IMemorySearch.GetAnchoredMemoriesAsync</c> and hand them in.
    ///
    /// Internal so tests pin the composition under various mixes without
    /// an LLM hop.
    /// </summary>
    internal static IReadOnlyList<MemoryRecord> SelectArcExtractorSubstrate(
        IReadOnlyList<MemoryRecord> recentMemories,
        IReadOnlyList<MemoryRecord> anchoredMemories,
        int window,
        AniOptions options)
    {
        if (!options.OngoingArcsExtractorSubstrateExpanded)
        {
            return recentMemories
                .Where(r => r.Type == MemoryType.InnerThought)
                .Take(window)
                .ToList();
        }

        var cap = Math.Clamp(options.ArcExtractorInnerThoughtShareCap, 0.0, 1.0);
        // Floor (not Ceiling): Ceiling(window * cap) exceeds the configured
        // share when window * cap is non-integer — e.g. window=10 cap=0.25
        // → Ceiling=3 (30% of window) violates the 25% cap. Floor keeps the
        // selection at-or-below the configured fraction.
        var generatedThoughtMax = Math.Max(0, (int)Math.Floor(window * cap));

        // Perceptions: external-world events Ani perceived.
        var perceptions = recentMemories
            .Where(r => r.Type == MemoryType.Perception
                     && r.DecayTier != DecayTier.Anchored);

        // Issue #215 (2027-01-02) — Episodic records: Ani's own initiated
        // communication + inbound user messages. Persisted by
        // OutreachPipeline.cs:432 (outbound outreach), ReactiveShareService.
        // cs:215 (reactive share), SqliteConversationService.cs:271
        // (inbound). Previously absent from the substrate union; their
        // omission meant conversation-day arcs had no evidence. Shares
        // the non-generated pool with Perceptions + Anchors (no own cap
        // initially — observation post-deploy decides whether a
        // conversation-heavy day dominates enough to need one).
        var episodic = recentMemories
            .Where(r => r.Type == MemoryType.Episodic
                     && r.DecayTier != DecayTier.Anchored);

        // Anchored seeds (foundation memories). Fetched separately by the
        // caller because GetDecayEligibleAsync excludes anchored records.
        // Keeps every record — including anchored Perception — so anchors
        // are never dropped; the Id-dedup below covers any overlap if the
        // record also appears in recentMemories.
        var anchored = anchoredMemories
            ?? (IReadOnlyList<MemoryRecord>)Array.Empty<MemoryRecord>();

        // Generated thoughts — both ordinary InnerThought and WorldExperience-
        // sourced InnerThought — are the amplification path. PR #216 Copilot
        // review (2026-12-15): WorldExperience inner thoughts are produced by
        // CognitiveCyclePipeline with active-arcs + known-person-tropes as
        // inputs, so exempting them from the cap leaves an uncapped
        // state → generated-thought → extractor → state feedback path. Fold
        // both into one capped bucket, newest-first.
        var generatedThoughts = recentMemories
            .Where(r => r.Type == MemoryType.InnerThought
                     && r.DecayTier != DecayTier.Anchored)
            .OrderByDescending(r => r.OccurredAt)
            .Take(generatedThoughtMax)
            .ToList();

        // PR #216 Devin review round 3 (2026-12-16): split-fill, not union-
        // then-truncate. The arc extractor's own prompt requires INNER / WORLD
        // evidence to establish that an arc belongs to Ani — [PERCEPT] and
        // [ANCHOR] alone are insufficient. If we union everything, sort by
        // recency, and take the window, a full fresh-pool of perceptions can
        // crowd out every generated thought (the fresh-pool fetch supplies
        // up to 2 * window perceptions; generated thoughts are typically
        // older), leaving the extractor with no ownership evidence. Reserve
        // generated-thought slots up front, then fill the rest with
        // perceptions + anchors by recency. generatedThoughtMax remains the
        // hard cap (closes the state-feedback loop from round 2 F3); with
        // both perceptions and generated thoughts in the pool the floor
        // equals the cap.
        var genCount = generatedThoughts.Count;
        var otherTake = Math.Max(0, window - genCount);

        var seen = new HashSet<Guid>();
        foreach (var r in generatedThoughts)
            seen.Add(r.Id);

        var otherSelected = perceptions
            .Concat(episodic)
            .Concat(anchored)
            .OrderByDescending(r => r.OccurredAt)
            .Where(r => seen.Add(r.Id))
            .Take(otherTake);

        return generatedThoughts
            .Concat(otherSelected)
            .OrderByDescending(r => r.OccurredAt)
            .ToList();
    }

    /// <summary>
    /// F-4 Phase 7 (2026-10-23) — runs the arc extractor over
    /// <paramref name="recentMemories"/>, applies each mention to
    /// <paramref name="characterState"/>'s <see cref="CharacterStateDoc.OngoingArcs"/>
    /// (update existing by name/match, create new, mark completions), and
    /// then runs the stall + soft-cap pass. Returns true when any arc
    /// state changed so the caller knows to persist.
    /// </summary>
    private async Task<bool> ApplyArcExtractionAsync(
        CharacterStateDoc characterState,
        IReadOnlyList<MemoryRecord> recentMemories,
        IReadOnlyList<MemoryRecord> anchoredMemories,
        CancellationToken ct)
    {
        if (_arcExtractor is null) return false;

        var window = Math.Max(1, _options.OngoingArcsReflectionWindow);
        var thoughts = SelectArcExtractorSubstrate(recentMemories, anchoredMemories, window, _options);
        var now = DateTimeOffset.UtcNow;
        var stallThreshold = TimeSpan.FromDays(Math.Max(1, _options.OngoingArcsStallDays));
        var maxActive = Math.Max(1, _options.OngoingArcsMaxActive);

        // PR #216 Copilot review (2026-12-15): on empty selection we still
        // run the stall/cap pass so old arcs transition to Stalled rather
        // than remaining Active indefinitely and being re-injected every
        // cycle. Prior short-circuit returned false here before any stall
        // pass fired, which is especially load-bearing when the configured
        // cap is zero or the substrate pool is empty — the condition under
        // which stale arcs are MOST likely to be the problem.
        var mentionCount = 0;
        var anyChanged = false;
        if (thoughts.Count > 0)
        {
            var existingNames = characterState.OngoingArcs
                .Select(a => a.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();

            var mentions = await _arcExtractor
                .ExtractAsync(thoughts, existingNames, ct)
                .ConfigureAwait(false);
            mentionCount = mentions.Count;

            // Issue #217: clamp arc freshness to the window's newest
            // evidence, not wall-clock now. Prevents stale-pool bump
            // (a two-week-old thought re-entering the substrate shouldn't
            // keep bumping LastTouchedAt → Active forever).
            var substrateNewest = thoughts.Max(t => t.OccurredAt);
            anyChanged = ApplyArcMentions(characterState, mentions, substrateNewest);
        }

        var transitioned = ApplyArcStallAndCap(characterState, now, stallThreshold, maxActive);

        if (anyChanged || transitioned)
        {
            _log.LogInformation(
                "F4_ARC_EXTRACT mentions={Mentions} active={Active} stalled={Stalled} completed={Completed}",
                mentionCount,
                characterState.OngoingArcs.Count(a => a.Status == ArcStatus.Active),
                characterState.OngoingArcs.Count(a => a.Status == ArcStatus.Stalled),
                characterState.OngoingArcs.Count(a => a.Status == ArcStatus.Completed));
        }

        return anyChanged || transitioned;
    }

    /// <summary>
    /// Pure mutation: apply <paramref name="mentions"/> to
    /// <paramref name="characterState"/>'s OngoingArcs list. Internal so
    /// tests pin the matching + completion discipline without an LLM hop.
    /// </summary>
    /// <param name="evidenceTimestamp">
    /// Issue #217: the newest <c>OccurredAt</c> in the substrate window
    /// the extractor saw. Used as both <c>LastTouchedAt</c> on updates
    /// and <c>StartedAt</c>/<c>LastTouchedAt</c> on creation. Clamping to
    /// substrate age — not wall clock — prevents a stale pooled thought
    /// from bumping an arc indefinitely while the extractor keeps
    /// mentioning it.
    /// </param>
    internal static bool ApplyArcMentions(
        CharacterStateDoc characterState,
        IReadOnlyList<ArcMention> mentions,
        DateTimeOffset evidenceTimestamp)
    {
        if (mentions is null || mentions.Count == 0) return false;

        var changed = false;
        foreach (var m in mentions.Where(m => !string.IsNullOrWhiteSpace(m.Name)))
        {
            // Match discipline: prefer explicit existing_match claim,
            // fall back to case-insensitive name match. Avoids near-dup
            // slots when the extractor varies casing or minor phrasing.
            var existing = characterState.OngoingArcs.FirstOrDefault(a =>
                (m.ExistingMatch is not null
                    && string.Equals(a.Name, m.ExistingMatch, StringComparison.OrdinalIgnoreCase))
                || string.Equals(a.Name, m.Name, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                // PR #224 Copilot review (2026-12-17): take max of existing
                // and evidence so a later window with older substrate can't
                // regress LastTouchedAt — Option A in issue #217 is spelled
                // explicitly as max(LastTouchedAt, evidence). Dropping the
                // max in favor of a bare clamp would let an arc's freshness
                // move backwards, triggering premature stall or losing
                // soft-cap priority against legitimately-more-recent arcs.
                if (evidenceTimestamp > existing.LastTouchedAt)
                    existing.LastTouchedAt = evidenceTimestamp;
                if (!string.IsNullOrWhiteSpace(m.Summary))
                    existing.Summary = m.Summary;
                if (m.IsCompletion)
                    existing.Status = ArcStatus.Completed;
                else if (existing.Status == ArcStatus.Stalled)
                    existing.Status = ArcStatus.Active;  // resurrection
                changed = true;
            }
            else if (!m.IsCompletion)
            {
                // Only create NEW arcs for non-completion mentions —
                // a completion of a never-seen arc is likely a hallucination.
                characterState.OngoingArcs.Add(new ArcState
                {
                    Name          = m.Name,
                    StartedAt     = evidenceTimestamp,
                    LastTouchedAt = evidenceTimestamp,
                    Summary       = m.Summary ?? string.Empty,
                    Status        = ArcStatus.Active,
                });
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// F-4 Phase 6 (2026-11-02) — runs the person-trope extractor over
    /// <paramref name="recentMemories"/>, applies each emitted trope to
    /// <paramref name="characterState"/>'s <see cref="CharacterStateDoc.KnownPeople"/>
    /// dictionary under allowlist-defense + bounded-trope discipline, and
    /// returns true when any state changed so the caller knows to persist.
    /// </summary>
    private async Task<bool> ApplyPersonTropeExtractionAsync(
        CharacterStateDoc characterState,
        IReadOnlyList<MemoryRecord> recentMemories,
        IReadOnlyList<MemoryRecord> anchoredMemories,
        CancellationToken ct)
    {
        if (_personTropeExtractor is null) return false;

        var window = Math.Max(1, _options.KnownPeopleReflectionWindow);
        var thoughts = SelectArcExtractorSubstrate(recentMemories, anchoredMemories, window, _options);
        if (thoughts.Count == 0) return false;

        var canonicalCast = BuildCanonicalCast(characterState);
        if (canonicalCast.Count == 0) return false;

        // PR #216 Devin review round 3 (2026-12-16): pass a snapshot of
        // KnownPeople tropes (not just the names) so the extractor can
        // distinguish confirming an existing pattern from introducing a
        // new one. See IPersonTropeExtractor.ExtractAsync for rationale.
        var existingTropes = characterState.KnownPeople
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
            .ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyList<string>)(kv.Value.SharedTropes?.ToList() ?? new List<string>()));

        var tropes = await _personTropeExtractor
            .ExtractAsync(thoughts, canonicalCast, characterState.PrimaryContactName ?? string.Empty, existingTropes, ct)
            .ConfigureAwait(false);

        var changed = ApplyPersonTropes(
            characterState,
            tropes,
            Math.Max(1, _options.KnownPeopleTropesPerPerson),
            DateTimeOffset.UtcNow);

        if (changed)
        {
            _log.LogInformation(
                "F4_PERSON_TROPE_EXTRACT emitted={Emitted} people={People}",
                tropes.Count,
                characterState.KnownPeople.Count);
        }

        return changed;
    }

    /// <summary>
    /// Build the canonical-cast prose list handed to the extractor:
    /// <see cref="CharacterStateDoc.FamilyContext"/> + <see cref="CharacterStateDoc.CanonicalContacts"/>,
    /// minus any entries that are blank. The primary contact's exclusion
    /// is applied inside the extractor prompt + at allowlist-check time;
    /// their lore line may remain in the cast so the extractor sees the
    /// relational context, but the extractor is instructed not to emit them.
    /// </summary>
    internal static List<string> BuildCanonicalCast(CharacterStateDoc cs)
    {
        var cast = new List<string>();
        if (cs.FamilyContext is { Count: > 0 })
            cast.AddRange(cs.FamilyContext.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (cs.CanonicalContacts is { Count: > 0 })
            cast.AddRange(cs.CanonicalContacts.Where(s => !string.IsNullOrWhiteSpace(s)));
        return cast;
    }

    /// <summary>
    /// Defense-in-depth allowlist check for emitted person names. Accepts
    /// a name iff it (1) exactly matches some
    /// <see cref="CharacterStateDoc.CanonicalContacts"/> entry (case-
    /// insensitive) OR (2) appears in some
    /// <see cref="CharacterStateDoc.FamilyContext"/> entry as a
    /// capitalized whole-word phrase, AND is NOT the primary contact.
    ///
    /// <para>
    /// The capitalized-whole-word rule rejects three failure modes the
    /// looser substring form shipped on PR #189 before review caught them:
    /// <list type="bullet">
    ///   <item>Lowercase substantives — "parents", "family" matching
    ///   "No parents in the picture" / "my family now".</item>
    ///   <item>Non-boundary substrings — "Rob" matching "robot emojis".</item>
    ///   <item>Any name introduced in prose with a lowercase first letter.</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static bool IsCanonicalPersonName(string candidate, CharacterStateDoc cs)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var trimmed = candidate.Trim();
        if (trimmed.Length < 2) return false;

        if (!string.IsNullOrWhiteSpace(cs.PrimaryContactName)
            && string.Equals(trimmed, cs.PrimaryContactName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (cs.CanonicalContacts is { Count: > 0 }
            && cs.CanonicalContacts.Any(c =>
                !string.IsNullOrWhiteSpace(c)
                && string.Equals(trimmed, c, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (cs.FamilyContext is { Count: > 0 }
            && cs.FamilyContext.Any(entry =>
                !string.IsNullOrWhiteSpace(entry)
                && HasCapitalizedWholeWordMatch(entry, trimmed)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true iff <paramref name="candidate"/> appears in
    /// <paramref name="prose"/> as a whole-word match (letter-boundary on
    /// both sides) AND the match's first character in prose is uppercase.
    /// The case-sensitive first-letter check is what rejects "parents" in
    /// "No parents in the picture"; the whole-word check is what rejects
    /// "Rob" in "robot". Case-insensitive match overall for the full
    /// candidate so "lila" and "Lila" both resolve to the "Lila" slot.
    /// </summary>
    internal static bool HasCapitalizedWholeWordMatch(string prose, string candidate)
    {
        if (string.IsNullOrEmpty(prose) || string.IsNullOrEmpty(candidate))
            return false;

        var idx = 0;
        while (idx <= prose.Length - candidate.Length)
        {
            var found = prose.IndexOf(candidate, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;

            var beforeOk = found == 0 || !char.IsLetter(prose[found - 1]);
            var endIdx   = found + candidate.Length;
            var afterOk  = endIdx >= prose.Length || !char.IsLetter(prose[endIdx]);
            var startsUpper = char.IsUpper(prose[found]);

            if (beforeOk && afterOk && startsUpper) return true;
            idx = found + 1;
        }
        return false;
    }

    /// <summary>
    /// F-4 Phase 6 alias resolution (issue #191). Collapse phrasing variants
    /// of a canonical person's name onto the <see cref="CharacterStateDoc.CanonicalContacts"/>
    /// short form so slot routing stays coherent across cycles. Example:
    /// extractor emits "Lila" on one cycle and "Sister Lila" on the next;
    /// both must land on the same <c>KnownPeople["Lila"]</c> slot, otherwise
    /// the inner life fragments into phrasing-variant ghosts.
    ///
    /// <para>Resolution order:</para>
    /// <list type="number">
    ///   <item>Exact case-insensitive match on a <c>CanonicalContacts</c>
    ///   entry → return that entry's trimmed form.</item>
    ///   <item><c>CanonicalContacts</c> entry appears as a whole-word token
    ///   inside <paramref name="emitted"/> (e.g. "Lila" within
    ///   "Sister Lila") → return that entry's trimmed form. The whole-word
    ///   check uses the same letter-boundary rule as
    ///   <see cref="HasCapitalizedWholeWordMatch"/> but is case-insensitive
    ///   on both ends so "sister lila" also collapses.</item>
    ///   <item>Otherwise → return <c>emitted.Trim()</c> unchanged. Names
    ///   that only match <c>FamilyContext</c> prose still land on their
    ///   emitted form; they just don't benefit from alias collapse until
    ///   <c>CanonicalContacts</c> is populated with their short form.</item>
    /// </list>
    /// </summary>
    internal static string ResolveCanonicalSlotKey(string emitted, CharacterStateDoc cs)
    {
        if (string.IsNullOrWhiteSpace(emitted)) return string.Empty;
        var trimmed = emitted.Trim();

        if (cs.CanonicalContacts is not { Count: > 0 }) return trimmed;

        var canonicals = cs.CanonicalContacts
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .ToList();

        var exact = canonicals.FirstOrDefault(c =>
            string.Equals(trimmed, c, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var alias = canonicals.FirstOrDefault(c =>
            HasCaseInsensitiveWholeWordMatch(trimmed, c));
        return alias ?? trimmed;
    }

    /// <summary>
    /// Returns true iff <paramref name="candidate"/> appears in
    /// <paramref name="prose"/> as a whole-word match (letter-boundary on
    /// both sides). Case-insensitive on both ends — unlike
    /// <see cref="HasCapitalizedWholeWordMatch"/>, this does NOT require the
    /// match in prose to start uppercase, because the whole alias-resolution
    /// path only runs on candidates already accepted by
    /// <see cref="IsCanonicalPersonName"/>, so capitalization has already
    /// been enforced upstream.
    /// </summary>
    internal static bool HasCaseInsensitiveWholeWordMatch(string prose, string candidate)
    {
        if (string.IsNullOrEmpty(prose) || string.IsNullOrEmpty(candidate))
            return false;

        var idx = 0;
        while (idx <= prose.Length - candidate.Length)
        {
            var found = prose.IndexOf(candidate, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;

            var beforeOk = found == 0 || !char.IsLetter(prose[found - 1]);
            var endIdx   = found + candidate.Length;
            var afterOk  = endIdx >= prose.Length || !char.IsLetter(prose[endIdx]);

            if (beforeOk && afterOk) return true;
            idx = found + 1;
        }
        return false;
    }

    /// <summary>
    /// Idempotent startup backfill (issue #191 follow-up, Copilot + Devin
    /// PR #193 reviews). Called once from <c>Program.cs</c> after the
    /// seed-load block. Two operations, safe to re-run:
    /// <list type="number">
    ///   <item>If <paramref name="persistedState"/>'s
    ///   <see cref="CharacterStateDoc.CanonicalContacts"/> is empty but
    ///   <paramref name="seedCanonicalContacts"/> has entries, copy them
    ///   in. Existing non-empty lists are left alone (doesn't clobber
    ///   runtime-accrued edits — though today no path mutates
    ///   <c>CanonicalContacts</c> at runtime).</item>
    ///   <item>Run <see cref="MergeAliasedKnownPeopleSlots"/> to collapse
    ///   any alias slots persisted before the resolver shipped
    ///   (e.g. a legacy <c>"Sister Lila"</c> slot folds into
    ///   <c>"Lila"</c>).</item>
    /// </list>
    /// Returns true iff either step mutated state (caller persists only
    /// when true, avoiding unnecessary DB writes per restart).
    /// </summary>
    public static bool ApplyCanonicalContactsBackfill(
        CharacterStateDoc persistedState,
        IReadOnlyList<string> seedCanonicalContacts,
        int maxTropesPerPerson)
    {
        if (persistedState is null) return false;

        var changed = false;

        if ((persistedState.CanonicalContacts is null || persistedState.CanonicalContacts.Count == 0)
            && seedCanonicalContacts is { Count: > 0 })
        {
            persistedState.CanonicalContacts = seedCanonicalContacts
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .ToList();
            changed = persistedState.CanonicalContacts.Count > 0;
        }

        if (MergeAliasedKnownPeopleSlots(persistedState, maxTropesPerPerson))
            changed = true;

        return changed;
    }

    /// <summary>
    /// One-shot startup migration (issue #191 follow-up): rekey any
    /// existing <see cref="CharacterStateDoc.KnownPeople"/> slots whose
    /// name resolves to a different canonical form onto that canonical
    /// slot, merging accumulated tropes and mention counts. Idempotent —
    /// a second call is a no-op. Returns true iff any slot was merged
    /// or rekeyed.
    ///
    /// <para>Why startup-only: the production invariant Phase 6 wants
    /// is "one person, one slot." A runtime cycle that emits the
    /// canonical form after an alias has already landed would create a
    /// fresh slot and orphan the alias slot's accumulated history. The
    /// resolver fix (<see cref="ResolveCanonicalSlotKey"/>) prevents
    /// future drift; this helper repairs any drift already persisted
    /// before the resolver shipped. Called from
    /// <c>Program.cs</c> once per service start, after the seed-load
    /// block populates <see cref="CharacterStateDoc.CanonicalContacts"/>.</para>
    /// </summary>
    public static bool MergeAliasedKnownPeopleSlots(
        CharacterStateDoc characterState,
        int maxTropesPerPerson)
    {
        if (characterState.KnownPeople is not { Count: > 0 }) return false;
        if (characterState.CanonicalContacts is not { Count: > 0 }) return false;

        var changed = false;
        var rekeyPairs = characterState.KnownPeople.Keys
            .Select(k => (OldKey: k, Canonical: ResolveCanonicalSlotKey(k, characterState)))
            .Where(p => !string.Equals(p.OldKey, p.Canonical, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var (oldKey, canonical) in rekeyPairs)
        {
            if (!characterState.KnownPeople.TryGetValue(oldKey, out var oldSlot))
                continue;

            if (characterState.KnownPeople.TryGetValue(canonical, out var canonicalSlot))
            {
                // Merge: oldSlot folds into canonicalSlot. Append the
                // alias's tropes that aren't already in the canonical
                // slot (case-insensitive dedup); cap after.
                var newTropes = oldSlot.SharedTropes
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Where(t => !canonicalSlot.SharedTropes.Any(s =>
                        string.Equals(s, t, StringComparison.OrdinalIgnoreCase)));
                canonicalSlot.SharedTropes.AddRange(newTropes);
                if (canonicalSlot.SharedTropes.Count > maxTropesPerPerson)
                {
                    canonicalSlot.SharedTropes.RemoveRange(
                        maxTropesPerPerson,
                        canonicalSlot.SharedTropes.Count - maxTropesPerPerson);
                }

                canonicalSlot.MentionCount += oldSlot.MentionCount;
                if (oldSlot.FirstMentionedAt < canonicalSlot.FirstMentionedAt)
                    canonicalSlot.FirstMentionedAt = oldSlot.FirstMentionedAt;
                if (oldSlot.LastTouchedAt > canonicalSlot.LastTouchedAt)
                    canonicalSlot.LastTouchedAt = oldSlot.LastTouchedAt;
            }
            else
            {
                // No canonical slot yet — rekey the alias slot in place.
                oldSlot.Name = canonical;
                characterState.KnownPeople[canonical] = oldSlot;
            }

            characterState.KnownPeople.Remove(oldKey);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Pure mutation: apply <paramref name="tropes"/> to
    /// <paramref name="characterState"/>'s <see cref="CharacterStateDoc.KnownPeople"/>
    /// dict. Internal so tests pin the allowlist + bounded-trope discipline
    /// without an LLM hop.
    /// </summary>
    internal static bool ApplyPersonTropes(
        CharacterStateDoc characterState,
        IReadOnlyList<PersonTrope> tropes,
        int maxTropesPerPerson,
        DateTimeOffset now)
    {
        if (tropes is null || tropes.Count == 0) return false;

        // Confabulation discipline, folded into the filter:
        //   - name + trope non-empty (schema sanity)
        //   - IsCanonicalPersonName allowlist (May 3 2026 "hey perez" defense)
        // Any extractor-emitted name that fails the allowlist never reaches
        // the mutation body — the writer path cannot land a fabricated name.
        var changed = false;
        var accepted = tropes.Where(t =>
            !string.IsNullOrWhiteSpace(t.Name)
            && !string.IsNullOrWhiteSpace(t.Trope)
            && IsCanonicalPersonName(t.Name, characterState));

        // MentionCount tracks REFLECTION CYCLES that touched the slot, not
        // the number of tropes extracted in this call. Multiple tropes for
        // the same person in one call bump the count once (PR #189 Devin
        // review). Case-insensitive tracking so casing variants fold.
        var bumpedThisCall = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in accepted)
        {
            // Collapse phrasing variants onto the CanonicalContacts short
            // form before routing (issue #191): "Lila" and "Sister Lila"
            // both resolve to "Lila" when CanonicalContacts has "Lila".
            var resolved = ResolveCanonicalSlotKey(t.Name, characterState);

            // Case-insensitive slot match to prevent casing-variant drift.
            var slotKey = characterState.KnownPeople.Keys.FirstOrDefault(k =>
                string.Equals(k, resolved, StringComparison.OrdinalIgnoreCase));

            if (slotKey is null)
            {
                var newSlot = new PersonState
                {
                    Name             = resolved,
                    FirstMentionedAt = now,
                    LastTouchedAt    = now,
                    MentionCount     = 1,
                    SharedTropes     = new List<string> { t.Trope.Trim() },
                };
                characterState.KnownPeople[newSlot.Name] = newSlot;
                bumpedThisCall.Add(newSlot.Name);
                changed = true;
            }
            else
            {
                var slot = characterState.KnownPeople[slotKey];
                slot.LastTouchedAt = now;
                if (bumpedThisCall.Add(slotKey))
                    slot.MentionCount += 1;

                // Dedupe case-insensitively: a repeat trope moves to front
                // (freshen) rather than growing the list.
                var dupIdx = slot.SharedTropes.FindIndex(s =>
                    string.Equals(s, t.Trope, StringComparison.OrdinalIgnoreCase));
                if (dupIdx >= 0) slot.SharedTropes.RemoveAt(dupIdx);
                slot.SharedTropes.Insert(0, t.Trope.Trim());

                if (slot.SharedTropes.Count > maxTropesPerPerson)
                {
                    slot.SharedTropes.RemoveRange(
                        maxTropesPerPerson,
                        slot.SharedTropes.Count - maxTropesPerPerson);
                }
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Pure maintenance: transition active arcs not touched within
    /// <paramref name="stallThreshold"/> to Stalled, and soft-cap total
    /// Active arcs at <paramref name="maxActive"/> (oldest LastTouchedAt
    /// trims first). Returns true if any arc transitioned.
    /// </summary>
    internal static bool ApplyArcStallAndCap(
        CharacterStateDoc characterState,
        DateTimeOffset now,
        TimeSpan stallThreshold,
        int maxActive)
    {
        var changed = false;

        // Stall pass. .Where() keeps the loop body pure mutation.
        var stallCandidates = characterState.OngoingArcs
            .Where(a => a.Status == ArcStatus.Active
                     && (now - a.LastTouchedAt) > stallThreshold);
        foreach (var a in stallCandidates)
        {
            a.Status = ArcStatus.Stalled;
            changed = true;
        }

        // Soft cap on active-arc count. Oldest-touched active arcs stall
        // first; we never delete arcs here (completions can resurface in
        // dashboards / audit).
        var active = characterState.OngoingArcs
            .Where(a => a.Status == ArcStatus.Active)
            .OrderBy(a => a.LastTouchedAt)
            .ToList();
        if (active.Count > maxActive)
        {
            var over = active.Count - maxActive;
            foreach (var a in active.Take(over))
            {
                a.Status = ArcStatus.Stalled;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// J.5d (May 1, 2026) — extract recent contact + ani-output messages
    /// from the recent-memory pool to seed the gate's confabulation
    /// classifier with conversational context. Mark-asserted records are
    /// identified by the canonical "Mark texted:" / "Mark said:" prefix
    /// or twilio-inbound source; Ani's outputs by "I said to Mark:" /
    /// "I reached out to Mark:" prefix or conversation source.
    /// </summary>
    internal static (IReadOnlyList<string> ContactMessages, IReadOnlyList<string> AniMessages) BuildGateContext(
        IReadOnlyList<MemoryRecord> recentMemories, string contact)
    {
        var contactMessages = new List<string>();
        var aniMessages = new List<string>();

        foreach (var m in recentMemories)
        {
            var content = m.Content ?? string.Empty;
            if (string.IsNullOrWhiteSpace(content)) continue;

            if (content.StartsWith($"{contact} texted:", StringComparison.OrdinalIgnoreCase)
             || content.StartsWith($"{contact} said:",   StringComparison.OrdinalIgnoreCase)
             || content.StartsWith("Mark texted:",       StringComparison.OrdinalIgnoreCase)
             || content.StartsWith("Mark said:",         StringComparison.OrdinalIgnoreCase))
            {
                contactMessages.Add(content);
            }
            else if (content.StartsWith("I said to ",      StringComparison.OrdinalIgnoreCase)
                  || content.StartsWith("I reached out to ", StringComparison.OrdinalIgnoreCase))
            {
                aniMessages.Add(content);
            }
        }

        // Cap each list at 8 to bound prompt size for the classifier.
        return (
            contactMessages.TakeLast(8).ToList(),
            aniMessages.TakeLast(8).ToList());
    }

    /// <summary>
    /// Phase 6 v1.2 R3 (May 17, 2026) — parses the structured JSON output of
    /// the reflection synthesis prompt. Expected shape:
    /// <code>
    /// { "summaries": [ {"topic": "...", "shape": "..."}, ... ] }
    /// </code>
    /// Each summary is rendered as a single line of memory content in the
    /// form <c>"[topic: {topic}] {shape}"</c> — short, register-tagged, free
    /// of verbatim source content.
    ///
    /// Returns an empty list on parse failure or empty summaries array.
    /// Caller is expected to log + skip on empty result (do NOT fall back to
    /// the v1 line-split behavior — that defeats the structural-output
    /// purpose of R3).
    /// </summary>
    internal static List<string> ParseReflectionSummaries(string jsonResponse)
    {
        if (string.IsNullOrWhiteSpace(jsonResponse))
            return new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(jsonResponse);
            if (!doc.RootElement.TryGetProperty("summaries", out var summariesElement)
                || summariesElement.ValueKind != JsonValueKind.Array)
            {
                return new List<string>();
            }

            var results = new List<string>();
            foreach (var summary in summariesElement.EnumerateArray())
            {
                var topic = summary.TryGetProperty("topic", out var topicElement)
                    ? topicElement.GetString()?.Trim()
                    : null;
                var shape = summary.TryGetProperty("shape", out var shapeElement)
                    ? shapeElement.GetString()?.Trim()
                    : null;

                if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(shape))
                    continue;

                // Defensive cap on shape length — the prompt asks for ≤120 chars,
                // but the model can over-shoot. Hard-cap so a runaway summary
                // doesn't pollute substrate with verbatim source content
                // smuggled through the "shape" field.
                if (shape.Length > 200) shape = shape[..200];
                if (topic.Length > 80)  topic = topic[..80];

                results.Add($"[topic: {topic}] {shape}");
                if (results.Count >= 3) break;
            }

            return results;
        }
        catch (JsonException)
        {
            // Parse failure — return empty. Caller logs the raw response for
            // diagnostic and does not fall back to free-prose parsing.
            return new List<string>();
        }
    }
}