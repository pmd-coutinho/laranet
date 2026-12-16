#!/usr/bin/env python3
"""Summarize the M3 retest logs (docs/evidence/m3-retest/<medium>/publish-c32-run*.txt).

Usage: python3 benchmarks/summarize_m3_retest.py docs/evidence/m3-retest/btrfs [label]
Writes summary.md next to the logs and prints it. Uses every run in the directory.
"""
import json
import pathlib
import re
import statistics
import sys

PREFIX = "COMPARISON_JSON "


def median(values):
    return statistics.median(values) if values else float("nan")


def rng(values, fmt):
    if not values:
        return "n/a"
    return f"{fmt(median(values))} ({fmt(min(values))} to {fmt(max(values))})"


def spearman(x, y):
    def rank(v):
        order = sorted(range(len(v)), key=lambda i: v[i])
        ranks = [0.0] * len(v)
        i = 0
        while i < len(order):
            j = i
            while j + 1 < len(order) and v[order[j + 1]] == v[order[i]]:
                j += 1
            for k in range(i, j + 1):
                ranks[order[k]] = (i + j) / 2
            i = j + 1
        return ranks
    rx, ry = rank(x), rank(y)
    mx, my = sum(rx) / len(rx), sum(ry) / len(ry)
    sxy = sum((a - mx) * (b - my) for a, b in zip(rx, ry))
    sxx = sum((a - mx) ** 2 for a in rx)
    syy = sum((b - my) ** 2 for b in ry)
    return sxy / (sxx * syy) ** 0.5 if sxx and syy else float("nan")


def load(directory):
    runs = []
    for path in sorted(directory.glob("publish-c32-run*.txt")):
        lines = [l for l in path.read_text().splitlines() if l.startswith(PREFIX)]
        if len(lines) != 1:
            runs.append({"name": path.stem, "failed": True})
            continue
        data = json.loads(lines[0][len(PREFIX):])
        assert data["concurrency"] == 32 and data["dbMaxPoolSize"] == 32
        assert data["warmupSeconds"] == 10 and data["durationSeconds"] == 30
        assert data["onlyPublish"] and data["traced"]
        hosts = {}
        for host in ("minimal", "direct", "helper"):
            rows = data[host]
            assert len(rows) == 1 and rows[0]["Errors"] == 0 and rows[0]["ConnectionTimeouts"] == 0
            assert rows[0]["CommandsPerRequest"] == 5
            hosts[host] = rows[0]
        load_avg = re.search(r"load ([\d.]+)", path.read_text())
        runs.append({
            "name": path.stem,
            "failed": False,
            "reverse": data["reverseOrder"],
            "order": data["order"],
            "load": float(load_avg.group(1)) if load_avg else float("nan"),
            **hosts,
        })
    return runs


