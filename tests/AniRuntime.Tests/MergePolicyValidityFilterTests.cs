using AniRuntime.Core;
using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.Memory;
using AniRuntime.Memory.Entities;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AniRuntime.Tests;

/// <summary>
/// Issue #203 — pins the Validity='valid' invariant in
/// <see cref="EfMemoryMergePolicy"/>'s merge-candidate selection paths.
///
/// <para>
/// Without this filter, a new genuine inner thought whose embedding
/// matches a quarantined scaffold-echo row in the 50-record recency window
/// (similarity ≥ 0.85) would be nominated as a merge candidate. The
/// subsequent <c>MergeAsync</c> call overwrites the quarantined row's
/// content with the new thought's text WITHOUT clearing the quarantined
/// validity — the new thought is never inserted elsewhere, so it becomes
/// unretrievable: both-bots-flagged correctness regression that would
/// have shipped without this guard.
/// </para>
/// </summary>
public class MergePolicyValidityFilterTests
{
    private static SharedConnectionFactory InMemoryFactory()
    {
        var conn = new Microsoft.Data.Sqlite.SqliteConnection(
            $"DataSource=file:memdb-{Guid.NewGuid():N}?mode=memory&cache=shared");
        conn.Open();
        var options = new DbContextOptionsBuilder<AniDbContext>()
            .UseSqlite(conn)
            .Options;
        using (var seed = new AniDbContext(options))
        {
            seed.Database.EnsureCreated();
        }
        return new SharedConnectionFactory(conn, options);
    }

