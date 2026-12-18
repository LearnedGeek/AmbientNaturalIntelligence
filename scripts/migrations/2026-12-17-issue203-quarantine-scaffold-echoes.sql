-- Issue #203 — quarantine prompt-scaffold echo records in the `memories` table.
--
-- Background: the inner-thought generator periodically returned the literal
-- mood/body-sense prompt scaffolding instead of a real thought. Those records
-- were persisted into the retrieval substrate and flowed back into subsequent
-- composer prompts as "prior thoughts," forming a self-reinforcing contamination
-- loop. Generation-side fixes shipped in PR #205 (parenthetical rewrite,
-- 2026-11-08) and PR #206 (scaffold moved from USER to SYSTEM, 2026-11-20).
-- Those fixes reduced the leak rate from ~20/month to 1 since 2026-11-20.
--
-- This script addresses the AC item that remained after the generation fixes:
-- remediating existing contaminated records so retrieval excludes them. Mirrors
-- the `validity` convention established in Issue #62 (`invalid_confabulation`)
-- and Issue #47 J.5h (`invalid_fabrication` on closed_conversation_records).
-- Records are PRESERVED (not deleted) for Paper 2 reproducibility.
--
-- Scope (empirical, snapshot 2026-12-17 20:12 CT, case-sensitive LIKE):
--   allcaps_header      28 records   2026-08-25 → 2026-11-09
--   directive_naturally 29 records   2026-06-29 → 2026-11-09
--   paren_scaffold      13 records   2026-11-09 → 2026-11-19
--   directive_fragment  12 records   2026-07-24 → 2026-11-04
--   allcaps_body         7 records   2026-08-27 → 2026-11-04
--   bracket_is_form      1 record    2026-11-10  (Copilot round 1)
--   current_memory_pfx   1 record    2026-11-14  (Copilot round 1)
--   bracket_scaffold     1 record    2026-12-12
--   total (deduped)     90 records
--
-- Signatures are case-sensitive (SQLite PRAGMA case_sensitive_like = ON) so
-- genuine inner thoughts that happen to use "Your current mood is …" as
-- stylistic language remain untouched (verified: 2026-12-12 15:28 real inner
-- thought starting with "Your current mood is heavier today" stays `valid`).
--
-- Idempotent: the `validity = 'valid'` guard ensures re-running affects zero
-- additional rows after first execution.
--
-- Reversible: UPDATE memories SET validity = 'valid' WHERE validity = 'invalid_scaffold_echo';
--
-- Pre-run snapshot: C:\dev\ani-data\backups\ani-memory-pre-issue203-20261217.db
-- (take this before running on prod).

PRAGMA case_sensitive_like = ON;

UPDATE memories
   SET validity = 'invalid_scaffold_echo'
 WHERE validity = 'valid'
   AND (content LIKE 'YOUR CURRENT MOOD%'
     OR content LIKE '[Your current mood:%'
     OR content LIKE '[Your current mood is:%'
     OR content LIKE '(Your current mood:%'
     OR content LIKE 'current memory: (Your current mood:%'
     OR content LIKE 'Let this color%'
     OR content LIKE '%YOUR CURRENT BODY-SENSE%'
     OR content LIKE '%color your message naturally%');

-- Verification (expect 90 after first run, idempotent on re-run):
-- SELECT validity, COUNT(*) FROM memories GROUP BY validity ORDER BY COUNT(*) DESC;
