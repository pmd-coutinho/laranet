#!/usr/bin/env python3
"""Start a published sample N times; per run record time to first 200 from /health,
contract_check.py result, and VmRSS after the contract run.
Usage: measure.py <label> <binary> <contract_check.py> [runs]"""
import statistics, subprocess, sys, time, urllib.request

label, binary, checker = sys.argv[1:4]
runs = int(sys.argv[4]) if len(sys.argv) > 4 else 5
URL = "http://127.0.0.1:5080/health"
startups, rss, results = [], [], []
for _ in range(runs):
    t0 = time.perf_counter()
    p = subprocess.Popen([binary], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    while True:
        try:
            with urllib.request.urlopen(URL, timeout=1) as r:
                if r.status == 200:
                    break
        except Exception:
            time.sleep(0.002)
    startups.append((time.perf_counter() - t0) * 1000)
    c = subprocess.run([sys.executable, checker], capture_output=True, text=True)
    ok = c.stdout.count("\n  ok ")
    results.append((c.returncode, ok))
    with open(f"/proc/{p.pid}/status") as f:
        rss.append(next(int(l.split()[1]) for l in f if l.startswith("VmRSS")) / 1024)
    p.terminate(); p.wait()
print(f"{label}: contract (exit, ok) per run {results}")
print(f"{label}: startup ms median {statistics.median(startups):.0f} runs {[round(s) for s in startups]}")
print(f"{label}: RSS MiB median {statistics.median(rss):.1f} runs {[round(r, 1) for r in rss]}")
