# Character store reconciliation: legacy JSON vs SQLite (Phase 1-4, step 3)

This note records the read-only investigation requested after the Phase 1-3 audit, covering the
`ws-saved` and `ws-tester` legacy saves. **Nothing was overwritten, merged or deleted**: the JSON originals, the
migration backups (`Chars.dev.backup.*`) and the SQLite rows are all kept as they are. This document describes the
differences and the manual procedure an operator can use if they decide which side to keep.

## 1. Data inspected

| Item | Location (server working directory) | Identity |
| --- | --- | --- |
| Legacy JSON (original) | `Chars.dev/ws-saved.json`, `Chars.dev/ws-tester.json` | SHA-256 below; mtime `2026-12-16T22:40:08.834Z` |
| Migration backups | `Chars.dev.backup.20261216T223941Z/`, `Chars.dev.backup.20261216T223955Z/` | byte-identical copies kept by `LegacyCharacterMigrator` |
| SQLite store | `Data/arcania.dev.db` (schema v2 at the time of inspection) | `characters.legacy_network_id = 'ws-saved' / 'ws-tester'` |

Both database rows are step-2 migration rows inserted by the migrator at `2026-12-16T22:39:41Z`
(`created_at_utc = updated_at_utc`, `last_played_at_utc = NULL`), i.e. registered from the JSON files as they were at
that moment. The JSON files carry an mtime 27 seconds later (`22:40:08.834Z`), which is when the pre-Phase-1-3 live
verification run rewrote them. The evidence only establishes that ordering; it does **not** declare either side
authoritative.

Comparison tool (read-only, opens SQLite with `mode=ro&immutable=1`):

```sh
python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev
python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev --name ws-saved --json
```

## 2. `ws-saved`

- **Database row**: `character_id = c82d3e2f36f94f7ab84457b20bae91a4`, `account_id = NULL`, `is_legacy_unclaimed = 1`
  (unclaimed legacy character — no login can read or save it), `character_name = 'SavedHero'`.
- **Name**: JSON `CharacterName = "SavedHero"`, DB `state_json.CharacterName = "SavedHero"`, `character_name = "SavedHero"` — identical.
- **Status**: unclaimed in both; the JSON file has no ownership field. Neither side is reachable through an account.
- **Modified time**: JSON mtime `2026-12-16T22:40:08.834Z`; DB `created_at_utc = updated_at_utc = 2026-12-16T22:39:41.9753359Z`,
  `last_played_at_utc = NULL` (27 s newer JSON).
- **Bytes**: both 1659 bytes; SHA-256 JSON `42bf6d903637e0ae47a2acf9ae0e57247a32702fdc36ac004cc5042c045a4609`,
  DB `9fbc2a171d4e378ab8cb15a5eac7d52decc6712d7d51410a0ed33ef47e83888c`.
- **Field differences (6)** — all other fields (world, position, stats, appearance, bag, equipment slots/item ids) match:

| Field | JSON | SQLite `state_json` |
| --- | --- | --- |
| `EquippedItems[0].Item.ItemUid` (slot `weapon`) | 5479805956676422530 | 5134502146197528313 |
| `EquippedItems[1].Item.ItemUid` (slot `armor`) | 4800239902395866655 | 5534994429084837776 |
| `EquippedItems[2].Item.ItemUid` (slot `hauberk`) | 5121149228932679704 | 5154356604669206566 |
| `EquippedItems[3].Item.ItemUid` (slot `leggings`) | 4705762099096134796 | 5760775525115500955 |
| `EquippedItems[4].Item.ItemUid` (slot `helmet`) | 4704838598736437058 | 5077732734858725891 |
| `EquippedItems[5].Item.ItemUid` (slot `cape`) | 4914093376245144183 | 5014150828757084040 |

Only the six per-item unique ids differ; the equipped item ids (1, 8, 10, 13, 15, 23) and slots are the same. The
difference is consistent with two separate live-test sessions that each generated fresh `ItemUid`s.

## 3. `ws-tester`

- **Database row**: `character_id = 143016975a9a4336a7741a632b33bd35`, `account_id = NULL`, `is_legacy_unclaimed = 1`
  (unclaimed legacy character), `character_name = 'WSTester'`.
- **Name**: JSON `"WSTester"`, DB `state.CharacterName = "WSTester"`, `character_name = "WSTester"` — identical.
- **Status**: unclaimed in both.
- **Modified time**: JSON mtime `2026-12-16T22:40:08.834Z`; DB `created_at_utc = updated_at_utc = 2026-12-16T22:39:41.9939270Z`,
  `last_played_at_utc = NULL`.
- **Bytes**: both 1658 bytes; SHA-256 JSON `0dd9993024f6aec89bd454d91c32bbbf72d7d0c7515aedfd2bece1e04b45a91e`,
  DB `ec13fca465b103b8c5581a1da04d6e44e01bd8e777ca327e155453750e2fceec`.
- **Field differences (3)**:

| Field | JSON | SQLite `state_json` |
| --- | --- | --- |
| `X` | 152 | 151 |
| `Y` | 149 | 150 |
| `FacingDirection` | 1 | 2 |

Position and facing differ by one cell / one direction; everything else (stats, equipment including all
`ItemUid`s, bag) matches.

## 4. Other files in the same directory (context only)

