#!/usr/bin/env bash
# M6.2 benchmark set (same workloads as M6 and M6.1). Writes raw runner output to docs/evidence/m6.2/.
#   issues    : IssueTracker.LaraNet (from packages) vs IssueTracker.MinimalApi, 64 workers, 3 + 3 reversed pairs
#   inmemory  : PoC controls (health, user read, 3-middleware create), 64 workers, 3 + 3 reversed pairs
#   policy    : M4 PostgreSQL policy routes (explicit maps + string route model binding), 16 workers, 3 pairs (M6.1 ran 2)
# Requires a Release build of the solution and both samples, and PostgreSQL for the policy suite.
exec bash "$(dirname "$0")/run-pairs.sh" m6.2 3 "$@"
