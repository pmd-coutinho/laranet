#!/usr/bin/env bash
# Regenerates vectors.json, the M17 differential crypto corpus (see generate.py). The tests read only vectors.json.
# Tools (NixOS, temporary shells, no system change): PHP 8.4 for crypt()/password_hash(), Python with pyca/bcrypt
# (OpenBSD bcrypt) and argon2-cffi (libargon2). Recorded with PHP 8.4.28, Python 3.14, bcrypt 5.0.0, argon2-cffi 25.1.0.
#   ./generate.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
nix shell nixpkgs#php84 -c \
  nix shell --impure --expr '(builtins.getFlake "nixpkgs").legacyPackages.${builtins.currentSystem}.python3.withPackages (ps: [ps.bcrypt ps.argon2-cffi])' \
  -c python3 -I "$here/generate.py"
