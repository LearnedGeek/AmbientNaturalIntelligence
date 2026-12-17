using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.Loops;
using FluentAssertions;

namespace AniRuntime.Tests;

/// <summary>
/// F-4 Phase 7 — pins the pure state mutations
/// <see cref="ReflectionPhase.ApplyArcMentions"/> and
/// <see cref="ReflectionPhase.ApplyArcStallAndCap"/>. These are the
/// shape of the lifecycle discipline (update vs create, completion,
/// stall transition, soft cap) without any Ollama hop.
/// </summary>
public class OngoingArcsMutationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    // ── ApplyArcMentions ───────────────────────────────────────────────────

    [Fact]
    public void ApplyMentions_EmptyList_NoChange()
    {
        var cs = new CharacterStateDoc();
        ReflectionPhase.ApplyArcMentions(cs, Array.Empty<ArcMention>(), Now)
            .Should().BeFalse();
        cs.OngoingArcs.Should().BeEmpty();
    }

    [Fact]
    public void ApplyMentions_NewArc_Created()
    {
        var cs = new CharacterStateDoc();
        var mentions = new[] { new ArcMention("the shelf", "almost done", null, false) };
        var changed = ReflectionPhase.ApplyArcMentions(cs, mentions, Now);
        changed.Should().BeTrue();
        cs.OngoingArcs.Should().ContainSingle();
        cs.OngoingArcs[0].Name.Should().Be("the shelf");
        cs.OngoingArcs[0].Summary.Should().Be("almost done");
        cs.OngoingArcs[0].StartedAt.Should().Be(Now);
        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Active);
    }

    [Fact]
    public void ApplyMentions_ExistingMatch_UpdatesLastTouchedAndSummary()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "shelf", Summary = "started", StartedAt = Now.AddDays(-3),
            LastTouchedAt = Now.AddDays(-3),
        });
        var mentions = new[] { new ArcMention("the shelf", "halfway", "shelf", false) };

        var changed = ReflectionPhase.ApplyArcMentions(cs, mentions, Now);

        changed.Should().BeTrue();
        cs.OngoingArcs.Should().ContainSingle("existing match should update, not create duplicate");
        cs.OngoingArcs[0].Summary.Should().Be("halfway");
        cs.OngoingArcs[0].LastTouchedAt.Should().Be(Now);
    }

    [Fact]
    public void ApplyMentions_NameMatchCaseInsensitive_UpdatesExisting()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState { Name = "Shelf", Summary = "started", LastTouchedAt = Now.AddDays(-2) });
        var mentions = new[] { new ArcMention("shelf", "progress", null, false) };
        var changed = ReflectionPhase.ApplyArcMentions(cs, mentions, Now);
        changed.Should().BeTrue();
        cs.OngoingArcs.Should().ContainSingle();
        cs.OngoingArcs[0].Summary.Should().Be("progress");
    }

    [Fact]
    public void ApplyMentions_CompletionOnExistingArc_StatusTransitions()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState { Name = "shelf", Status = ArcStatus.Active });
        var mentions = new[] { new ArcMention("shelf", "finished tonight", null, true) };

        ReflectionPhase.ApplyArcMentions(cs, mentions, Now);

        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Completed);
    }

    [Fact]
    public void ApplyMentions_CompletionOnUnknownArc_NotCreated()
    {
        // A completion-framed mention of an arc we've never seen is likely
        // a hallucination — don't create a new slot.
        var cs = new CharacterStateDoc();
        var mentions = new[] { new ArcMention("never-mentioned", "done!", null, true) };
        ReflectionPhase.ApplyArcMentions(cs, mentions, Now);
        cs.OngoingArcs.Should().BeEmpty();
    }

    [Fact]
    public void ApplyMentions_StalledArcReferenced_ResurrectsToActive()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "cookbook", Status = ArcStatus.Stalled,
            LastTouchedAt = Now.AddDays(-30),
        });
        var mentions = new[] { new ArcMention("cookbook", "picking it back up", null, false) };

        ReflectionPhase.ApplyArcMentions(cs, mentions, Now);

        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Active);
    }

    [Fact]
    public void ApplyMentions_EmptyName_Skipped()
    {
        var cs = new CharacterStateDoc();
        var mentions = new[]
        {
            new ArcMention("", "junk", null, false),
            new ArcMention("real-arc", "ok", null, false),
        };
        ReflectionPhase.ApplyArcMentions(cs, mentions, Now);
        cs.OngoingArcs.Should().ContainSingle();
    }

    // ── Issue #217: LastTouchedAt tracks evidence age, not wall clock ─────

    [Fact]
    public void ApplyMentions_StaleEvidenceMentionedRepeatedly_LastTouchedStaysAtEvidenceAge()
    {
        // Simulate a two-week-old thought re-entering the substrate for N cycles.
        // Pre-#217, LastTouchedAt bumped to each cycle's wall-clock now and the
        // arc never stalled. Post-#217, LastTouchedAt clamps to the substrate's
        // newest OccurredAt so the stall gate can eventually fire.
        var staleEvidenceAt = Now.AddDays(-14);
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "shelf", Status = ArcStatus.Active,
            LastTouchedAt = staleEvidenceAt,
        });
        var mentions = new[] { new ArcMention("shelf", "still at it", null, false) };

        // N cycles of the same stale evidence — the caller passes the
        // newest substrate OccurredAt each time, which doesn't move.
        for (var i = 0; i < 5; i++)
        {
            ReflectionPhase.ApplyArcMentions(cs, mentions, staleEvidenceAt);
        }

        cs.OngoingArcs[0].LastTouchedAt.Should().Be(staleEvidenceAt,
            "re-mention from stale substrate must not advance LastTouchedAt past evidence age");

        // Stall gate must now fire with wall-clock now against the preserved age.
        ReflectionPhase.ApplyArcStallAndCap(cs, Now, TimeSpan.FromDays(7), maxActive: 10);
        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Stalled,
            "with LastTouchedAt clamped to stale evidence, the stall threshold should trigger");
    }

    [Fact]
    public void ApplyMentions_FreshEvidence_LastTouchedAdvances()
    {
        var oldEvidenceAt   = Now.AddDays(-10);
        var freshEvidenceAt = Now.AddHours(-1);

        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "cookbook", Status = ArcStatus.Active,
            LastTouchedAt = oldEvidenceAt,
        });
        var mentions = new[] { new ArcMention("cookbook", "flipped through it today", null, false) };

        ReflectionPhase.ApplyArcMentions(cs, mentions, freshEvidenceAt);

        cs.OngoingArcs[0].LastTouchedAt.Should().Be(freshEvidenceAt,
            "fresh substrate evidence should advance LastTouchedAt");
    }

    [Fact]
    public void ApplyMentions_OlderEvidenceAfterNewer_LastTouchedDoesNotRegress()
    {
        // PR #224 Copilot review: if a later cycle's window happens to be
        // older than a previously-processed window, LastTouchedAt must not
        // move backwards. Option A in issue #217 is spelled max(existing,
        // evidence) for exactly this case.
        var newerAt = Now.AddHours(-1);
        var olderAt = Now.AddDays(-5);

        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "shelf", Status = ArcStatus.Active,
            LastTouchedAt = newerAt,
        });
        var mentions = new[] { new ArcMention("shelf", "still at it", null, false) };

        ReflectionPhase.ApplyArcMentions(cs, mentions, olderAt);

        cs.OngoingArcs[0].LastTouchedAt.Should().Be(newerAt,
            "a later window with older evidence must not regress LastTouchedAt");
    }

    [Fact]
    public void ApplyMentions_NewArc_StartedAtMatchesEvidence()
    {
        // StartedAt also clamps to evidence age — an arc that "began" with
        // a two-week-old thought shouldn't claim to have started now.
        var evidenceAt = Now.AddDays(-14);
        var cs = new CharacterStateDoc();
        var mentions = new[] { new ArcMention("new-thing", "noticed this", null, false) };

        ReflectionPhase.ApplyArcMentions(cs, mentions, evidenceAt);

        cs.OngoingArcs.Should().ContainSingle();
        cs.OngoingArcs[0].StartedAt.Should().Be(evidenceAt);
        cs.OngoingArcs[0].LastTouchedAt.Should().Be(evidenceAt);
    }

    // ── ApplyArcStallAndCap ────────────────────────────────────────────────

    [Fact]
    public void StallAndCap_ActiveArcBeyondThreshold_Stalls()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "stale", Status = ArcStatus.Active,
            LastTouchedAt = Now.AddDays(-30),
        });
        var changed = ReflectionPhase.ApplyArcStallAndCap(
            cs, Now, TimeSpan.FromDays(28), maxActive: 10);
        changed.Should().BeTrue();
        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Stalled);
    }

    [Fact]
    public void StallAndCap_RecentArc_StaysActive()
    {
        var cs = new CharacterStateDoc();
        cs.OngoingArcs.Add(new ArcState
        {
            Name = "fresh", Status = ArcStatus.Active,
            LastTouchedAt = Now.AddDays(-3),
        });
        var changed = ReflectionPhase.ApplyArcStallAndCap(
            cs, Now, TimeSpan.FromDays(28), maxActive: 10);
        changed.Should().BeFalse();
        cs.OngoingArcs[0].Status.Should().Be(ArcStatus.Active);
    }

    [Fact]
    public void StallAndCap_SoftCap_OldestActiveStalls()
    {
        var cs = new CharacterStateDoc();
        for (var i = 0; i < 5; i++)
        {
            cs.OngoingArcs.Add(new ArcState
            {
                Name = $"arc{i}", Status = ArcStatus.Active,
                LastTouchedAt = Now.AddDays(-i),
            });
        }
        // maxActive=3 — oldest 2 should stall
        var changed = ReflectionPhase.ApplyArcStallAndCap(
            cs, Now, TimeSpan.FromDays(28), maxActive: 3);
        changed.Should().BeTrue();
        cs.OngoingArcs.Count(a => a.Status == ArcStatus.Active).Should().Be(3);
        // The oldest-touched (arc4 at -4 days, arc3 at -3 days) stall first
        cs.OngoingArcs.First(a => a.Name == "arc4").Status.Should().Be(ArcStatus.Stalled);
        cs.OngoingArcs.First(a => a.Name == "arc3").Status.Should().Be(ArcStatus.Stalled);
    }
}