| Legacy name | JSON vs SQLite | Notes |
| --- | --- | --- |
| `ws-saved2` | identical (76 bytes, SHA-256 match) | unclaimed, duplicate display name `SavedHero` (allowed for unclaimed rows) |
| `ws-rename` | identical (1660 bytes) | unclaimed; JSON mtime is newer than DB row, content equal |
| `ws-p12` | identical (1657 bytes) | unclaimed |
| `ws-gm`, `ws-normal` | JSON files exist, no DB row in `arcania-mobile`'s `Data/arcania.dev.db` | they were registered in the Phase 1-3 verification copy's DB (`p13-verify`) instead; not part of this investigation |

## 5. Why nothing was changed automatically

- Deciding "JSON is newer, so it wins" or the reverse is a data-ownership decision for a person, not a startup routine
  (the same rule Phases 1-2/1-3 already apply to unclaimed legacy rows).
- Both rows are **unclaimed** (`account_id = NULL`). No account-scoped query can read or overwrite them, so leaving
  both sides untouched has no effect on live logins or gameplay.
- The Phase 1-3 `CharacterStoreAudit` (run on every server start) continues to report this drift read-only; it never
  writes to either side.
- No code path writes to `Chars.dev/*.json` any more (Phase 1-3 removed JSON read/write from the server); the files
  stay only for recovery and comparison.

## 6. Manual reconciliation procedure (operator decision)

Run only after deciding **which side is authoritative for that character**. Every step keeps a hash-verified backup
first; all SQL runs in one transaction with an explicit rollback point.

### 6.1 Back up both sides (always first)

```sh
cd multiplayer/server
mkdir -p /var/backups/arcania-reconcile-$(date -u +%Y%m%dT%H%M%SZ)
cp -a Chars.dev Data /var/backups/arcania-reconcile-*/
sha256sum Chars.dev/ws-saved.json Chars.dev/ws-tester.json Data/arcania.dev.db > /var/backups/arcania-reconcile-*/SHA256SUMS
```

### 6.2 Option A — keep both as they are (default, recommended)

Do nothing. The drift stays visible in `CharacterStoreAudit` logs and in `tools/character_store_diff.py` output.
Pick this while both rows stay unclaimed dev data.

### 6.3 Option B — SQLite row follows the JSON original (only if JSON is chosen)

1. Confirm the target row is still unclaimed and owned by nobody:

```sql
SELECT character_id, account_id, is_legacy_unclaimed, character_name, updated_at_utc
  FROM characters WHERE legacy_network_id = 'ws-saved';
-- expect account_id IS NULL and is_legacy_unclaimed = 1; stop otherwise.
```

2. Run the copy script from the server directory. It refuses unless the row is an unclaimed legacy character; by
   default it is a dry run, and only `--commit` writes (inside one transaction) with the JSON file's exact bytes:

```sh
python3 - <<'PY'
import sqlite3, sys
name = "ws-saved"          # or ws-tester
commit = "--commit" in sys.argv
raw = open(f"Chars.dev/{name}.json", "rb").read().decode("utf-8")
con = sqlite3.connect("Data/arcania.dev.db")
row = con.execute("SELECT character_id, account_id, is_legacy_unclaimed, state_json FROM characters WHERE legacy_network_id = ?", (name,)).fetchone()
assert row and row[1] is None and row[2] == 1, "refusing: row is not an unclaimed legacy character"
print("target", row[0], "old bytes", len(row[3]), "new bytes", len(raw), "commit" if commit else "dry-run")
if commit:
    with con:
        con.execute("BEGIN IMMEDIATE")
        cur = con.execute("UPDATE characters SET state_json = ?, updated_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ','now') WHERE character_id = ? AND account_id IS NULL AND is_legacy_unclaimed = 1", (raw, row[0]))
        assert cur.rowcount == 1, "row changed while reconciling; rolled back"
PY
# run the dry run first, then the same script with the write flag before the here-doc:
#   python3 - --commit <<'PY'  ...  PY
```

3. Verify read-only and compare hashes:

```sh
python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev --name ws-saved
# expect identical=True and no field differences; ws-tester still reported as drifted until handled the same way
```

4. If verification fails, restore from the backup directory (`cp -a` back) and confirm the SHA-256 against `SHA256SUMS`.

### 6.4 Option C — SQLite row is chosen; keep JSON only as an archive

1. Export the row's current `state_json` to a timestamped backup file outside `Chars.dev` (do **not** overwrite the
   original JSON in place — keep it in the backup directory):

```sh
python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev --name ws-tester --json > /var/backups/arcania-reconcile-*/ws-tester-db.json
```

2. If the original JSON file must be retired from `Chars.dev`, move it (never delete) into the backup directory and
   record its SHA-256; the SQLite row is already the server's only read path. Move the matching migration-backup copy
   the same way.
3. Re-run the diff tool: the row is now reported as "no JSON file for this database row" (still unclaimed, no data
   changed on the SQLite side).

## 7. Guardrails kept while this was investigated

- No automatic latest-wins merge, no automatic overwrite, no deletion of JSON, backups or database rows.
- No writes to `Chars.dev` or `Data/arcania.dev.db` were made by this investigation; the diff tool opens the database
  read-only (`mode=ro&immutable=1`).
- The unclaimed status of both rows is unchanged; no account was linked to them.
