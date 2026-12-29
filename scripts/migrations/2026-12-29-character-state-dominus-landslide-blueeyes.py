#!/usr/bin/env python3
"""
Companion to 2026-12-28-anchored-tier-audit.sql — removes three entries from
the persisted `character_state.json` blob so BuildCharacterSeedFacts does not
resurrect quarantined records on service restart.

⚠️  STOP THE ANI SERVICE BEFORE RUNNING AGAINST A LIVE DB, OR RUN AGAINST A
    SNAPSHOT. ReflectionPhase.cs:652-656 saves the whole character_state
    document after mutating it; a cycle that loaded the pre-patch state and
    saves AFTER this script's write would silently overwrite the patch.

    Original 2026-12-29 live run succeeded because no cycle happened to be
    in the save window — verified post-hoc by querying prod 3+ hours later
    (entries still absent). Do NOT rely on that empirical luck for future
    runs.

Background
----------
On 2026-12-28 we flipped two anchored-tier records to invalid_confabulation
(5ccfd1ea Dominus, b582be6e Landslide) and other dedup/template moves. Devin
flagged on PR #231 that Program.cs:780-802 BuildCharacterSeedFacts reads the
persisted character_state at startup and backfills any "missing" facts as
new valid CharacterSeed records. Because GetByTypeAsync and
FindExactContentDuplicateAsync both filter Validity == 'valid', quarantined
rows are invisible to the dedup check — so on restart the service would
write new valid copies, silently undoing the quarantine.

Scope broader than Devin flagged: #49 Blue eyes (quarantined 2026-12-18) is
also at resurrection risk from the same backfill path.

Entries removed (substring match, case-sensitive):
  - FamilyContext:     "Dominus — my dog. He barks at horror movies and steals socks"
  - CanonicalContacts: "Dominus"
  - Interests:         "Spinning alone in the kitchen to Fleetwood Mac's 'Landslide'"
  - learnedAboutMark:  "Blue eyes — the kind that make me want to paint walls to match"

Pre-run snapshot already exists:
  C:/dev/ani-data/ani-memory-pre-anchored-audit-20261228.db

Usage
-----
  python 2026-12-29-character-state-dominus-landslide-blueeyes.py <db_path>

Idempotent: substring-based removal is naturally idempotent on re-run.
Reversibility: restore from snapshot, or re-apply character-seed.json via a
future backfill step (but NOTE: character-seed.json has also been scrubbed
in PR #231, so the authoritative source is now the pre-PR seed file).
"""
import json
import sqlite3
import sys


DOMINUS_FAMILY = "Dominus — my dog. He barks at horror movies and steals socks"
DOMINUS_CONTACT = "Dominus"
LANDSLIDE_SUBSTR = "Fleetwood Mac's 'Landslide'"
BLUE_EYES_SUBSTR = "Blue eyes — the kind that make me want to paint walls to match"


def remove_by_substring(arr, substring):
    """Return (new_array, removed_items) — items whose string repr contains substring are dropped."""
    kept = []
    removed = []
    for item in arr:
        if isinstance(item, str) and substring in item:
            removed.append(item)
        else:
            kept.append(item)
    return kept, removed


def remove_exact(arr, value):
    """Return (new_array, removed_items) — items equal to value are dropped."""
    kept = [x for x in arr if x != value]
    removed = [x for x in arr if x == value]
    return kept, removed


def patch(db_path):
    conn = sqlite3.connect(db_path)
    conn.row_factory = sqlite3.Row
    try:
        row = conn.execute("SELECT json FROM character_state WHERE id = 1").fetchone()
        if row is None:
            print("ERROR: no row at character_state.id=1", file=sys.stderr)
            return 1

        state = json.loads(row["json"])

        # Keys in persisted JSON use mixed casing; the dumped charState confirms:
        #   FamilyContext, CanonicalContacts, Interests (PascalCase)
        #   learnedAboutMark (camelCase)
        changes = []

        if "FamilyContext" in state:
            state["FamilyContext"], removed = remove_by_substring(
                state["FamilyContext"], DOMINUS_FAMILY
            )
            for r in removed:
                changes.append(f"  FamilyContext  REMOVED: {r!r}")

        if "CanonicalContacts" in state:
            state["CanonicalContacts"], removed = remove_exact(
                state["CanonicalContacts"], DOMINUS_CONTACT
            )
            for r in removed:
                changes.append(f"  CanonicalContacts REMOVED: {r!r}")

        if "Interests" in state:
            state["Interests"], removed = remove_by_substring(
                state["Interests"], LANDSLIDE_SUBSTR
            )
            for r in removed:
                changes.append(f"  Interests      REMOVED: {r!r}")

        if "learnedAboutMark" in state:
            state["learnedAboutMark"], removed = remove_by_substring(
                state["learnedAboutMark"], BLUE_EYES_SUBSTR
            )
            for r in removed:
                changes.append(f"  learnedAboutMark REMOVED: {r!r}")

        if not changes:
            print("No matching entries found — already clean (idempotent).")
            return 0

        new_json = json.dumps(state, ensure_ascii=False)
        conn.execute("UPDATE character_state SET json = ? WHERE id = 1", (new_json,))
        conn.commit()

        print(f"Patched {db_path}")
        for c in changes:
            print(c)
        return 0
    finally:
        conn.close()


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print("Usage: python 2026-12-29-character-state-dominus-landslide-blueeyes.py <db_path>",
              file=sys.stderr)
        sys.exit(2)
    sys.exit(patch(sys.argv[1]))
