#!/usr/bin/env bash
# M6.1 benchmark set (same workloads as M6). Writes raw runner output to docs/evidence/m6.1/.
#   issues    : IssueTracker.LaraNet (from packages) vs IssueTracker.MinimalApi, 64 workers, 3 + 3 reversed pairs
#   inmemory  : PoC controls (health, user read, 3-middleware create), 64 workers, 3 + 3 reversed pairs
#   policy    : M4 PostgreSQL policy routes (explicit maps + string route model binding), 16 workers, 2 pairs
# Requires a Release build of the solution and both samples, and PostgreSQL for the policy suite.
exec bash "$(dirname "$0")/run-pairs.sh" m6.1 2 "$@"
