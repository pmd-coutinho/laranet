#!/usr/bin/env python3
"""
Loopback-only telemetry collector for the M8 pilot.
Polls http://127.0.0.1:<diag-port>/_diagnostics/metrics and appends summary + per-route CSVs.
Records only LaraNet metrics and system 1m load average (no hostnames, users, or other processes).
"""

import argparse
import csv
import json
import os
import signal
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path

MAIN_FIELDS = [
    "timestamp_utc",
    "scrape_ok",
    "heap_bytes",
    "heap_size_bytes",
    "gen0",
    "gen1",
    "gen2",
    "gc_pause_time_pct",
    "gc_total_pause_ms",
    "threadpool_threads",
    "threadpool_pending",
    "pg_active_connections",
    "pg_total_connections",
    "jobs_pending",
    "jobs_reserved",
    "failed_jobs",
    "notifications_pending",
    "notifications_processing",
    "notifications_delivered",
    "notifications_failed",
    "jobs_processed_total",
    "jobs_retried_total",
    "jobs_failed_total",
    "jobs_interrupted_total",
    "retries_total",
    "failures_total",
    "delivery_delay_count",
    "delivery_delay_p50_ms",
    "delivery_delay_p95_ms",
    "delivery_delay_p99_ms",
    "delivery_delay_max_ms",
    "loadavg_1m",
]

ROUTE_FIELDS = [
    "timestamp_utc",
    "route",
    "total_requests",
    "total_errors_5xx",
    "interval_count",
    "interval_errors_5xx",
    "interval_p50_ms",
    "interval_p95_ms",
    "interval_p99_ms",
    "interval_max_ms",
]


def validate_loopback_url(url: str) -> None:
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme not in ("http", "https"):
        raise ValueError(f"Unsupported URL scheme: {parsed.scheme}")
    if parsed.hostname not in ("127.0.0.1", "localhost", "::1"):
        raise ValueError(f"Collector refuses non-loopback target host: {parsed.hostname}")


