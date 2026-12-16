#!/usr/bin/env python3
"""Absolute numbers per scenario from load-runner logs, pooled over runs and engines.

Used for A/A suites (for example `--suite inertia`), where both hosts run the same build and the question is the cost
of a workload, not a ratio. Usage: summarize_absolute.py <evidence-dir> <file-prefix>
"""
import re
import statistics
import sys
from pathlib import Path

ROW = re.compile(r"^\| (?P<scenario>[^|]+?) \| (?P<engine>[^|]+?) \| (?P<rest>.*)\|\s*$")


def num(text):
    text = text.replace("*", "").replace(",", "").strip()
    try:
        return float(text)
    except ValueError:
        return None


def main():
    folder, prefix = Path(sys.argv[1]), sys.argv[2]
    load = {}
    sql = {}
    aa = {}
    files = sorted(folder.glob(f"{prefix}-run*.txt"))
    for path in files:
        section = None
        for line in path.read_text().splitlines():
            if line.startswith("| Scenario | Engine | Req/sec"):
                section = "load"
                continue
            if line.startswith("| Scenario | Engine | Cmds/Req"):
                section = "sql"
                continue
            m = ROW.match(line)
            if not m or line.startswith("|---"):
                continue
            cells = [c.strip() for c in m.group("rest").split("|")]
            scenario = m.group("scenario").strip()
            if section == "load" and len(cells) >= 9:
                rps, _, p50, _, p99 = (num(c) for c in cells[:5])
                alloc = num(cells[6])
                if rps is None:
                    continue
                load.setdefault(scenario, []).append((rps, p50, p99, alloc))
                pct = cells[1].replace("*", "").rstrip("%")
                if num(pct) is not None:
                    aa.setdefault(scenario, []).append(num(pct) / 100)
            elif section == "sql" and cells:
                value = num(cells[0])
                if value is not None:
                    sql.setdefault(scenario, []).append(value)
    print(f"Runs: {len(files)} ({', '.join(p.stem for p in files)}). Each value is the median over every run and both hosts.\n")
    print("| Scenario | Req/s | P50 ms | P99 ms | B/req | SQL/req | A/A ratio median (range) |")
    print("|---|---:|---:|---:|---:|---:|---:|")
    for scenario, rows in load.items():
        med = lambda i: statistics.median(r[i] for r in rows if r[i] is not None)
        ratios = aa.get(scenario, [])
        spread = (f"{statistics.median(ratios):.1%} ({min(ratios):.1%}–{max(ratios):.1%})" if ratios else "—")
        cmds = statistics.median(sql[scenario]) if scenario in sql else float("nan")
        print(f"| {scenario} | {med(0):,.0f} | {med(1):.2f} | {med(2):.2f} | {med(3):,.0f} | {cmds:.2f} | {spread} |")


if __name__ == "__main__":
    main()
