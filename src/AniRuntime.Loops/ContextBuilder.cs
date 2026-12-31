using AniRuntime.Core;
using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.Core.Utilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AniRuntime.Loops;

/// <summary>
/// Orchestrator that composes five sub-builders into a <see cref="ContextSnapshot"/>.
///
/// 2026-05-19 SRP decomposition complete (Testability Architecture Plan §2).
/// The five sub-builders own concern-aligned slices of the snapshot:
///   <see cref="IStateContextBuilder"/> — character/desire/emotional state, open loops,
///       outreach continuity, thought-diversity nudge.
///   <see cref="IRetrievalContextBuilder"/> — recent memory, anchored, semantic search,
///       diversity rerank, similar-thought loop detection.
///   <see cref="IEpistemicContextBuilder"/> — Facts + Interior tier-scoped retrieval
///       with anchored-merge and conversation-mode gating (Apr 30 fix).
///   <see cref="IConversationContextBuilder"/> — prose summary, J.2 structured summary,
///       Vibe Loop V1.4 closed-conversation gist.
///   <see cref="IEmotionalContextBuilder"/> — relationship health, drift, pattern
///       awareness, processed themes.
///
/// The orchestrator's remaining responsibilities are sequencing the sub-builders
/// (with the correct data flow between them) and the Agentic Lens Layer 1 Phase 1a
/// retrieval-origin distribution logging, which spans pool outputs from multiple
/// sub-builders.
/// </summary>
public class ContextBuilder
{
    private readonly IStateContextBuilder        _stateCtx;
    private readonly IRetrievalContextBuilder    _retrieval;
    private readonly IEpistemicContextBuilder    _epistemic;
    private readonly IConversationContextBuilder _conversationCtx;
    private readonly IEmotionalContextBuilder    _emotional;
    private readonly IRetrievalOriginTracker?    _originTracker;
    // Theme R.1 (#64) — most-recent inner-thought dominant register, populated
    // into snapshot.DominantRegister for composer-side branching. Nullable
    // ctor arg keeps existing test fixtures working without forced wiring.
    private readonly IDominantRegisterTracker?   _registerTracker;
    // Theme R.4 (#64) — most-recent Layer 2 motivation vector, populated
    // into snapshot.MotivationVector for composer-side branching.
    private readonly IMotivationVectorTracker?   _motivationTracker;
    // F-4 Phase 4a.1a (2026-10-22) — direct search handle so we can run the
    // Perception retrieval AFTER state loads (needs TopicValence from
    // CharacterState). Nullable so existing test fixtures work without wiring.
    private readonly IMemorySearch?              _search;
    // F-4 Phase 4a.2 (2026-10-22) — analytics handle for recent associative
    // anchor chain retrieval. Nullable so existing test fixtures that don't
    // need the chain-surfacing path still work.
    private readonly IMemoryAnalytics?           _analytics;
    // F-4 Phase 4a.1c (2026-10-23) — persistence handle to bump
    // exposure_count + last_exposed_at on surfaced Perception records.
    // Nullable so test fixtures that don't exercise the fatigue path work.
    private readonly IMemoryPersistence?         _persist;
    private readonly AniOptions                  _aniOptions;
    private readonly ILogger<ContextBuilder>     _log;

    public ContextBuilder(
        IStateContextBuilder        stateCtx,
        IRetrievalContextBuilder    retrieval,
        IEpistemicContextBuilder    epistemic,
        IConversationContextBuilder conversationCtx,
        IEmotionalContextBuilder    emotional,
        IOptions<AniOptions>        aniOptions,
        ILogger<ContextBuilder>     log,
        IRetrievalOriginTracker?    originTracker = null,
        IDominantRegisterTracker?   registerTracker = null,
        IMotivationVectorTracker?   motivationTracker = null,
        IMemorySearch?              search = null,
        IMemoryAnalytics?           analytics = null,
        IMemoryPersistence?         persist = null)
    {
        _stateCtx          = stateCtx;
        _retrieval         = retrieval;
        _epistemic         = epistemic;
        _conversationCtx   = conversationCtx;
        _emotional         = emotional;
        _aniOptions        = aniOptions.Value;
        _log               = log;
        _originTracker     = originTracker;
        _registerTracker   = registerTracker;
        _motivationTracker = motivationTracker;
        _search            = search;
        _analytics         = analytics;
        _persist           = persist;
    }

