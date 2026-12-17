#!/usr/bin/env bash
# Follow-up finding 2: records how PHP 8.4's $_FILES and Laravel 12's $request->file('photos') / validator treat file
# part names (photos[], photos[k], plain repeats, letter case, nesting, empty file inputs) in
# recorded/form-files.txt. StorageFormFileKeysM20Tests and D18 in docs/parity/storage.md follow it.
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer nixpkgs#curl nixpkgs#python3 -c ./record-form-files.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
port="${PORT:-18765}"
work="$(mktemp -d)"
trap 'kill "${server:-0}" 2>/dev/null || true; rm -rf "$work"' EXIT
cd "$work"
printf 'not an image' > bad.txt
printf 'xa' > a.txt
printf 'xb' > b.txt
printf 'x1' > 1.txt; printf 'x2' > 2.txt; printf 'x3' > 3.txt; printf 'x4' > 4.txt
python3 -I -c '
import struct, zlib
def chunk(t, d): return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)
raw = b"".join(b"\x00" + b"\x00\x00\x00" * 4 for _ in range(4))
open("ok.png", "wb").write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 4, 4, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))
'
php -S "127.0.0.1:$port" -t "$here/form-files" >"$work/server.log" 2>&1 &
server=$!
sleep 1.5
url="http://127.0.0.1:$port/index.php"
out="$here/recorded/form-files.txt.tmp"
: > "$out"
run() { local label="$1"; shift; printf '%s\t%s' "$label" "$(curl -s "$url" "$@")" >> "$out"; printf '\n' >> "$out"; }
run "photos,photos[],photos,PHOTOS[]" -F 'photos=@1.txt' -F 'photos[]=@2.txt' -F 'photos=@3.txt' -F 'PHOTOS[]=@4.txt'
run "photos[0],photos[1]" -F 'photos[0]=@a.txt' -F 'photos[1]=@b.txt'
run "photos[a]" -F 'photos[a]=@a.txt'
run "photos[][x]" -F 'photos[][x]=@a.txt'
run "photos[a][b]" -F 'photos[a][b]=@a.txt'
run "photos[],photos[1]" -F 'photos[]=@a.txt' -F 'photos[1]=@b.txt'
run "photos[1],photos[]" -F 'photos[1]=@a.txt' -F 'photos[]=@b.txt'
run "photos[0],photos[0]" -F 'photos[0]=@a.txt' -F 'photos[0]=@b.txt'
run "photos[],photos" -F 'photos[]=@a.txt' -F 'photos=@b.txt'
run "photos,photos[]" -F 'photos=@a.txt' -F 'photos[]=@b.txt'
run "photos,photos" -F 'photos=@a.txt' -F 'photos=@b.txt'
run "photos[a]=bad,photos[5]=bad" -F 'photos[a]=@bad.txt;filename=bad.png' -F 'photos[5]=@bad.txt;filename=bad5.png'
run "photos[]=ok,photos[]=bad" -F 'photos[]=@ok.png' -F 'photos[]=@bad.txt;filename=bad.png'
run "photos[1]=ok,photos[]=bad" -F 'photos[1]=@ok.png' -F 'photos[]=@bad.txt;filename=bad.png'
run "photo.s[] (a dot in the base name)" -F 'photo.s[]=@a.txt'
run "avatar,avatar" -F 'avatar=@a.txt' -F 'avatar=@b.txt'
run "avatar[]" -F 'avatar[]=@a.txt'
run "avatar[],avatar" -F 'avatar[]=@a.txt' -F 'avatar=@b.txt'
run "AVATAR" -F 'AVATAR=@a.txt'
run "avatar[x][y]" -F 'avatar[x][y]=@a.txt'
run "photos[9223372036854775807],photos[]" -F 'photos[9223372036854775807]=@a.txt' -F 'photos[]=@b.txt'
run "photos[ 1],photos[TAB2] (whitespace before an index)" -F 'photos[ 1]=@a.txt' -F $'photos[\t2]=@b.txt'
run "photos[ ],photos[ ]" -F 'photos[ ]=@a.txt' -F 'photos[ ]=@b.txt'
run "photos[a]x" -F 'photos[a]x=@a.txt'
run "photos[a]]" -F 'photos[a]]=@a.txt'
run "photos[[a]" -F 'photos[[a]=@a.txt'
run "photos[ (unclosed)" -F 'photos[=@a.txt'
# Empty file inputs (filename=""), which curl -F cannot send.
python3 -I - "$port" >> "$out" <<'PY'
import http.client, sys
port = int(sys.argv[1])
def post(label, parts):
    boundary = "laranet-form-files"
    body = b""
    for name, filename, data in parts:
        disposition = f'form-data; name="{name}"; filename="{filename}"'
        body += f"--{boundary}\r\nContent-Disposition: {disposition}\r\nContent-Type: application/octet-stream\r\n\r\n".encode() + data + b"\r\n"
    body += f"--{boundary}--\r\n".encode()
    connection = http.client.HTTPConnection("127.0.0.1", port)
    connection.request("POST", "/index.php", body, {"Content-Type": f"multipart/form-data; boundary={boundary}"})
    print(label + "\t" + connection.getresponse().read().decode().strip())
post("photos[]=(empty),photos[]=a", [("photos[]", "", b""), ("photos[]", "a.txt", b"x")])
post("photos[]=a,photos[]=(empty),photos[]=b", [("photos[]", "a.txt", b"x"), ("photos[]", "", b""), ("photos[]", "b.txt", b"y")])
post("photos[]=(empty) only", [("photos[]", "", b"")])
PY
mv "$out" "$here/recorded/form-files.txt"
echo "recorded/form-files.txt written" >&2
