-- Quarantine historical InnerThought records echoing Mark-rejected fabrications.
--
-- Background
-- ----------
-- PR #231 (2026-12-28/29) quarantined three anchored-tier fabrications
-- (Dominus, Landslide, Blue-eyes) at their roots (character-seed.json and
-- persisted character_state), but the HISTORICAL inner-thought corpus had
-- already absorbed hundreds of references to these fabrications. Those
-- InnerThought records are own-output substrate — pulled back into retrieval
-- on future cycles, where they self-reinforce (Ani generates new thoughts
-- referencing "what happened with Dominus in your previous inner thoughts").
--
-- Empirical evidence (2026-12-29 snapshot postdeploy.db, 19,835 valid
-- InnerThought records):
--   - Dec 21-27 pre-migration: 30.4% of inner-thoughts hit at least one
--     template-echo pattern (bookstore 22.1%, dominus 9.3%, others <2%)
--   - 20:54 UTC today, AFTER character_state patch: a new inner-thought
--     surfaced "what happened with Lila and Dominus in your previous inner
--     thoughts" — direct evidence of own-output self-reinforcement
--
-- Scope (empirical, snapshot 2026-12-29 postdeploy):
--   dominus              324 records (matches "%dominus%" LOWER)
--   landslide/fleetwood   25 records (matches "%landslide%" OR "%fleetwood%" LOWER)
--   blue eyes / paint walls 12 records
--   -------------------------------
--   total (deduped)      359 records (1.81% of InnerThought corpus)
--
-- Tier breakdown:
--   Standard (live retrieval):   73 records  ← immediate retrieval impact
--   Compressed (already gist-folded): 286 records ← audit-only cleanup
--
-- Scope does NOT include:
--   - Bookstore (22% of thoughts) — Mark explicitly kept bookstore as
--     canonical identity ("mutable like any real person's job"). Only the
--     anchored-tier importance was downweighted in PR #231.
--   - Mark's real-life items (jeep, okauchee, grilled cheese, cries over
--     code, etc.) — these are Ani thinking ABOUT Mark, not fabrications.
--     Downweighted via PR #231 anchored-tier importance adjustment.
--   - Hazel green (Ani's own eye color) — canonical, not a fabrication.
--
-- Sample verification (manual spot-check of 10 dominus matches on
-- 2026-12-29): all 10 were the fabricated-dog references. Zero false
-- positives from Latin "dominus" meaning "lord/master" in book quotes or
-- songs. Same spot-check on "paint walls to match my eyes" patterns: all
-- are the fabrication echo.
--
-- Idempotent: the `validity = 'valid'` guard short-circuits re-runs.
--
-- Reversible:
--   UPDATE memories SET validity = 'valid'
--     WHERE type = 4 AND validity = 'invalid_confabulation'
--       AND (LOWER(content) LIKE '%dominus%'
--            OR LOWER(content) LIKE '%landslide%'
--            OR LOWER(content) LIKE '%fleetwood%'
--            OR LOWER(content) LIKE '%blue eyes%'
--            OR LOWER(content) LIKE '%paint walls%');
--
-- FTS5 safety: UPDATEs touch only `validity`, not `content`. The
-- memories_fts_au trigger fires on `AFTER UPDATE OF content`, so this
-- migration does NOT touch the FTS5 index. Server sqlite3.exe (no FTS5
-- module) can run this via `.read` directly.
--
-- Pre-run snapshot: C:/dev/ani-data/ani-memory-snap-20261229-postdeploy.db
-- (already taken at 17:32 CT for the rate-analysis snapshot).

UPDATE memories
   SET validity = 'invalid_confabulation'
 WHERE type = 4                               -- MemoryType.InnerThought
   AND validity = 'valid'
   AND (LOWER(content) LIKE '%dominus%'
        OR LOWER(content) LIKE '%landslide%'
        OR LOWER(content) LIKE '%fleetwood%'
        OR LOWER(content) LIKE '%blue eyes%'
        OR LOWER(content) LIKE '%paint walls%');

-- Verification (expected: +359 invalid_confabulation rows, -359 valid):
--   SELECT validity, COUNT(*) FROM memories GROUP BY validity ORDER BY COUNT(*) DESC;
--   SELECT COUNT(*) FROM memories WHERE type = 4 AND validity = 'valid'
--      AND (LOWER(content) LIKE '%dominus%'
--           OR LOWER(content) LIKE '%landslide%'
--           OR LOWER(content) LIKE '%fleetwood%'
--           OR LOWER(content) LIKE '%blue eyes%'
--           OR LOWER(content) LIKE '%paint walls%');
--   -- second query should return 0 after run.
