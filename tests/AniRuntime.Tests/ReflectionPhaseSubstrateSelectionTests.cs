using AniRuntime.Core;
using AniRuntime.Core.Models;
using AniRuntime.Loops;
using FluentAssertions;

namespace AniRuntime.Tests;

// Issue #215 (A.1.5 Channel 5 fix, 2026-12-15). Pin the arc + person-trope
// extractor substrate composition under the expanded substrate flag. Legacy
// InnerThought-only path preserved for flag-off rollback.
public class ReflectionPhaseSubstrateSelectionTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    private static MemoryRecord MakeRecord(
        MemoryType type,
        DecayTier tier = DecayTier.Standard,
        string? sourceName = null,
        DateTimeOffset? occurredAt = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Type = type,
            DecayTier = tier,
            SourceName = sourceName,
            Content = "test",
            OccurredAt = occurredAt ?? BaseTime,
        };

    private static AniOptions Options(bool expanded = true, double cap = 0.30)
        => new()
        {
            OngoingArcsExtractorSubstrateExpanded = expanded,
            ArcExtractorInnerThoughtShareCap      = cap,
        };

    private static IReadOnlyList<MemoryRecord> NoAnchors
        => Array.Empty<MemoryRecord>();

    [Fact]
    public void Legacy_FlagOff_SelectsOnlyInnerThought()
    {
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.InnerThought),
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.InnerThought),
        };
        var anchors = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Semantic, tier: DecayTier.Anchored),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, anchors, window: 10, Options(expanded: false));

        selected.Should().HaveCount(2);
        selected.Should().OnlyContain(r => r.Type == MemoryType.InnerThought);
    }

    [Fact]
    public void Expanded_WithOnlyInnerThoughts_RespectsCap()
    {
        // 10 inner thoughts, window=10, cap=0.30 → floor(10 * 0.30) = 3
        // inner thoughts selected.
        var pool = Enumerable.Range(0, 10)
            .Select(_ => MakeRecord(MemoryType.InnerThought))
            .ToList();

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.30));

        selected.Count.Should().BeLessThanOrEqualTo(3);
        selected.Should().OnlyContain(r => r.Type == MemoryType.InnerThought);
    }

    [Fact]
    public void Expanded_IncludesPerceptionsAnchorsAndWorldExperience()
    {
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience),
            MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience),
            MakeRecord(MemoryType.InnerThought), // one non-world InnerThought
        };
        var anchors = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Semantic, tier: DecayTier.Anchored),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, anchors, window: 10, Options(cap: 0.30));

        selected.Should().Contain(r => r.Type == MemoryType.Perception);
        selected.Should().Contain(r => r.DecayTier == DecayTier.Anchored);
        selected.Should().Contain(r => r.SourceName == SourceNames.WorldExperience);
    }

    [Fact]
    public void Expanded_WorldExperienceCountsTowardCap()
    {
        // PR #216 Copilot finding (2026-12-15): WorldExperience inner
        // thoughts are produced by CognitiveCyclePipeline with active
        // arcs + known-person tropes as inputs, so exempting them from
        // the cap leaves an uncapped feedback path. All InnerThought
        // records (regardless of SourceName) share one capped bucket.
        // Window 10, cap 0.30 → floor(3) generated thoughts total.
        var pool = new List<MemoryRecord>();
        for (var i = 0; i < 5; i++)
            pool.Add(MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience));
        for (var i = 0; i < 5; i++)
            pool.Add(MakeRecord(MemoryType.InnerThought));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.30));

        selected.Count(r => r.Type == MemoryType.InnerThought).Should().BeLessThanOrEqualTo(3);
    }

    [Fact]
    public void Expanded_CapsGeneratedThoughtShareAtConfiguredFraction()
    {
        // 2 perceptions + 10 inner thoughts. Window 10, cap 0.30 →
        // floor(10 * 0.3) = 3 inner thoughts, plus all 2 perceptions.
        var pool = new List<MemoryRecord>();
        pool.Add(MakeRecord(MemoryType.Perception));
        pool.Add(MakeRecord(MemoryType.Perception));
        for (var i = 0; i < 10; i++) pool.Add(MakeRecord(MemoryType.InnerThought));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.30));

        var innerThoughtCount = selected
            .Count(r => r.Type == MemoryType.InnerThought
                     && r.DecayTier != DecayTier.Anchored);
        innerThoughtCount.Should().BeLessThanOrEqualTo(3);
    }

    [Fact]
    public void Expanded_AnchoredPerception_IsNotDroppedFromAnchorStream()
    {
        // PR #216 Copilot finding (2026-12-15): the anchored stream
        // previously filtered out Perception records, dropping anchored
        // perceptions entirely. Fix: keep every anchored record and let
        // Id-dedup handle overlap.
        var anchors = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Perception, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.Semantic,   tier: DecayTier.Anchored),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            Array.Empty<MemoryRecord>(), anchors, window: 10, Options());

        selected.Should().Contain(r => r.Type == MemoryType.Perception && r.DecayTier == DecayTier.Anchored);
        selected.Should().Contain(r => r.Type == MemoryType.Semantic   && r.DecayTier == DecayTier.Anchored);
    }

    [Fact]
    public void Expanded_OldAnchors_DoNotCrowdOutNewerRecords()
    {
        // PR #216 Copilot finding (2026-12-15): ten old anchors must not
        // fill every slot before newer world / inner / perception records
        // can be considered. Union is ordered newest-first before the
        // window truncation.
        var oldTime = BaseTime.AddDays(-30);
        var newTime = BaseTime;

        var anchors = Enumerable.Range(0, 10)
            .Select(_ => MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored, occurredAt: oldTime))
            .ToList();
        var fresh = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Perception,   occurredAt: newTime),
            MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience, occurredAt: newTime),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(fresh, anchors, window: 5, Options(cap: 0.30));

        selected.Should().Contain(r => r.Type == MemoryType.Perception);
        selected.Should().Contain(r => r.SourceName == SourceNames.WorldExperience);
    }

    [Fact]
    public void Expanded_NewestGeneratedThoughts_WinCapSelection()
    {
        // PR #216 Copilot finding (2026-12-15): decay batch arrives
        // oldest-first; the cap must pick the NEWEST inner thoughts, not
        // the oldest. Window 10, cap 0.30 → 3 slots, must be the three
        // most-recent inner thoughts.
        var pool = Enumerable.Range(0, 10)
            .Select(i => MakeRecord(MemoryType.InnerThought, occurredAt: BaseTime.AddHours(-i)))
            .ToList();

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.30));

        var innerThoughts = selected.Where(r => r.Type == MemoryType.InnerThought).ToList();
        innerThoughts.Should().HaveCount(3);
        // The three newest offsets are i=0, 1, 2 → OccurredAt 0h, -1h, -2h.
        var threshold = BaseTime.AddHours(-2.5);
        innerThoughts.Should().OnlyContain(r => r.OccurredAt > threshold);
    }

    [Fact]
    public void Expanded_OwnershipEvidence_SurvivesPerceptionFlood()
    {
        // PR #216 Devin finding D1 (Dec 16 2026): fresh-pool fetch can supply
        // up to 2 * window newer perceptions. Union-then-truncate by recency
        // would zero out generated thoughts. The arc extractor's prompt
        // requires [INNER]/[WORLD] evidence to establish Ani's ownership,
        // so an empty generated bucket starves it. Split-fill reserves the
        // generated-thought slots up front before filling the rest by
        // recency.
        var newTime = BaseTime;
        var oldTime = BaseTime.AddHours(-24);

        var pool = new List<MemoryRecord>();
        for (var i = 0; i < 20; i++)
            pool.Add(MakeRecord(MemoryType.Perception, occurredAt: newTime.AddMinutes(-i)));
        pool.Add(MakeRecord(MemoryType.InnerThought, occurredAt: oldTime));
        pool.Add(MakeRecord(MemoryType.InnerThought, occurredAt: oldTime.AddMinutes(-1)));
        pool.Add(MakeRecord(MemoryType.InnerThought, occurredAt: oldTime.AddMinutes(-2)));

        // Window 10, cap 0.30 → floor(3) generated-thought slots. All 3 old
        // inner thoughts survive even when 20 newer perceptions compete; the
        // remaining 7 slots go to the newest perceptions.
        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.30));

        selected.Count(r => r.Type == MemoryType.InnerThought).Should().Be(3);
        selected.Count(r => r.Type == MemoryType.Perception).Should().Be(7);
        selected.Should().HaveCount(10);
    }

    [Fact]
    public void Expanded_FloorCap_DoesNotExceedConfiguredFraction()
    {
        // Issue #215 Devin finding (Dec 15 2026): the original Math.Ceiling
        // allowed the cap to be violated for non-integer products. Window 10
        // * cap 0.25 → floor=2 (20%), Ceiling=3 (30%). Pin floor behavior.
        var pool = Enumerable.Range(0, 10)
            .Select(_ => MakeRecord(MemoryType.InnerThought))
            .ToList();

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options(cap: 0.25));

        selected.Count.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public void Expanded_DeduplicatesById()
    {
        var shared = MakeRecord(MemoryType.Perception);
        var pool = new List<MemoryRecord> { shared, shared, shared };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 10, Options());

        selected.Should().HaveCount(1);
    }

    [Fact]
    public void Expanded_AnchoredFromSeparateParam_IsIncludedUncapped()
    {
        // Issue #215 Devin finding #1 (Dec 15 2026): anchored records arrive
        // via a separate parameter (GetAnchoredMemoriesAsync) because
        // GetDecayEligibleAsync excludes anchored tier. Anchors are never
        // subject to the InnerThought cap.
        var anchors = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
        };

        // Window 10, cap 0.30 → if these counted as capped InnerThought,
        // only 3 would select. All 4 anchored memories must be selected.
        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            Array.Empty<MemoryRecord>(), anchors, window: 10, Options(cap: 0.30));

        selected.Should().HaveCount(4);
    }

    [Fact]
    public void Expanded_RespectsWindowSize()
    {
        var pool = new List<MemoryRecord>();
        for (var i = 0; i < 20; i++) pool.Add(MakeRecord(MemoryType.Perception));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, NoAnchors, window: 5, Options());

        selected.Should().HaveCount(5);
    }

    [Fact]
    public void Expanded_EmptyPool_ReturnsEmpty()
    {
        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            Array.Empty<MemoryRecord>(), NoAnchors, window: 10, Options());
        selected.Should().BeEmpty();
    }

    [Fact]
    public void Expanded_NullAnchoredList_HandledAsEmpty()
    {
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.InnerThought),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, anchoredMemories: null!, window: 10, Options());

        selected.Should().Contain(r => r.Type == MemoryType.Perception);
    }

    [Fact]
    public void Expanded_IncludesEpisodic_WhenFlagOn()
    {
        // Issue #215 (2027-01-02) — outbound outreaches persist as Episodic
        // (OutreachPipeline.cs:432). They must flow into arc extraction so
        // Ani's own initiated communication shapes OngoingArcs, not just
        // her inner thoughts. Previously Episodic was silently dropped by
        // the selector.
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Episodic),
            MakeRecord(MemoryType.Episodic),
            MakeRecord(MemoryType.InnerThought),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            pool, NoAnchors, window: 10, Options(cap: 0.30));

        selected.Should().Contain(r => r.Type == MemoryType.Episodic);
    }

    [Fact]
    public void Expanded_EpisodicCountsAsNonGenerated_NotAgainstInnerThoughtCap()
    {
        // Issue #215 (2027-01-02) — Episodic is Ani's initiated communication
        // (or an inbound message from Mark), NOT a model-generated thought.
        // It must share the non-generated pool with Perceptions + Anchors,
        // not the InnerThought-capped bucket. Otherwise a conversation-heavy
        // day would push the cap-effective InnerThought share below its floor.
        var pool = new List<MemoryRecord>();
        for (var i = 0; i < 5; i++) pool.Add(MakeRecord(MemoryType.Episodic));
        for (var i = 0; i < 10; i++) pool.Add(MakeRecord(MemoryType.InnerThought));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            pool, NoAnchors, window: 10, Options(cap: 0.30));

        // InnerThought cap = floor(10 * 0.30) = 3 — must hold regardless of
        // Episodic presence. Non-generated slots (10 - 3 = 7) fill from
        // Episodic + Perceptions + Anchors by recency; here that's all 5
        // Episodic records plus 2 more slots unfilled.
        selected.Count(r => r.Type == MemoryType.InnerThought).Should().BeLessThanOrEqualTo(3);
        selected.Count(r => r.Type == MemoryType.Episodic).Should().Be(5);
    }

    [Fact]
    public void Legacy_FlagOff_ExcludesEpisodic()
    {
        // Flag OFF must restore InnerThought-only selection; Episodic
        // records are dropped alongside everything else that isn't
        // InnerThought. Protects legacy rollback behavior.
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Episodic),
            MakeRecord(MemoryType.Episodic),
            MakeRecord(MemoryType.InnerThought),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            pool, NoAnchors, window: 10, Options(expanded: false));

        selected.Should().OnlyContain(r => r.Type == MemoryType.InnerThought);
        selected.Should().HaveCount(1);
    }
}
