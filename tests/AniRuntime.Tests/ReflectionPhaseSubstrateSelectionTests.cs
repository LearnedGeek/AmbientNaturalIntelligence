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
    private static MemoryRecord MakeRecord(
        MemoryType type,
        DecayTier tier = DecayTier.Standard,
        string? sourceName = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Type = type,
            DecayTier = tier,
            SourceName = sourceName,
            Content = "test",
            OccurredAt = DateTimeOffset.UtcNow,
        };

    private static AniOptions Options(bool expanded = true, double cap = 0.30)
        => new()
        {
            OngoingArcsExtractorSubstrateExpanded = expanded,
            ArcExtractorInnerThoughtShareCap      = cap,
        };

    [Fact]
    public void Legacy_FlagOff_SelectsOnlyInnerThought()
    {
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.InnerThought),
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.Semantic, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought),
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options(expanded: false));

        selected.Should().HaveCount(2);
        selected.Should().OnlyContain(r => r.Type == MemoryType.InnerThought);
    }

    [Fact]
    public void Expanded_WithOnlyInnerThoughts_RespectsCap()
    {
        // 10 inner thoughts, window=10, cap=0.30 → max 3 inner thoughts selected.
        var pool = Enumerable.Range(0, 10)
            .Select(_ => MakeRecord(MemoryType.InnerThought))
            .ToList();

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options(cap: 0.30));

        selected.Count.Should().BeLessThanOrEqualTo(3);
        selected.Should().OnlyContain(r => r.Type == MemoryType.InnerThought);
    }

    [Fact]
    public void Expanded_IncludesPerceptionsAnchorsAndWorldExperience_Uncapped()
    {
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.Perception),
            MakeRecord(MemoryType.Semantic, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience),
            MakeRecord(MemoryType.InnerThought, sourceName: SourceNames.WorldExperience),
            MakeRecord(MemoryType.InnerThought), // one non-world InnerThought
        };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options(cap: 0.30));

        selected.Should().Contain(r => r.Type == MemoryType.Perception);
        selected.Should().Contain(r => r.DecayTier == DecayTier.Anchored);
        selected.Should().Contain(r => r.SourceName == SourceNames.WorldExperience);
    }

    [Fact]
    public void Expanded_CapsNonWorldInnerThoughtShareAtConfiguredFraction()
    {
        // 2 perceptions + 10 non-world inner thoughts. Window 10, cap 0.30 →
        // at most ceil(10 * 0.3) = 3 inner thoughts, plus all 2 perceptions.
        var pool = new List<MemoryRecord>();
        pool.Add(MakeRecord(MemoryType.Perception));
        pool.Add(MakeRecord(MemoryType.Perception));
        for (var i = 0; i < 10; i++) pool.Add(MakeRecord(MemoryType.InnerThought));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options(cap: 0.30));

        var innerThoughtCount = selected
            .Count(r => r.Type == MemoryType.InnerThought
                     && r.SourceName != SourceNames.WorldExperience
                     && r.DecayTier != DecayTier.Anchored);
        innerThoughtCount.Should().BeLessThanOrEqualTo(3);
    }

    [Fact]
    public void Expanded_DeduplicatesById()
    {
        var shared = MakeRecord(MemoryType.Perception);
        var pool = new List<MemoryRecord> { shared, shared, shared };

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options());

        selected.Should().HaveCount(1);
    }

    [Fact]
    public void Expanded_AnchoredPrecedenceOverInnerThought()
    {
        // An anchored InnerThought goes through the Anchored branch, not
        // the capped InnerThought branch — foundation seeds are not the
        // amplification path we're throttling.
        var pool = new List<MemoryRecord>
        {
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
            MakeRecord(MemoryType.InnerThought, tier: DecayTier.Anchored),
        };

        // Window 10, cap 0.30 → if these were counted as capped InnerThought,
        // only 3 would select. But they should be treated as anchored.
        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 10, Options(cap: 0.30));

        selected.Should().HaveCount(4);
    }

    [Fact]
    public void Expanded_RespectsWindowSize()
    {
        var pool = new List<MemoryRecord>();
        for (var i = 0; i < 20; i++) pool.Add(MakeRecord(MemoryType.Perception));

        var selected = ReflectionPhase.SelectArcExtractorSubstrate(pool, window: 5, Options());

        selected.Should().HaveCount(5);
    }

    [Fact]
    public void Expanded_EmptyPool_ReturnsEmpty()
    {
        var selected = ReflectionPhase.SelectArcExtractorSubstrate(
            Array.Empty<MemoryRecord>(), window: 10, Options());
        selected.Should().BeEmpty();
    }
}
