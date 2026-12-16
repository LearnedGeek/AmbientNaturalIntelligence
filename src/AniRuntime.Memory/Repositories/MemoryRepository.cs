using AniRuntime.Core.Models;
using AniRuntime.Memory.Entities;
using Microsoft.EntityFrameworkCore;

namespace AniRuntime.Memory.Repositories;

/// <summary>
/// Phase 2 (2026-05-17) — EF Core implementation of
/// <see cref="IMemoryRepository"/>. Takes a <see cref="AniDbContext"/> via
/// constructor so multiple repositories sharing the same context can
/// compose atomic operations (Unit of Work pattern).
///
/// All semantic-search loading paths exclude
/// <see cref="DecayTier.Compressed"/> per Phase 6 v1.2 — Compressed
/// records have been folded into reflection gists and are excluded from
/// retrieval but preserved for audit.
/// </summary>
public sealed class MemoryRepository : IMemoryRepository
{
    private readonly AniDbContext _db;

    public MemoryRepository(AniDbContext db) => _db = db;

    public void Add(MemoryEntity entity)    => _db.Memories.Add(entity);
    public void Update(MemoryEntity entity) => _db.Memories.Update(entity);
    public void Remove(MemoryEntity entity) => _db.Memories.Remove(entity);

    public Task<MemoryEntity?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Memories.FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task<IReadOnlyList<MemoryEntity>> GetByTypeAsync(
        MemoryType type, int limit, CancellationToken ct = default)
    {
        // G.0 closeout (PR #216 round 3, 2026-12-16): Validity='valid' filter
        // added so quarantined records cannot leak into the F-4 arc/person-
        // trope extractors (or any other consumer that calls GetByTypeAsync
        // without re-filtering). Missed by the original G.0 sweep in
        // GetRecentAsync / GetForSemanticSearchAsync (2026-06-11); see
        // GetRecentAsync for the full rationale.
        return await _db.Memories
            .Where(m => m.Type == type
                     && m.Tier != DecayTier.Compressed
                     && m.Validity == "valid")
            .OrderByDescending(m => m.OccurredAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetByTierAsync(
        DecayTier tier, int limit, CancellationToken ct = default)
    {
        // G.0 closeout (PR #216 round 3, 2026-12-16): Validity='valid' filter
        // added; see GetByTypeAsync above.
        return await _db.Memories
            .Where(m => m.Tier == tier && m.Validity == "valid")
            .OrderByDescending(m => m.OccurredAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetAnchoredAsync(CancellationToken ct = default)
    {
        // G.0 closeout (PR #216 round 3, 2026-12-16): Validity='valid' filter
        // added; see GetByTypeAsync above. Anchored tier should never carry
        // quarantined records in practice, but the filter here matches the
        // repository-wide invariant and guards against operator mistakes.
        return await _db.Memories
            .Where(m => m.Tier == DecayTier.Anchored && m.Validity == "valid")
            .OrderBy(m => m.OccurredAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetRecentAsync(int limit, CancellationToken ct = default)
    {
        // Mirrors the existing GetRecentAsync exclusion of reflection-source
        // records (prevents synthesis loops) AND v1.2 Compressed exclusion.
        //
        // G.0 (2026-06-11): Validity='valid' filter added so quarantined
        // fabrication records (Issue #62) cannot resurface through the
        // recent-memory retrieval path. Previously this method skipped the
        // filter that GetForSemanticSearchAsync already enforced, leaving
        // the empirical "imperfect vs preterite" Spanish-class phrase (5/24
        // quarantine) able to re-enter prompts via [INTERIOR] / RecentMemory
        // surfacing. See Issue #92 §G.0.
        return await _db.Memories
            .Where(m => (m.SourceName == null || m.SourceName != "reflection")
                     && m.Tier != DecayTier.Compressed
                     && m.Validity == "valid")
            .OrderByDescending(m => m.OccurredAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetForSemanticSearchAsync(CancellationToken ct = default)
    {
        // Issue #62: default-exclude records marked as walked-back confabulations
        // via Mark's `///tag` admin command. Records stay in the table for audit
        // / paper-figure comparison; this filter removes them from the retrieval
        // substrate so they don't re-launder into new compositions.
        return await _db.Memories
            .Where(m => m.Embedding != null
                     && m.Tier != DecayTier.Compressed
                     && m.Validity == "valid")
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetForSemanticSearchByTypeAsync(
        MemoryType type, CancellationToken ct = default)
    {
        // G.0 (2026-06-11): Validity='valid' filter added; see GetRecentAsync.
        return await _db.Memories
            .Where(m => m.Embedding != null && m.Type == type
                     && m.Tier != DecayTier.Compressed
                     && m.Validity == "valid")
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetForTierScopedSearchAsync(
        EpistemicTier provenance, CancellationToken ct = default)
    {
        // G.0 (2026-06-11): Validity='valid' filter added; see GetRecentAsync.
        return await _db.Memories
            .Where(m => m.Embedding != null && m.Provenance == provenance
                     && m.Tier != DecayTier.Compressed
                     && m.Validity == "valid")
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MemoryEntity>> GetCompressionCandidatesAsync(
        float importanceCeiling, int overFetch, CancellationToken ct = default)
    {
        // G.0 closeout (PR #216 round 5, 2026-12-16): Validity='valid' filter
        // added. This path feeds EfMemoryPersistenceService.GetDecayEligibleAsync,
        // which supplies ReflectionPhase.recentMemories — the primary substrate
        // the F-4 arc + person-trope extractors read. Without the filter,
        // quarantined records (Issue #62 walked-back confabulations) could
        // re-enter extractor substrate through this fourth door even after
        // the round-3 filters on GetByTypeAsync / GetByTierAsync / GetAnchoredAsync.
        // Side benefit: quarantined records no longer get compressed into
        // reflection gists, so their invalid content doesn't live on inside
        // a Compressed record indefinitely.
        return await _db.Memories
            .Where(m => m.Tier != DecayTier.Anchored
                     && m.Tier != DecayTier.Compressed
                     && (m.SourceName == null || m.SourceName != "character-seed")
                     && m.Importance < importanceCeiling
                     && m.Embedding != null
                     && m.Validity == "valid")
            .OrderBy(m => m.OccurredAt)
            .Take(overFetch)
            .ToListAsync(ct);
    }

    public async Task<int> MarkCompressedAsync(IEnumerable<Guid> ids, CancellationToken ct = default)
    {
        var idList = ids.ToList();
        if (idList.Count == 0) return 0;

        // ExecuteUpdate is the EF Core 7+ batched-update API. Translates to a
        // single UPDATE statement with WHERE id IN (...) AND tier NOT IN
        // ('Anchored','Compressed'). The per-source-tolerant guard from
        // the legacy MarkCompressedAsync is preserved.
        return await _db.Memories
            .Where(m => idList.Contains(m.Id)
                     && m.Tier != DecayTier.Anchored
                     && m.Tier != DecayTier.Compressed)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(m => m.Tier, _ => DecayTier.Compressed), ct);
    }
}