def scrape_once(url: str, timeout: float = 3.0) -> dict | None:
    req = urllib.request.Request(url, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            if resp.status != 200:
                return None
            return json.loads(resp.read().decode("utf-8"))
    except Exception:
        return None


def main() -> None:
    parser = argparse.ArgumentParser(description="Loopback-only M8 telemetry collector")
    parser.add_argument("--url", required=True, help="Loopback URL of /_diagnostics/metrics")
    parser.add_argument("--out", required=True, help="Output CSV path for runtime/queue/delay telemetry")
    parser.add_argument("--routes-out", default=None, help="Output CSV path for per-route telemetry")
    parser.add_argument("--interval", type=float, default=5.0, help="Scrape interval in seconds")
    parser.add_argument("--max-samples", type=int, default=0, help="Optional max samples (0 = run until signal)")
    args = parser.parse_args()

    validate_loopback_url(args.url)

    out_path = Path(args.out)
    routes_path = Path(args.routes_out) if args.routes_out else out_path.with_suffix(".routes.csv")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    routes_path.parent.mkdir(parents=True, exist_ok=True)

    stop = False

    def handle_sig(_signum, _frame) -> None:
        nonlocal stop
        stop = True

    signal.signal(signal.SIGINT, handle_sig)
    signal.signal(signal.SIGTERM, handle_sig)

    write_main_hdr = not out_path.exists() or out_path.stat().st_size == 0
    write_route_hdr = not routes_path.exists() or routes_path.stat().st_size == 0

    samples = 0
    with out_path.open("a", newline="", encoding="utf-8") as mf, routes_path.open("a", newline="", encoding="utf-8") as rf:
        mw = csv.DictWriter(mf, fieldnames=MAIN_FIELDS, lineterminator="\n")
        rw = csv.DictWriter(rf, fieldnames=ROUTE_FIELDS, lineterminator="\n")
        if write_main_hdr:
            mw.writeheader()
            mf.flush()
        if write_route_hdr:
            rw.writeheader()
            rf.flush()

        while not stop:
            t0 = time.monotonic()
            ts = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
            load1 = round(os.getloadavg()[0], 2)
            data = scrape_once(args.url)

            if data is None:
                mw.writerow({"timestamp_utc": ts, "scrape_ok": 0, "loadavg_1m": load1})
                mf.flush()
            else:
                rt = data.get("runtime", {})
                db = data.get("database", {})
                q = data.get("queue", {})
                dd = data.get("delivery_delay", {})
                mw.writerow(
                    {
                        "timestamp_utc": data.get("timestamp_utc", ts),
                        "scrape_ok": 1,
                        "heap_bytes": rt.get("heap_bytes", ""),
                        "heap_size_bytes": rt.get("heap_size_bytes", ""),
                        "gen0": rt.get("gen0", ""),
                        "gen1": rt.get("gen1", ""),
                        "gen2": rt.get("gen2", ""),
                        "gc_pause_time_pct": rt.get("gc_pause_time_pct", ""),
                        "gc_total_pause_ms": rt.get("gc_total_pause_ms", ""),
                        "threadpool_threads": rt.get("threadpool_threads", ""),
                        "threadpool_pending": rt.get("threadpool_pending", ""),
                        "pg_active_connections": db.get("pg_active_connections", ""),
                        "pg_total_connections": db.get("pg_total_connections", ""),
                        "jobs_pending": db.get("jobs_pending", ""),
                        "jobs_reserved": db.get("jobs_reserved", ""),
                        "failed_jobs": db.get("failed_jobs", ""),
                        "notifications_pending": db.get("notifications_pending", ""),
                        "notifications_processing": db.get("notifications_processing", ""),
                        "notifications_delivered": db.get("notifications_delivered", ""),
                        "notifications_failed": db.get("notifications_failed", ""),
                        "jobs_processed_total": q.get("jobs_processed_total", ""),
                        "jobs_retried_total": q.get("jobs_retried_total", ""),
                        "jobs_failed_total": q.get("jobs_failed_total", ""),
                        "jobs_interrupted_total": q.get("jobs_interrupted_total", ""),
                        "retries_total": q.get("retries_total", ""),
                        "failures_total": q.get("failures_total", ""),
                        "delivery_delay_count": dd.get("interval_count", ""),
                        "delivery_delay_p50_ms": dd.get("interval_p50_ms", ""),
                        "delivery_delay_p95_ms": dd.get("interval_p95_ms", ""),
                        "delivery_delay_p99_ms": dd.get("interval_p99_ms", ""),
                        "delivery_delay_max_ms": dd.get("interval_max_ms", ""),
                        "loadavg_1m": load1,
                    }
                )
                mf.flush()

                for route_name, stats in data.get("routes", {}).items():
                    rw.writerow(
                        {
                            "timestamp_utc": data.get("timestamp_utc", ts),
                            "route": route_name,
                            "total_requests": stats.get("total_requests", 0),
                            "total_errors_5xx": stats.get("total_errors_5xx", 0),
                            "interval_count": stats.get("interval_count", 0),
                            "interval_errors_5xx": stats.get("interval_errors_5xx", 0),
                            "interval_p50_ms": stats.get("interval_p50_ms", 0),
                            "interval_p95_ms": stats.get("interval_p95_ms", 0),
                            "interval_p99_ms": stats.get("interval_p99_ms", 0),
                            "interval_max_ms": stats.get("interval_max_ms", 0),
                        }
                    )
                rf.flush()

            samples += 1
            if args.max_samples > 0 and samples >= args.max_samples:
                break

            elapsed = time.monotonic() - t0
            sleep_s = max(0.05, args.interval - elapsed)
            end = time.monotonic() + sleep_s
            while not stop and time.monotonic() < end:
                time.sleep(min(0.25, max(0.01, end - time.monotonic())))


if __name__ == "__main__":
    main()
