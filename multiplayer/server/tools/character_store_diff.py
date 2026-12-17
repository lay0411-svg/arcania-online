#!/usr/bin/env python3
"""Read-only field-level comparison of legacy character JSON files and SQLite characters rows.

Phase 1-4 / Phase 1-3 follow-up: reports where a legacy JSON save (Chars.dev/<name>.json) and the row the migrator
registered from it (characters.legacy_network_id = <name>) disagree, without writing to either side.

Usage:
    python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev
    python3 tools/character_store_diff.py --database Data/arcania.dev.db --chars-dir Chars.dev --name ws-saved --json

Exit code 0 when every compared file is identical, 1 when differences were reported, 2 on usage/IO errors.
The tool opens the database read-only (immutable URI) and never opens the JSON files for writing.
"""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import sqlite3
import sys
from typing import Any


def flatten(value: Any, prefix: str = "") -> dict[str, Any]:
    out: dict[str, Any] = {}
    if isinstance(value, dict):
        for key, item in value.items():
            out.update(flatten(item, f"{prefix}.{key}" if prefix else key))
    elif isinstance(value, list):
        for index, item in enumerate(value):
            out.update(flatten(item, f"{prefix}[{index}]"))
    else:
        out[prefix] = value
    return out


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def parse_time(value: Any) -> dt.datetime | None:
    if not value:
        return None
    text = str(value)
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    try:
        parsed = dt.datetime.fromisoformat(text)
    except ValueError:
        return None
    if parsed.tzinfo is None:
        parsed = parsed.replace(tzinfo=dt.timezone.utc)
    return parsed.astimezone(dt.timezone.utc)


def iso(value: dt.datetime | None) -> str:
    return value.isoformat() if value else "-"


def compare_one(connection: sqlite3.Connection, chars_dir: str, name: str) -> tuple[dict[str, Any], bool]:
    path = os.path.join(chars_dir, f"{name}.json")
    report: dict[str, Any] = {"legacyNetworkId": name, "jsonPath": path, "jsonExists": os.path.exists(path)}
    row = connection.execute(
        "SELECT character_id, account_id, legacy_network_id, character_name, character_name_normalized, "
        "state_json, is_legacy_unclaimed, created_at_utc, updated_at_utc, last_played_at_utc "
        "FROM characters WHERE legacy_network_id = ?",
        (name,),
    ).fetchone()

    if row is None:
        report["databaseRowExists"] = False
        report["identical"] = False
        return report, False

    columns = [
        "character_id", "account_id", "legacy_network_id", "character_name", "character_name_normalized",
        "state_json", "is_legacy_unclaimed", "created_at_utc", "updated_at_utc", "last_played_at_utc",
    ]
    db = dict(zip(columns, row))
    report["databaseRowExists"] = True
    report["status"] = {
        "accountId": db["account_id"],
        "isLegacyUnclaimed": bool(db["is_legacy_unclaimed"]),
        "ownedByAccount": db["account_id"] is not None,
        "note": "unclaimed legacy row: not reachable by any login" if db["account_id"] is None else "owned",
    }
    report["name"] = {"json": None, "dbColumn": db["character_name"], "dbState": None}
    report["timestamps"] = {
        "jsonMtimeUtc": None,
        "dbCreatedAtUtc": db["created_at_utc"],
        "dbUpdatedAtUtc": db["updated_at_utc"],
        "dbLastPlayedAtUtc": db["last_played_at_utc"],
    }
    report["dbCharacterId"] = db["character_id"]
    report["dbStateBytes"] = len(db["state_json"].encode("utf-8"))
    report["dbStateSha256"] = sha256(db["state_json"].encode("utf-8"))

    if not report["jsonExists"]:
        report["identical"] = False
        report["note"] = "no JSON file for this database row"
        return report, False

    raw = open(path, "rb").read()
    stat = os.stat(path)
    report["jsonBytes"] = len(raw)
    report["jsonSha256"] = sha256(raw)
    report["timestamps"]["jsonMtimeUtc"] = iso(dt.datetime.fromtimestamp(stat.st_mtime, dt.timezone.utc))

    try:
        json_state = json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        report["identical"] = False
        report["note"] = f"JSON file is not readable JSON: {error}"
        return report, False

    try:
        db_state = json.loads(db["state_json"])
    except json.JSONDecodeError as error:
        report["identical"] = False
        report["note"] = f"database state_json is not readable JSON: {error}"
        return report, False

    report["name"]["json"] = json_state.get("CharacterName") if isinstance(json_state, dict) else None
    report["name"]["dbState"] = db_state.get("CharacterName") if isinstance(db_state, dict) else None

    flat_json = flatten(json_state)
    flat_db = flatten(db_state)
    diffs = []
    for key in sorted(set(flat_json) | set(flat_db)):
        in_json, in_db = key in flat_json, key in flat_db
        a, b = flat_json.get(key), flat_db.get(key)
        if in_json != in_db or a != b:
            diffs.append({
                "field": key,
                "json": a if in_json else "<absent>",
                "db": b if in_db else "<absent>",
            })
    report["fieldDiffs"] = diffs
    report["identical"] = len(diffs) == 0 and raw.decode("utf-8") == db["state_json"]

    json_mtime = parse_time(report["timestamps"]["jsonMtimeUtc"])
    db_updated = parse_time(db["updated_at_utc"])
    report["timestamps"]["jsonNewerThanDbUpdated"] = (
        None if json_mtime is None or db_updated is None else json_mtime > db_updated
    )
    return report, report["identical"]