def main():
    directory = pathlib.Path(sys.argv[1])
    label = sys.argv[2] if len(sys.argv) > 2 else directory.name
    runs = load(directory)
    ok = [r for r in runs if not r["failed"]]
    out = [f"# M3 retest summary: {label}", ""]
    out.append(f"Runs: {len(runs)} ({len(runs) - len(ok)} failed). 32 workers, pool 32, publish only, "
               "10 s warmup + 30 s measurement per host. Ratios divide LaraNet by Minimal API in the same run.")
    out.append("")
    out.append("## Per run")
    out.append("")
    out.append("| Run | Order | Load 1m | Minimal req/s | Minimal P99 ms | Direct thr | Direct P99 | Direct ΔB | Helper thr | Helper P99 | Helper ΔB | Helper/direct P99 |")
    out.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for r in runs:
        if r["failed"]:
            out.append(f"| {r['name']} | failed | | | | | | | | | | |")
            continue
        m, d, h = r["minimal"], r["direct"], r["helper"]
        out.append(
            f"| {r['name']} | {' → '.join(r['order'])} | {r['load']:.2f} | {m['RequestsPerSec']:,.0f} | {m['P99Ms']:.2f} | "
            f"{100 * d['RequestsPerSec'] / m['RequestsPerSec']:.1f}% | {d['P99Ms'] / m['P99Ms']:.3f}× | {d['BytesPerRequest'] - m['BytesPerRequest']:+.0f} | "
            f"{100 * h['RequestsPerSec'] / m['RequestsPerSec']:.1f}% | {h['P99Ms'] / m['P99Ms']:.3f}× | {h['BytesPerRequest'] - m['BytesPerRequest']:+.0f} | "
            f"{h['P99Ms'] / d['P99Ms']:.3f}× |")

    out.append("")
    out.append("## Medians and ranges")
    out.append("")
    out.append("Forward runs are r0, r1, r2; reversed runs are r0-rev, r1-rev, r2-rev.")
    out.append("")
    out.append("| Host | Runs | Throughput vs Minimal | P99 vs Minimal | Δ B/req vs Minimal |")
    out.append("|---|---|---:|---:|---:|")
    groups = [("all", ok), ("forward", [r for r in ok if not r["reverse"]]), ("reversed", [r for r in ok if r["reverse"]])]
    for host in ("direct", "helper"):
        for name, group in groups:
            thr = [100 * r[host]["RequestsPerSec"] / r["minimal"]["RequestsPerSec"] for r in group]
            p99 = [r[host]["P99Ms"] / r["minimal"]["P99Ms"] for r in group]
            alloc = [r[host]["BytesPerRequest"] - r["minimal"]["BytesPerRequest"] for r in group]
            out.append(f"| {host} | {name} ({len(group)}) | {rng(thr, lambda v: f'{v:.1f}%')} | "
                       f"{rng(p99, lambda v: f'{v:.3f}×')} | {rng(alloc, lambda v: f'{v:+.0f}')} |")
    hd = [r["helper"]["P99Ms"] / r["direct"]["P99Ms"] for r in ok]
    out.append("")
    out.append(f"Helper/direct P99: {rng(hd, lambda v: f'{v:.3f}×')}.")

    # Position effect: P99 ratio of each host to Minimal by whether it ran before Minimal.
    out.append("")
    out.append("### Order effect")
    out.append("")
    out.append("| Host | Ran before Minimal: P99 vs Minimal | Ran after Minimal: P99 vs Minimal |")
    out.append("|---|---:|---:|")
    for host in ("direct", "helper"):
        before = [r[host]["P99Ms"] / r["minimal"]["P99Ms"] for r in ok if r["order"].index(host) < r["order"].index("minimal")]
        after = [r[host]["P99Ms"] / r["minimal"]["P99Ms"] for r in ok if r["order"].index(host) > r["order"].index("minimal")]
        out.append(f"| {host} | {rng(before, lambda v: f'{v:.3f}×')} ({len(before)}) | {rng(after, lambda v: f'{v:.3f}×')} ({len(after)}) |")
    out.append("")
    out.append("| Position in run | Host P99, median (range) ms |")
    out.append("|---|---:|")
    for pos in range(3):
        vals = [r[r["order"][pos]]["P99Ms"] for r in ok]
        out.append(f"| {pos + 1} | {rng(vals, lambda v: f'{v:.2f}')} |")

    # Disk-bound test.
    out.append("")
    out.append("## Database timing (per host run, median and range over all host runs)")
    out.append("")
    host_runs = [(r["name"], host, r[host]) for r in ok for host in ("minimal", "direct", "helper")]
    tails = [(n, h, x, x["Tail"]) for n, h, x in host_runs if x.get("Tail")]

    def row(title, values, fmt):
        out.append(f"| {title} | {rng(values, fmt)} |")
    ms = lambda v: f"{v:.2f}"
    pct = lambda v: f"{100 * v:.1f}%"
    rho = lambda v: f"{v:.2f}"
    out.append("| Measure | Value |")
    out.append("|---|---:|")
    row("Request P50 ms", [x["P50Ms"] for _, _, x, _ in tails], ms)
    row("Request mean ms", [x["MeanLatencyMs"] for _, _, x, _ in tails], ms)
    row("Request P99 ms", [x["P99Ms"] for _, _, x, _ in tails], ms)
    row("Command time per request ms (5 commands, excl. COMMIT)", [x["MeanCommandMs"] for _, _, x, _ in tails], ms)
    row("Pool wait per request ms", [x["MeanPoolWaitMs"] for _, _, x, _ in tails], ms)
    row("Command P99 ms", [t["CommandP99Ms"] for *_, t in tails], ms)
    row("Command P99.9 ms", [t["CommandP999Ms"] for *_, t in tails], ms)
    row("Commit probe P50 ms", [t["ProbeP50Ms"] for *_, t in tails], ms)
    row("Commit probe P99 ms", [t["ProbeP99Ms"] for *_, t in tails], ms)
    row("Commit probe P50 / request mean", [t["ProbeP50Ms"] / x["MeanLatencyMs"] for _, _, x, t in tails], pct)
    row("Slow requests: one contained command ≥ half latency", [t["SlowCommandDominatedShare"] for *_, t in tails], pct)
    row("All requests: one contained command ≥ half latency", [t["BaselineCommandDominatedShare"] for *_, t in tails], pct)
    row("Slow requests: median longest contained command ms", [t["SlowMedianMaxCommandMs"] for *_, t in tails], ms)
    row("All requests: median longest contained command ms", [t["BaselineMedianMaxCommandMs"] for *_, t in tails], ms)
    row("Slow requests: median slowest overlapping commit probe ms", [t["SlowMedianOverlappingProbeMs"] for *_, t in tails], ms)
    row("All requests: median slowest overlapping commit probe ms", [t["BaselineMedianOverlappingProbeMs"] for *_, t in tails], ms)
    row("ρ over 250 ms bins: request P99 vs command P99", [t["BinSpearmanCommandP99"] for *_, t in tails], rho)
    row("ρ over 250 ms bins: request P99 vs slowest commit probe", [t["BinSpearmanProbeMax"] for *_, t in tails], rho)
    row("Dropped command records", [t["DroppedCommands"] for *_, t in tails], lambda v: f"{v:.0f}")

    if len(tails) >= 3:
        p99 = [x["P99Ms"] for *_, x, _ in tails]
        out.append("")
        out.append(f"Across {len(tails)} host runs, ρ(request P99, commit probe P99) = "
                   f"{spearman(p99, [t['ProbeP99Ms'] for *_, t in tails]):.2f}; "
                   f"ρ(request P99, command P99.9) = {spearman(p99, [t['CommandP999Ms'] for *_, t in tails]):.2f}.")
    if len(ok) >= 3:
        ratio = [r["helper"]["P99Ms"] / r["minimal"]["P99Ms"] for r in ok]
        probe_ratio = [r["helper"]["Tail"]["ProbeP99Ms"] / r["minimal"]["Tail"]["ProbeP99Ms"] for r in ok]
        cmd_ratio = [r["helper"]["Tail"]["CommandP999Ms"] / r["minimal"]["Tail"]["CommandP999Ms"] for r in ok]
        out.append(f"Across {len(ok)} runs, ρ(helper/Minimal P99, helper/Minimal commit probe P99) = {spearman(ratio, probe_ratio):.2f}; "
                   f"ρ(helper/Minimal P99, helper/Minimal command P99.9) = {spearman(ratio, cmd_ratio):.2f}.")

    text = "\n".join(out) + "\n"
    (directory / "summary.md").write_text(text)
    print(text)


if __name__ == "__main__":
    main()
