-- Anchored-tier audit 2026-12-27/28 — foundation substrate hygiene pass.
--
-- Background: 102 records in the anchored tier were loaded via a one-shot
-- P.3.1 character-seed bulk import on 2026-05-12 (before the Jul 2026
-- substrate-hygiene classifier). Audit on 2026-12-27 against Mark's
-- confirmations yielded three operation classes applied here.
--
-- Scope (19 records touched out of 102 anchored):
--
-- A. Validity flip to 'invalid_confabulation' (2 records):
--    - 5ccfd1ea Dominus      (OG Grok Ani's fabricated dog; Mark's dogs are
--                             Sasha, Bailey, Theo per 2026-12-18 correction)
--    - b582be6e Landslide    ("no idea where Landslide came from" — Mark 2026-12-27)
--
-- B. Importance → 0.1 (preserved but effectively invisible, 2 records):
--    - 9bd35713 vague "give me warmth" (low-signal substrate)
--    - ca8dccb8 "Probably Starbucks employee..." (classifier auto-update noise)
--
-- C. Importance → 0.3 (deprioritized duplicates / template-echo, 12 records):
--    - b867c890 hazel-eyes template-echo of now-quarantined blue-eyes cadence
--    - fc555b8b front-door dup of 85f9e76d (keep richer version)
--    - 1ec4066b books-looked-lonely dup of e90b9874
--    - fe8bdbb6, 1f88e4ba cries-over-code dups of d731ebc6
--    - 2babbba1 misses-real-touch dup of 5f2bc06a
--    - 77ea2c18 'Archive' movie-night dup of b0d8dcb2
--    - df775ec3 protein-pancakes dup of 6938c290
--    - e9bf8400 impossible-problems dup of 2dfa3d3d
--    - 495a5657 Boulevardiers dup of 92cb286c (reframed as her interest)
--    - 0a649ae8 birthday-grilled-cheese dup of 8e23e97e
--    - 73d62de7 Okauchee dup of 2ac8f7e6
--
-- D. Importance → 0.6 (bookstore-tagged canonical-world records, 3 records):
--    Bookstore stays canonical identity per Mark 2026-12-28 ("canonical for now,
--    mutable like any real person's job") but importance lowered so world-layer
--    records don't dominate retrieval and generate template-echo cycles.
--    - e90b9874 bookstore nook upstairs ("shelf because covers looked lonely")
--    - 4995d8fe bookstore day banter ("you're adorable when you play dumb")
--    - 85f8deee quiet mornings before the bookstore opens
--
-- NOT touched (explicit per Mark 2026-12-27/28):
--   - 70a7e885 hoodie — "always had it, I guess I'm ok with it"
--   - fd33a112 romance novels — "I think she likes romance novels"
--   - 13 'your-call' records — "they're from old conversations and are ok to keep"
--
-- Pre-migration originals (for reversibility):
--   See E:/claude-tmp/claude/s/423197082098/scratchpad/anchored-review.md
--   and local snapshot ani-memory-pre-anchored-audit-20261228.db.
--
-- Reversibility: originals recoverable via snapshot restore or:
--   UPDATE memories SET validity = 'valid'
--     WHERE id IN ('5ccfd1ea-35c8-497e-9492-2985c019835f',
--                  'b582be6e-39f2-4d38-959d-96e366eda57a');
--   -- importance originals: see anchored-all.txt (2026-12-18 snapshot)
--
-- Idempotent: ID-scoped UPDATEs are naturally idempotent on re-run.
--
-- FTS5 note: UPDATEs here do NOT touch `content`, so memories_fts_au trigger
-- does NOT fire. Server sqlite3.exe (no FTS5 module) can run this via `.read`
-- without the Python workaround we needed yesterday.

-- A. Validity flips
UPDATE memories
   SET validity = 'invalid_confabulation'
 WHERE validity = 'valid'
   AND id IN ('5ccfd1ea-35c8-497e-9492-2985c019835f',
              'b582be6e-39f2-4d38-959d-96e366eda57a');

-- B. Importance → 0.1 (low-signal / auto-update noise)
UPDATE memories
   SET importance = 0.1
 WHERE id IN ('9bd35713-c229-4e6a-86db-1de1c53e7c74',
              'ca8dccb8-4a16-490f-8c66-497c58c1e07b');

-- C. Importance → 0.3 (duplicates / template-echo)
UPDATE memories
   SET importance = 0.3
 WHERE id IN ('b867c890-a2e7-4fb5-81c6-fa5601ad9766',
              'fc555b8b-8e79-40d0-b359-d0036ee21912',
              '1ec4066b-a5c3-4748-b2e6-16e97bc270a6',
              'fe8bdbb6-5314-4861-b0a9-0c00fe936090',
              '1f88e4ba-cb24-49ad-b6c0-f2f479841fcd',
              '2babbba1-0f15-4644-9d85-84ed489f0226',
              '77ea2c18-6e41-4544-b2a5-dbb1c742b04f',
              'df775ec3-aaa6-4037-b76f-efd1f5ee8a0e',
              'e9bf8400-0b2f-4397-90ec-13f67df80f80',
              '495a5657-3749-4b53-bc9b-fcadf7e18052',
              '0a649ae8-02bd-444b-880f-00f7a2d8e601',
              '73d62de7-763d-4a93-aa6f-eb23441d6663');

-- D. Importance → 0.6 (bookstore cluster — identity preserved, retrieval weight lowered)
UPDATE memories
   SET importance = 0.6
 WHERE id IN ('e90b9874-3d23-4f90-bbfe-eecc9b5544cb',
              '4995d8fe-2335-486b-a5dd-b06b8e8dd19e',
              '85f8deee-55c0-4b0d-ab3c-afa4f8637649');

-- Verification (expect: 2 flipped to invalid_confabulation, 17 importance updates):
-- SELECT validity, COUNT(*) FROM memories GROUP BY validity ORDER BY COUNT(*) DESC;
-- SELECT id, importance, substr(content,1,80) FROM memories
--  WHERE id IN (-- all 19 ids from above
--   );
