#!/usr/bin/env python3
"""
Exactly-once delivery reconciliation script for the M8 pilot.
Compares published notification events in PostgreSQL (post_notifications) against
delivered messages in Mailpit (via its HTTP API) or a provider JSONL delivery log.

Matches events by deterministic Message-ID: <evt-<event_id>@pilot.laranet.local>
and reports missing, duplicate, and unexpected deliveries honestly.
"""

import argparse
import collections
import json
import os
import re
import subprocess
import sys
import urllib.request
from pathlib import Path
from typing import Any

EVENT_ID_RE = re.compile(r"evt-([0-9a-fA-F-]{36})@", re.IGNORECASE)


def extract_event_id(message_id: str) -> str | None:
    if not message_id:
        return None
    m = EVENT_ID_RE.search(message_id)
    return m.group(1).lower() if m else None


def reconcile(
    db_rows: list[dict[str, Any]],
    provider_message_ids: list[str],
) -> dict[str, Any]:
    db_by_id = {str(r["event_id"]).lower(): r for r in db_rows}
    status_counts = collections.Counter(str(r["status"]).lower() for r in db_rows)

    provider_counts: collections.Counter[str] = collections.Counter()
    unmatched_provider = 0
    for mid in provider_message_ids:
        eid = extract_event_id(mid)
        if eid is None:
            unmatched_provider += 1
        else:
            provider_counts[eid] += 1

    missing = sorted(eid for eid in db_by_id if provider_counts.get(eid, 0) == 0)
    duplicates = {
        eid: count for eid, count in sorted(provider_counts.items()) if count > 1
    }
    unexpected = sorted(eid for eid in provider_counts if eid not in db_by_id)

    total_duplicate_extra_deliveries = sum(c - 1 for c in duplicates.values())
    exactly_once_clean = (
        len(missing) == 0
        and len(duplicates) == 0
        and len(unexpected) == 0
        and unmatched_provider == 0
        and status_counts.get("failed", 0) == 0
        and status_counts.get("pending", 0) == 0
        and status_counts.get("processing", 0) == 0
    )

    return {
        "published_events": len(db_by_id),
        "db_status_counts": dict(status_counts),
        "provider_messages_total": len(provider_message_ids),
        "provider_unique_events": len(provider_counts),
        "provider_unmatched_message_ids": unmatched_provider,
        "missing_count": len(missing),
        "missing_sample": missing[:20],
        "duplicate_event_count": len(duplicates),
        "duplicate_extra_deliveries": total_duplicate_extra_deliveries,
        "duplicate_sample": dict(list(duplicates.items())[:20]),
        "unexpected_event_count": len(unexpected),
        "unexpected_sample": unexpected[:20],
        "exactly_once_clean": exactly_once_clean,
    }


def psql_prefix() -> list[str]:
    import shutil
    if shutil.which("psql"):
        return ["psql"]
    return ["nix", "shell", "nixpkgs#postgresql", "--command", "psql"]


def fetch_db_rows(pg_host: str, pg_port: int, pg_user: str, pg_db: str) -> list[dict[str, Any]]:
    sql = (
        "SELECT COALESCE(json_agg(t), '[]'::json) FROM ("
        "SELECT event_id::text, status, attempt_count, created_at_utc, delivered_at_utc "
        "FROM post_notifications ORDER BY id"
        ") t;"
    )
    cmd = psql_prefix() + [
        "-h", pg_host,
        "-p", str(pg_port),
        "-U", pg_user,
        "-d", pg_db,
        "-t", "-A",
        "-c", sql,
    ]
    out = subprocess.check_output(cmd, text=True).strip()
    return json.loads(out) if out else []


def fetch_mailpit_message_ids(api_base: str) -> list[str]:
    base = api_base.rstrip("/")
    message_ids: list[str] = []
    start = 0
    limit = 500
    while True:
        url = f"{base}/api/v1/messages?limit={limit}&start={start}"
        with urllib.request.urlopen(url, timeout=15) as resp:
            payload = json.loads(resp.read().decode("utf-8"))
        msgs = payload.get("messages") or []
        if not msgs:
            break
        for m in msgs:
            mid = m.get("MessageID") or m.get("message_id") or ""
            message_ids.append(mid)
        start += len(msgs)
        total = payload.get("total", 0)
        if start >= total or len(msgs) < limit:
            break
    return message_ids


def load_provider_log(path: Path) -> list[str]:
    ids: list[str] = []
    with path.open("r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            obj = json.loads(line)
            mid = obj.get("message_id") or obj.get("MessageID") or ""
            if mid:
                ids.append(mid)
    return ids


def main() -> None:
    parser = argparse.ArgumentParser(description="Reconcile PostgreSQL post_notifications against Mailpit or provider log")
    parser.add_argument("--pg-host", default="127.0.0.1")
    parser.add_argument("--pg-port", type=int, default=5432)
    parser.add_argument("--pg-user", default=os.environ.get("USER", "postgres"))
    parser.add_argument("--pg-db", default="laranet_pilot")
    parser.add_argument("--mailpit-api", default=None, help="Private Mailpit API base URL, e.g. http://127.0.0.1:19491")
    parser.add_argument("--provider-log", default=None, help="Alternative JSONL provider log with message_id field")
    parser.add_argument("--out", default=None, help="Optional JSON report output file")
    parser.add_argument("--allow-anomalies", action="store_true", help="Exit 0 even if missing/duplicates found")
    args = parser.parse_args()

    if not args.mailpit_api and not args.provider_log:
        raise SystemExit("Provide either --mailpit-api or --provider-log")

    db_rows = fetch_db_rows(args.pg_host, args.pg_port, args.pg_user, args.pg_db)
    if args.mailpit_api:
        provider_ids = fetch_mailpit_message_ids(args.mailpit_api)
    else:
        provider_ids = load_provider_log(Path(args.provider_log))

    report = reconcile(db_rows, provider_ids)
    text = json.dumps(report, indent=2)
    print(text)
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(text + "\n", encoding="utf-8")

    if not report["exactly_once_clean"] and not args.allow_anomalies:
        sys.exit(2)


if __name__ == "__main__":
    main()