    private sealed class SharedConnectionFactory : IDbContextFactory<AniDbContext>, IDisposable
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;
        private readonly DbContextOptions<AniDbContext>          _options;
        public SharedConnectionFactory(Microsoft.Data.Sqlite.SqliteConnection conn, DbContextOptions<AniDbContext> options)
        {
            _conn = conn; _options = options;
        }
        public AniDbContext CreateDbContext() => new AniDbContext(_options);
        public Task<AniDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(new AniDbContext(_options));
        public void Dispose() => _conn.Dispose();
    }

    private sealed class NullAuditWriter : IMemoryAuditWriter
    {
        public Task WriteAsync(Guid memoryId, string action, string source,
            string? contentBefore, string? contentAfter, int? typeBefore, int? typeAfter,
            float? importanceBefore, float? importanceAfter, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static EfMemoryMergePolicy CreatePolicy(IDbContextFactory<AniDbContext> factory) =>
        new(factory, new NullAuditWriter(), Options.Create(new AniOptions()),
            NullLogger<EfMemoryMergePolicy>.Instance);

    private static MemoryEntity Seed(string content, string validity, float[] embedding) => new()
    {
        Id          = Guid.NewGuid(),
        Type        = MemoryType.InnerThought,
        Tier        = DecayTier.Standard,
        Provenance  = EpistemicTier.Interior,
        Content     = content,
        OccurredAt  = DateTimeOffset.UtcNow,
        Validity    = validity,
        Embedding   = embedding,
        Importance  = 0.5f,
    };

    [Fact]
    public async Task FindMergeCandidate_ExcludesQuarantinedRows()
    {
        using var factory = InMemoryFactory();
        var policy = CreatePolicy(factory);

        var embedding = new float[] { 0.5f, 0.5f, 0.5f };

        // Quarantined scaffold-echo row with an embedding a fresh thought would match.
        var quarantined = Seed("[Your current mood is: a quiet ache about Mark...]",
            "invalid_scaffold_echo", embedding);

        await using (var seed = await factory.CreateDbContextAsync())
        {
            seed.Memories.Add(quarantined);
            await seed.SaveChangesAsync();
        }

        var newThought = new MemoryRecord
        {
            Id         = Guid.NewGuid(),
            Type       = MemoryType.InnerThought,
            Content    = "I keep thinking about Mark today, a small ache I don't know what to do with.",
            Embedding  = embedding,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        var candidate = await policy.FindMergeCandidateAsync(newThought);

        candidate.Should().BeNull(
            "quarantined rows must not be selected as merge targets — otherwise MergeAsync "
            + "overwrites the quarantined content with the new thought and the new thought "
            + "becomes unretrievable (validity stays non-valid). Issue #203.");
    }

    [Fact]
    public async Task FindMergeCandidate_SelectsValidRowsNormally()
    {
        // Negative control: with ONLY a valid row present at the same embedding,
        // the candidate IS selected. Proves the filter is scoped to validity, not
        // a global disable.
        using var factory = InMemoryFactory();
        var policy = CreatePolicy(factory);

        var embedding = new float[] { 0.5f, 0.5f, 0.5f };
        var valid = Seed("I miss Mark today.", "valid", embedding);

        await using (var seed = await factory.CreateDbContextAsync())
        {
            seed.Memories.Add(valid);
            await seed.SaveChangesAsync();
        }

        var newThought = new MemoryRecord
        {
            Id         = Guid.NewGuid(),
            Type       = MemoryType.InnerThought,
            Content    = "Been missing Mark a lot today.",
            Embedding  = embedding,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        var candidate = await policy.FindMergeCandidateAsync(newThought);

        candidate.Should().NotBeNull("valid rows at merge similarity remain mergeable");
        candidate!.ExistingId.Should().Be(valid.Id);
    }

    [Fact]
    public async Task IsRumination_ExcludesQuarantinedRows()
    {
        // 3 quarantined rows at near-identical embedding would normally
        // cluster at similarity ≥ 0.75 and trip the rumination guard
        // (cluster-min-size = 3). With the Validity=='valid' filter,
        // they are excluded from the recency window and a fresh thought
        // at the same embedding is NOT flagged as rumination.
        using var factory = InMemoryFactory();
        var policy = CreatePolicy(factory);

        var embedding = new float[] { 1.0f, 0.0f, 0.0f };

        await using (var seed = await factory.CreateDbContextAsync())
        {
            for (int i = 0; i < 3; i++)
            {
                seed.Memories.Add(Seed(
                    $"[Your current mood is: quiet ache #{i}]",
                    "invalid_scaffold_echo", embedding));
            }
            await seed.SaveChangesAsync();
        }

        var newThought = new MemoryRecord
        {
            Id         = Guid.NewGuid(),
            Type       = MemoryType.InnerThought,
            Content    = "A fresh, unrelated thought that happens to align with scaffold embeddings.",
            Embedding  = embedding,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        var isRumination = await policy.IsRuminationAsync(newThought);

        isRumination.Should().BeFalse(
            "quarantined scaffold-echo rows must not count toward the rumination cluster — "
            + "otherwise a genuine new thought gets dropped as repetition of quarantined content. Issue #203.");
    }

    [Fact]
    public async Task IsRumination_FlagsClusterOfValidRows()
    {
        // Negative control: 3 valid rows at matching embedding DO trip rumination.
        // Proves the filter is validity-scoped, not a global disable.
        using var factory = InMemoryFactory();
        var policy = CreatePolicy(factory);

        var embedding = new float[] { 1.0f, 0.0f, 0.0f };

        await using (var seed = await factory.CreateDbContextAsync())
        {
            for (int i = 0; i < 3; i++)
            {
                seed.Memories.Add(Seed($"thought {i}", "valid", embedding));
            }
            await seed.SaveChangesAsync();
        }

        var newThought = new MemoryRecord
        {
            Id         = Guid.NewGuid(),
            Type       = MemoryType.InnerThought,
            Content    = "another thought at the same embedding",
            Embedding  = embedding,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        var isRumination = await policy.IsRuminationAsync(newThought);

        isRumination.Should().BeTrue("valid clusters still trigger the rumination guard");
    }

    [Fact]
    public async Task FindExactContentDuplicate_ExcludesQuarantinedRows()
    {
        // If a new valid thought's exact content string matches a quarantined
        // row, the pre-filter would return the quarantined id and SaveAsync
        // would skip-insert — silently dropping the new valid thought entirely.
        using var factory = InMemoryFactory();
        var policy = CreatePolicy(factory);

        var sharedContent = "I keep circling back to that afternoon.";
        var quarantined = Seed(sharedContent, "invalid_scaffold_echo",
            new float[] { 0.1f, 0.2f, 0.3f });

        await using (var seed = await factory.CreateDbContextAsync())
        {
            seed.Memories.Add(quarantined);
            await seed.SaveChangesAsync();
        }

        var newThought = new MemoryRecord
        {
            Id         = Guid.NewGuid(),
            Type       = MemoryType.InnerThought,
            Content    = sharedContent,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        var duplicateId = await policy.FindExactContentDuplicateAsync(newThought);

        duplicateId.Should().BeNull(
            "exact-content match against a quarantined row must not short-circuit insert — "
            + "would orphan the new valid thought.");
    }
}
