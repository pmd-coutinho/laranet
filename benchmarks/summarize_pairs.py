#!/usr/bin/env python3
"""Summarize paired LoadRunner outputs (two hosts: reference first, LaraNet second).

Usage: python3 benchmarks/summarize_pairs.py <run-file>...
Prints, per scenario, the median and range across runs of the LaraNet/reference throughput
ratio, the P99 ratio and the allocation delta, plus median absolute numbers.
"""
import re
import statistics
import sys

ROW = re.compile(r"^\| (?P<scenario>[^|]+?) \| (?P<engine>[^|]+?) \| \**(?P<rps>[\d,]+)\** \| \**(?P<ratio>baseline|[\d.]+%)\** \|"
                 r" (?P<p50>[\d.]+) \| (?P<p95>[\d.]+) \| (?P<p99>[\d.]+) \| (?P<p99r>baseline|[\d.]+x) \| (?P<alloc>[\d,]+) \|"
                 r" (?P<delta>baseline|[+-]?\d+ B \([^)]*\)) \| (?P<gc>[\d/]+) \| (?P<errors>\d+) \|$")


def num(text):
    return float(text.replace(",", "").rstrip("%x"))


runs = {}
for path in sys.argv[1:]:
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            match = ROW.match(line.strip())
            if not match:
                continue
            row = match.groupdict()
            entry = runs.setdefault(row["scenario"], {"ref": [], "lara": []})
            entry["ref" if row["ratio"] == "baseline" else "lara"].append(row)

def med_range(values, fmt):
    return f"{fmt(statistics.median(values))} ({fmt(min(values))}–{fmt(max(values))})"

print(f"Runs: {len(sys.argv) - 1}\n")
print("| Scenario | Throughput (Lara/Ref) | P99 ratio | Alloc delta B/req | Req/s Lara / Ref | P99 ms Lara / Ref | B/req Lara / Ref | Gen2 Lara / Ref | Errors |")
print("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
for scenario, entry in runs.items():
    ref, lara = entry["ref"], entry["lara"]
    if len(ref) != len(lara) or not ref:
        print(f"| {scenario} | unpaired rows ({len(lara)} vs {len(ref)}) |")
        continue
    ratios = [num(l["ratio"]) for l in lara]
    p99r = [num(l["p99r"]) for l in lara]
    deltas = [num(l["alloc"]) - num(r["alloc"]) for l, r in zip(lara, ref)]
    gen2 = lambda rows: statistics.median(int(r["gc"].split("/")[2]) for r in rows)
    errors = sum(int(r["errors"]) for r in ref + lara)
    print(f"| {scenario} | {med_range(ratios, lambda v: f'{v:.1f}%')} | {med_range(p99r, lambda v: f'{v:.3f}x')} | "
          f"{med_range(deltas, lambda v: f'{v:+.0f}')} | "
          f"{statistics.median(num(l['rps']) for l in lara):,.0f} / {statistics.median(num(r['rps']) for r in ref):,.0f} | "
          f"{statistics.median(num(l['p99']) for l in lara):.2f} / {statistics.median(num(r['p99']) for r in ref):.2f} | "
          f"{statistics.median(num(l['alloc']) for l in lara):,.0f} / {statistics.median(num(r['alloc']) for r in ref):,.0f} | "
          f"{gen2(lara):g} / {gen2(ref):g} | {errors} |")