    public async Task<ContextSnapshot> BuildContextSnapshotAsync(
        List<PerceptionEvent> perceptions, CancellationToken ct,
        EmotionalState? emotionalState = null,
        bool conversationMode = false)
    {
        // Retrieval first — independent of state, only needs perceptions.
        var retrieval = await _retrieval.BuildAsync(perceptions, ct).ConfigureAwait(false);

        // State — needs recentMem from retrieval (for outreach-continuity derivation).
        var state = await _stateCtx.BuildAsync(retrieval.RecentMemory, emotionalState, ct).ConfigureAwait(false);

        // Epistemic — needs perceptions + anchored from retrieval + conversationMode flag.
        var epistemic = await _epistemic.BuildAsync(
            perceptions, retrieval.AnchoredMemories, conversationMode, ct).ConfigureAwait(false);

        // Conversation — needs charState from state + recentMem from retrieval.
        var conv = await _conversationCtx.BuildAsync(
            state.CharacterState, retrieval.RecentMemory, ct).ConfigureAwait(false);

        // Emotional — needs charState.Name + emotionalState from state.
        //
        // F-1 Phase 8f (2026-08-20): BuildAsync now returns
        // IEmotionalContextEnvelope for producer-boundary provenance. Unwrap
        // immediately — ContextSnapshot readers of the five component fields
        // (RelationshipHealth, EmotionalDrift, PatternAwareness, ProcessedThemes,
        // ContributionTrajectory) are unchanged.
        var emotionalEnvelope = await _emotional.BuildAsync(
            state.CharacterState.Name, state.EmotionalState, ct).ConfigureAwait(false);
        var emotional         = emotionalEnvelope.Content;

        // F-4 Phase 4a.1a (2026-10-22) — Perception retrieval ordered by
        // Importance × TopicValence lookup. The retrieval must run AFTER state
        // loads because it needs TopicValence from CharacterState (which the
        // retrieval sub-builder doesn't carry). See the Content-Coverage Audit
        // §Recommendation: Life Audit §Dim 1 found MemoryType.Perception had
        // near-zero inner-thought footprint because RecentMemory only pulled
        // Episodic + InnerThought. This block fills that gap for the
        // inner-thought composer specifically (reactive-reply paths still
        // compose from conversation state, not perception memory).
        //
        // Allow-list: rss + weather. Excludes twilio-inbound (already surfaces
        // as Mark's inbound) and reactive-share-source (Ani's own prior
        // outreach substrate). Fail-open on retrieval errors — the inner
        // thought cycle has survived without this field for 7 months, so a
        // transient failure never degrades substrate below pre-F-4a.1a.
        var recentWorldEvents = new List<MemoryRecord>();
        if (_aniOptions.WorldEventSurfacingEnabled && _search is not null)
        {
            try
            {
                var topicValence = state.CharacterState.TopicValence
                    ?? new Dictionary<string, float>();
                var topK = Math.Max(1, _aniOptions.WorldEventSurfacingTopK);
                var allowedSources = new[] { "rss", "weather" };
                var result = await _search.GetPerceptionsOrderedAsync(
                    topicValence, topK, allowedSources, ct).ConfigureAwait(false);
                recentWorldEvents = result.ToList();

                // F-4 Phase 4a.1c (2026-10-23) — bump exposure counters on
                // the records we're about to surface. Batched (one call per
                // cycle, not per record) so write amplification stays bounded.
                // Fail-open: a failed bump leaves counters stale but doesn't
                // prevent the composer from seeing the records.
                if (_aniOptions.FatigueDecayEnabled
                    && _persist is not null
                    && recentWorldEvents.Count > 0)
                {
                    var ids = recentWorldEvents.Select(r => r.Id).ToList();
                    try
                    {
                        await _persist.IncrementExposureAsync(
                            ids, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException bumpEx)
                    {
                        _log.LogWarning(bumpEx,
                            "F4_FATIGUE_BUMP failed for {Count} records — surfacing continues",
                            ids.Count);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                // Fail-open: EF SaveChanges / DbContext state faults surface as
                // IOE at the IMemorySearch boundary. Narrower than Exception
                // per global pre-push checklist §4. AniRuntime.Loops doesn't
                // depend on EF directly (that's AniRuntime.Memory); a
                // DbUpdateException from EF would propagate rather than get
                // swallowed, which is the right call for shape failures the
                // Memory layer couldn't contain.
                _log.LogWarning(ex,
                    "F4_WORLD_EVENT_SURFACING failed — inner thought continues without world-events substrate");
            }
        }

        // F-4 Phase 4a.2 (2026-10-22) — hydrate associative-anchor chain.
        // Pre-F-4a.2: CognitiveCyclePipeline kept only the single most-recent
        // anchor in an in-memory field, lost on service restart (1,694 anchors
        // persisted in production, never read back). This block pulls the
        // last N from emotional_contributions so each cycle's composer sees
        // the chain of recent thought-threads.
        //
        // DB cost: one small SELECT TOP N on an indexed table per cycle.
        // Negligible compared to the LLM calls that follow.
        //
        // Gated on AssociativeAnchorChainSurfacingEnabled + analytics
        // availability. Fail-open: if the query fails, the composer continues
        // without the chain substrate (pre-F-4a.2 baseline).
        var recentAnchorChain = new List<string>();
        if (_aniOptions.AssociativeAnchorChainSurfacingEnabled && _analytics is not null)
        {
            try
            {
                var depth = Math.Max(1, _aniOptions.AssociativeAnchorChainDepth);
                var anchors = await _analytics.GetRecentAssociativeAnchorsAsync(depth, ct).ConfigureAwait(false);
                recentAnchorChain = anchors.ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                // Fail-open: EF SaveChanges / DbContext state faults surface
                // as IOE at the IMemoryAnalytics boundary. Narrower than
                // Exception per global pre-push checklist §4. Same discipline
                // as PR #170's narrowing — Loops doesn't depend on EF
                // directly, so a DbUpdateException leaking out would
                // propagate (correct for shape failures Memory couldn't
                // contain).
                _log.LogWarning(ex,
                    "F4_ANCHOR_CHAIN_HYDRATE failed — composer continues without chain substrate");
            }
        }

        // Substrate attention-balance (2026-12-31) — anchored composition cap.
        // Pre-cap behavior rendered ALL anchored records (99 in prod) into every
        // inner-thought prompt via voice-grouped sections, alongside a 3-cap on
        // world events: a 33:1 identity-to-world ratio that empirically drowned
        // out current-day feed substrate. Mirrors the perception surfacing
        // pattern above (lines 136-168): score via PerceptionScoring composite
        // (significance × importance × TopicValenceLookup × FatigueDecay) and
        // take top-cap per voice-group. Exposure-bump on the selected IDs so
        // fatigue decays weight next cycle and the full anchored set rotates
        // through over time. Fail-open: a failed bump leaves counters stale
        // but doesn't prevent composition. Null cap → disabled (pre-fix behavior).
        // Conversation-mode gate (Devin review, 2026-12-31): the reply pipeline
        // also calls BuildContextSnapshotAsync and uses retrieval.AnchoredMemories
        // in full for confab-detector + voice-reply. The inner-thought composer
        // is the only consumer of AnchoredMemoriesForComposition, so sampling
        // + exposure bumps in conversation mode would produce phantom bumps for
        // records no inner-thought ever renders.
        List<MemoryRecord>? anchoredForComposition = null;
        if (!conversationMode
            && _aniOptions.InnerThoughtAnchoredRenderCapPerVoice is > 0
            && retrieval.AnchoredMemories.Count > 0)
        {
            var cap = _aniOptions.InnerThoughtAnchoredRenderCapPerVoice.Value;
            var topicValence = state.CharacterState.TopicValence
                ?? new Dictionary<string, float>();
            var contactName = state.CharacterState.PrimaryContactName;

            anchoredForComposition = AnchoredMemorySampler
                .SampleByVoice(
                    retrieval.AnchoredMemories,
                    contactName,
                    topicValence,
                    cap,
                    DateTimeOffset.UtcNow,
                    fatigueEnabled: _aniOptions.FatigueDecayEnabled)
                .ToList();

            if (_aniOptions.FatigueDecayEnabled
                && _persist is not null
                && anchoredForComposition.Count > 0)
            {
                var ids = anchoredForComposition.Select(r => r.Id).ToList();
                try
                {
                    await _persist.IncrementExposureAsync(
                        ids, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException bumpEx)
                {
                    _log.LogWarning(bumpEx,
                        "ANCHORED_FATIGUE_BUMP failed for {Count} records — composition continues",
                        ids.Count);
                }
            }
        }

        // Agentic Lens Layer 1 Phase 1a — orchestrator-level retrieval-origin
        // distribution logging. Spans pool outputs from multiple sub-builders
        // (relevantMem, recentMem, groundedFacts, interiorContext, anchoredMemories),
        // so it lives here rather than in any single sub-builder.
        LogRetrievalOriginDistribution(retrieval, epistemic);

        return new ContextSnapshot
        {
            CharacterState                = state.CharacterState,
            DesireState                   = state.DesireState,
            EmotionalState                = state.EmotionalState,
            RecentMemory                  = retrieval.RecentMemory,
            RelevantMemory                = retrieval.RelevantMemory,
            OpenLoops                     = state.OpenLoops,
            Perceptions                   = perceptions,
            BuiltAt                       = DateTimeOffset.UtcNow,
            RecentConversationSummary     = conv.RecentConversationSummary,
            StructuredConversationSummary = conv.StructuredConversationSummary,
            RecentClosedConversation      = conv.RecentClosedConversation,
            SimilarRecentThoughts         = retrieval.SimilarRecentThoughts,
            OutreachContext               = state.OutreachContext,
            AnchoredMemories              = retrieval.AnchoredMemories,
            AnchoredMemoriesForComposition = anchoredForComposition,
            RecentWorldEvents             = recentWorldEvents,
            RecentAnchorChain             = recentAnchorChain,
            RelationshipHealth            = emotional.RelationshipHealth,
            EmotionalDrift                = emotional.EmotionalDrift,
            PatternAwareness              = emotional.PatternAwareness,
            ProcessedThemes               = emotional.ProcessedThemes.ToList(),
            // Theme R.6 (#64) — contribution trajectory summary from analytics.
            ContributionTrajectory        = emotional.ContributionTrajectory,
            ThoughtDiversityNudge         = state.ThoughtDiversityNudge,
            GroundedFacts                 = epistemic.GroundedFacts,
            InteriorContext               = epistemic.InteriorContext,
            // Theme R.1 (#64) — read-only consumption from the singleton
            // tracker. Null on cold start; populated by CognitiveCyclePipeline
            // after the next hybrid-path inner-thought.
            DominantRegister              = _registerTracker?.Current,
            // Theme R.4 (#64) — read-only consumption from the motivation tracker.
            MotivationVector              = _motivationTracker?.Current,
            // RecentExchanges is populated by the reply path from the active
            // conversation thread, not here — ambient cycles leave it empty.
        };
    }

    private void LogRetrievalOriginDistribution(
        RetrievalContextResult retrieval, EpistemicContextResult epistemic)
    {
        // Life Engine A.0b (2026-12-15, PR #213) — tracker.RecordCycle moved
        // out of the logging-flag gate so the autonomy formula's self-
        // originated fraction stays live whether or not the pretty-log line
        // is enabled. Histogram now computed via the shared helper so the
        // pool shape matches the autonomy consumer in CognitiveCyclePipeline.
        var histogram = RetrievalOriginClassifier.ComputeFullPoolHistogram(
            retrieval.RelevantMemory,
            retrieval.RecentMemory,
            epistemic.GroundedFacts,
            epistemic.InteriorContext,
            retrieval.AnchoredMemories);

        var poolTotal = 0;
        foreach (var kv in histogram) poolTotal += kv.Value;

        if (poolTotal > 0)
        {
            _originTracker?.RecordCycle(histogram);

            if (_aniOptions.RetrievalOriginLoggingEnabled)
            {
                _log.LogInformation(
                    "Retrieval origin distribution (pool={Total}): caregiver={Caregiver} own-output={OwnOutput} world={World} external={External} anchored={Anchored} unknown={Unknown}",
                    poolTotal,
                    histogram.GetValueOrDefault(RetrievalOrigin.Caregiver, 0),
                    histogram.GetValueOrDefault(RetrievalOrigin.OwnOutput, 0),
                    histogram.GetValueOrDefault(RetrievalOrigin.World,     0),
                    histogram.GetValueOrDefault(RetrievalOrigin.External,  0),
                    histogram.GetValueOrDefault(RetrievalOrigin.Anchored,  0),
                    histogram.GetValueOrDefault(RetrievalOrigin.Unknown,   0));
            }
        }

        if (!_aniOptions.RetrievalOriginLoggingEnabled) return;

        // Theme J Phase J.0 (Apr 24, 2026): temporal attribution of retrieved
        // memories. Logs the top-N memories with their temporal distance so
        // the before picture is measurable. J.3 adds temporal rendering to
        // prompts.
        if (_aniOptions.GuardRefactorBaselineLoggingEnabled)
        {
            var pool = new List<MemoryRecord>();
            pool.AddRange(retrieval.RelevantMemory);
            pool.AddRange(retrieval.RecentMemory);
            pool.AddRange(epistemic.GroundedFacts);
            pool.AddRange(epistemic.InteriorContext);
            pool.AddRange(retrieval.AnchoredMemories);

            if (pool.Count > 0)
            {
                var now  = DateTimeOffset.UtcNow;
                var topN = pool.Take(5).ToList();
                for (var i = 0; i < topN.Count; i++)
                {
                    var m       = topN[i];
                    var age     = now - m.OccurredAt;
                    var preview = m.Content.Length > 80
                        ? m.Content[..80].Replace('\n', ' ')
                        : m.Content.Replace('\n', ' ');
                    _log.LogInformation(
                        "J0_RETRIEVAL_TEMPORAL rank={Rank} ageHours={Age:F1} type={Type} preview={Preview}",
                        i, age.TotalHours, m.Type, preview);
                }
            }
        }
    }
}