def print_report(report: dict[str, Any]) -> None:
    print(f"== {report['legacyNetworkId']}")
    if not report.get("databaseRowExists"):
        print("   database row: MISSING" + ("" if report.get("jsonExists") else " (and no JSON file)"))
        return
    if not report.get("jsonExists"):
        print("   JSON file: MISSING (database row exists)")
        print(f"   status: account_id={report['status']['accountId']} unclaimed={report['status']['isLegacyUnclaimed']}")
        return

    status = report["status"]
    names = report["name"]
    times = report["timestamps"]
    print(f"   status : account_id={status['accountId']} is_legacy_unclaimed={status['isLegacyUnclaimed']} "
          f"({status['note']})")
    print(f"   name   : json.CharacterName={names['json']!r} db.state.CharacterName={names['dbState']!r} "
          f"db.character_name={names['dbColumn']!r}")
    print(f"   times  : json mtime={times['jsonMtimeUtc']}  db.created={times['dbCreatedAtUtc']}  "
          f"db.updated={times['dbUpdatedAtUtc']}  db.last_played={times['dbLastPlayedAtUtc']}")
    print(f"   bytes  : json={report['jsonBytes']} db.state_json={report['dbStateBytes']} "
          f"identical={report['identical']} jsonNewerThanDbUpdated={times.get('jsonNewerThanDbUpdated')}")
    print(f"   sha256 : json={report['jsonSha256']}  db={report['dbStateSha256']}")
    diffs = report.get("fieldDiffs") or []
    if diffs:
        print(f"   field differences ({len(diffs)}):")
        for diff in diffs:
            print(f"     - {diff['field']}: json={diff['json']!r} db={diff['db']!r}")
    else:
        print("   field differences: none")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--database", required=True, help="SQLite file (opened read-only)")
    parser.add_argument("--chars-dir", required=True, help="directory holding legacy <name>.json saves")
    parser.add_argument("--name", action="append", help="legacy_network_id to compare (repeatable); default all rows and files")
    parser.add_argument("--json", action="store_true", help="print machine-readable JSON instead of text")
    args = parser.parse_args(argv)

    if not os.path.isfile(args.database):
        print(f"database not found: {args.database}", file=sys.stderr)
        return 2
    if not os.path.isdir(args.chars_dir):
        print(f"chars directory not found: {args.chars_dir}", file=sys.stderr)
        return 2

    db_uri = "file:" + os.path.abspath(args.database) + "?mode=ro&immutable=1"
    connection = sqlite3.connect(db_uri, uri=True)
    try:
        names: list[str]
        if args.name:
            names = args.name
        else:
            db_names = [row[0] for row in connection.execute(
                "SELECT legacy_network_id FROM characters WHERE legacy_network_id IS NOT NULL ORDER BY legacy_network_id")]
            file_names = sorted(
                f[:-5] for f in os.listdir(args.chars_dir)
                if f.endswith(".json") and os.path.isfile(os.path.join(args.chars_dir, f)))
            names = sorted(set(db_names) | set(file_names))

        reports = []
        any_difference = False
        for name in names:
            report, identical = compare_one(connection, args.chars_dir, name)
            reports.append(report)
            any_difference = any_difference or not identical
    finally:
        connection.close()

    if args.json:
        print(json.dumps(reports, indent=2, ensure_ascii=False, default=str))
    else:
        for report in reports:
            print_report(report)

    return 1 if any_difference else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
