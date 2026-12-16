"""Summarize complete M7 JSONL runs. Compare matching trios and retain the actual endurance timeline."""
import json
import statistics
import sys
from pathlib import Path


def load(path):
    rows = [json.loads(line) for line in path.read_text().splitlines()]
    if not rows or rows[-1]["phase"] != "pass" or rows[-1]["errors"]:
        raise ValueError(f"{path}: missing successful completion")
    start = rows[0]
    total, = [r for r in rows if r["phase"] == "load-total"]
    if total["seconds"] < start["seconds"]:
        raise ValueError(f"{path}: incomplete interval")
    return rows, total


def spread(values):
    return f"{statistics.median(values):.3f} ({min(values):.3f}–{max(values):.3f})"


def pairs(folder):
    runs = {host: [load(folder / f"pair-{i}-{host}.jsonl")[1] for i in range(1, 4)]
            for host in ("raw", "adapter", "minimal")}
    if len({round(trial["seconds"]) for trials in runs.values() for trial in trials}) != 1:
        raise ValueError("Mixed durations in comparison")
    for host in ("raw", "adapter"):
        print(f"\n{host} / Minimal API, median (min–max)")
        for route in sorted(runs[host][0]["routes"]):
            if route == "recovery":  # one probe per ten seconds
                continue
            throughput, latency = [], []
            for left, right in zip(runs[host], runs["minimal"]):
                a, b = left["routes"][route], right["routes"][route]
                throughput.append(a["count"] * right["seconds"] / (b["count"] * left["seconds"]))
                latency.append(a["p99Ms"] / b["p99Ms"])
            print(f"{route:10} throughput {spread(throughput)} P99 {spread(latency)}")


def soak(path):
    rows, total = load(path)
    samples = [r for r in rows if r["phase"] == "load"]
    base, = [r["before"] for r in rows if r["phase"] == "baseline"]
    snapshots = [r["snapshot"] for r in samples]
    after = snapshots[-1]
    gc = [r["gc"] for r in snapshots]
    live = {s["fullGcIndex"]: s["liveBytes"] for s in gc if s["fullGcIndex"]}
    print(f"\n{path.stem} {total['seconds']:.2f} seconds")
    print("Completed requests", sum(v["count"] for v in total["routes"].values()))
    for route, counts in sorted(total["routes"].items()):
        print(route, counts)
    print("Gen2", gc[-1]["gen2"] - base["gc"]["gen2"],
          "GC pause (ms)", (gc[-1]["pauseTicks"] - base["gc"]["pauseTicks"]) / 10000)
    print("Pool waits", after["PoolWaits"] - base["PoolWaits"],
          "timeouts", after["ConnectionTimeouts"] - base["ConnectionTimeouts"])
    print("Max sampled backlog", max(s["backlog"] for s in snapshots))
    if live:
        print("Full GC observations", len(live), "live bytes", list(live.values()))
    for minute in range(0, int(round(total["seconds"] / 60)), 5):
        block = [row["snapshot"] for row in samples if minute * 60 < round(row["seconds"]) <= (minute + 5) * 60]
        if block:
            connections = [s["ActiveConnections"] + s["IdleConnections"] for s in block]
            print(f"Minutes {minute + 1}–{minute + 5}: pooled connections {min(connections)}–{max(connections)}")
    for row in rows:
        if row["phase"] in ("drain", "verified", "restart", "stop", "pass"):
            print(row)


if __name__ == "__main__":
    folder = Path(sys.argv[1])
    if list(folder.glob("pair-*.jsonl")):
        pairs(folder)
    for result in sorted(folder.glob("soak-*.jsonl")):
        soak(result)
