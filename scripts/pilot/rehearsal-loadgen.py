#!/usr/bin/env python3
"""
Steady mixed HTTP load generator for the M8 2-hour dress rehearsal.
Drives GET /api/v1/posts, GET /api/v1/published-posts/{slug}, POST /api/v1/posts,
and POST /api/v1/posts/{slug}/publish at a configurable offered rate.
"""

import argparse
import csv
import json
import random
import signal
import time
import urllib.error
import urllib.request
import uuid
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path


def do_request(method: str, url: str, payload: bytes | None = None, timeout: float = 5.0) -> tuple[int, float]:
    t0 = time.perf_counter()
    req = urllib.request.Request(url, data=payload, method=method)
    if payload is not None:
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            resp.read()
            return resp.status, (time.perf_counter() - t0) * 1000.0
    except urllib.error.HTTPError as e:
        try:
            e.read()
        except Exception:
            pass
        return e.code, (time.perf_counter() - t0) * 1000.0
    except Exception:
        return 0, (time.perf_counter() - t0) * 1000.0


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    s = sorted(values)
    idx = min(len(s) - 1, max(0, int((len(s) * p + 0.999999) - 1)))
    return round(s[idx], 3)


def main() -> None:
    parser = argparse.ArgumentParser(description="M8 dress rehearsal steady load generator")
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--duration", type=int, default=7200, help="Duration in seconds (default 7200 = 2h)")
    parser.add_argument("--rps", type=float, default=50.0, help="Total offered HTTP req/s")
    parser.add_argument("--publish-rps", type=float, default=2.0, help="Published posts per second")
    parser.add_argument("--concurrency", type=int, default=16)
    parser.add_argument("--slug-prefix", default=None, help="Unique slug prefix per run")
    parser.add_argument("--out", required=True, help="Per-10s window CSV output path")
    parser.add_argument("--summary-out", required=True, help="Final JSON summary path")
    args = parser.parse_args()
    slug_prefix = args.slug_prefix or f"pilot-{uuid.uuid4().hex[:8]}"

    base = args.base_url.rstrip("/")
    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)

    stop = False

    def handle_sig(_sig, _frame):
        nonlocal stop
        stop = True

    signal.signal(signal.SIGINT, handle_sig)
    signal.signal(signal.SIGTERM, handle_sig)

    # Seed one published post so GET /api/v1/published-posts/{slug} always has a valid target
    published_slugs: list[str] = []
    seed_slug = f"pilot-seed-{int(time.time())}"
    body = json.dumps({"slug": seed_slug, "title": "Pilot Seed Post", "body": "Seed body"}).encode("utf-8")
    code, _ = do_request("POST", f"{base}/api/v1/posts", body)
    if code == 201:
        pcode, _ = do_request("POST", f"{base}/api/v1/posts/{seed_slug}/publish", b"")
        if pcode == 200:
            published_slugs.append(seed_slug)

    start_mono = time.monotonic()
    end_mono = start_mono + args.duration

    totals = {"total": 0, "ok_2xx": 0, "err_4xx": 0, "err_5xx": 0, "conn_err": 0, "publishes_ok": 0}
    win_lat: list[float] = []
    win_counts = {"total": 0, "ok_2xx": 0, "err_4xx": 0, "err_5xx": 0, "conn_err": 0, "publishes_ok": 0}
    reservoir_cap = 200_000
    all_lat_sample: list[float] = []
    rng = random.Random(42)
    post_seq = 0

    next_read_at = start_mono
    next_pub_at = start_mono
    read_rps = max(1.0, args.rps - (args.publish_rps * 2.0))
    read_interval = 1.0 / read_rps
    pub_interval = 1.0 / max(0.1, args.publish_rps)
    win_start = start_mono

    executor = ThreadPoolExecutor(max_workers=args.concurrency)
    in_flight = set()

    def record(code: int, ms: float, is_pub: bool = False):
        totals["total"] += 1
        win_counts["total"] += 1
        win_lat.append(ms)
        # Algorithm R reservoir sampling so overall percentiles stay unbiased over arbitrary durations.
        seen = totals["total"]
        if len(all_lat_sample) < reservoir_cap:
            all_lat_sample.append(ms)
        else:
            j = rng.randrange(seen)
            if j < reservoir_cap:
                all_lat_sample[j] = ms
        if 200 <= code < 300:
            totals["ok_2xx"] += 1
            win_counts["ok_2xx"] += 1
            if is_pub:
                totals["publishes_ok"] += 1
                win_counts["publishes_ok"] += 1
        elif 400 <= code < 500:
            totals["err_4xx"] += 1
            win_counts["err_4xx"] += 1
        elif code >= 500:
            totals["err_5xx"] += 1
            win_counts["err_5xx"] += 1
        else:
            totals["conn_err"] += 1
            win_counts["conn_err"] += 1

    def do_publish_pair(seq: int) -> list[tuple[int, float, bool]]:
        slug = f"{slug_prefix}-{seq}"
        payload = json.dumps(
            {"slug": slug, "title": f"Pilot Post {seq}", "body": f"Rehearsal body for post {seq}."}
        ).encode("utf-8")
        c1, m1 = do_request("POST", f"{base}/api/v1/posts", payload)
        res = [(c1, m1, False)]
        if c1 == 201:
            c2, m2 = do_request("POST", f"{base}/api/v1/posts/{slug}/publish", b"")
            res.append((c2, m2, True))
            if c2 == 200 and len(published_slugs) < 200:
                published_slugs.append(slug)
        return res

    def do_read(seq: int) -> list[tuple[int, float, bool]]:
        if published_slugs and (seq % 2 == 0):
            slug = published_slugs[seq % len(published_slugs)]
            c, m = do_request("GET", f"{base}/api/v1/published-posts/{slug}")
        else:
            c, m = do_request("GET", f"{base}/api/v1/posts?page=1&pageSize=20")
        return [(c, m, False)]

    with out_path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(
            f,
            fieldnames=[
                "timestamp_utc",
                "elapsed_s",
                "requests",
                "ok_2xx",
                "err_4xx",
                "err_5xx",
                "conn_err",
                "publishes_ok",
                "p50_ms",
                "p95_ms",
                "p99_ms",
                "max_ms",
            ],
            lineterminator="\n",
        )
        writer.writeheader()
        f.flush()

        read_seq = 0
        while not stop and time.monotonic() < end_mono:
            now = time.monotonic()

            # Harvest completed futures
            done = {fut for fut in in_flight if fut.done()}
            for fut in done:
                in_flight.remove(fut)
                try:
                    for code, ms, is_pub in fut.result():
                        record(code, ms, is_pub)
                except Exception:
                    record(0, 0.0, False)

            while len(in_flight) < args.concurrency * 2 and now >= next_pub_at:
                post_seq += 1
                in_flight.add(executor.submit(do_publish_pair, post_seq))
                next_pub_at += pub_interval
            while len(in_flight) < args.concurrency * 2 and now >= next_read_at:
                read_seq += 1
                in_flight.add(executor.submit(do_read, read_seq))
                next_read_at += read_interval

            if now - win_start >= 10.0:
                writer.writerow(
                    {
                        "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                        "elapsed_s": round(now - start_mono, 1),
                        "requests": win_counts["total"],
                        "ok_2xx": win_counts["ok_2xx"],
                        "err_4xx": win_counts["err_4xx"],
                        "err_5xx": win_counts["err_5xx"],
                        "conn_err": win_counts["conn_err"],
                        "publishes_ok": win_counts["publishes_ok"],
                        "p50_ms": percentile(win_lat, 0.50),
                        "p95_ms": percentile(win_lat, 0.95),
                        "p99_ms": percentile(win_lat, 0.99),
                        "max_ms": round(max(win_lat), 3) if win_lat else 0.0,
                    }
                )
                f.flush()
                win_lat.clear()
                for k in win_counts:
                    win_counts[k] = 0
                win_start = now

            next_due = min(next_read_at, next_pub_at)
            sleep_for = min(0.005, next_due - time.monotonic())
            if sleep_for > 0:
                time.sleep(sleep_for)

        # Wait for remaining in-flight requests
        for fut in list(in_flight):
            try:
                for code, ms, is_pub in fut.result(timeout=10):
                    record(code, ms, is_pub)
            except Exception:
                record(0, 0.0, False)

    executor.shutdown(wait=False)
    elapsed_total = time.monotonic() - start_mono
    summary = {
        "duration_s": round(elapsed_total, 2),
        "offered_rps": args.rps,
        "offered_publish_rps": args.publish_rps,
        "totals": totals,
        "overall_p50_ms": percentile(all_lat_sample, 0.50),
        "overall_p95_ms": percentile(all_lat_sample, 0.95),
        "overall_p99_ms": percentile(all_lat_sample, 0.99),
    }
    Path(args.summary_out).write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, indent=2), flush=True)


if __name__ == "__main__":
    main()
