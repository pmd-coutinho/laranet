"""
The M17 differential crypto corpus: LaraNet's in-house bcrypt and Argon2 against the reference implementations.

Writes vectors.json, which LaraNet.Tests (CryptoCorpusM17Tests) checks with nothing but .NET: no PHP, Python or
libargon2 at test time. Run it through generate.sh, which pins the tools. The inputs come from a seeded PRNG, so a
rerun with the same tool versions rewrites the same file, except the passwordHash section, whose salts PHP picks.

Sections:
  rfc9106       RFC 9106 section 5's vectors (secret key and associated data), checked against libargon2 here.
  argon2        libargon2 (argon2-cffi's argon2_ctx binding): Argon2d/i/id, versions 0x10 and 0x13, 1..7 lanes,
                odd memory sizes, tags of 4..200 bytes, secrets and associated data, 8-bit and NUL bytes.
  crypt         PHP's crypt() (crypt_blowfish) for $2a$, $2b$ and $2y$: 8-bit bytes, NUL, over 72 bytes,
                non-canonical last salt characters.
  openbsd       OpenBSD bcrypt (pyca/bcrypt) for $2a$ and $2b$, with PHP's $2a$ beside it: crypt_blowfish's $2a$
                countermeasure for the old sign-extension bug changes the result for many 8-bit passwords, where
                OpenBSD has no countermeasure. LaraNet follows PHP.
  passwordHash  password_hash() round trips: PHP's bcrypt, argon2i and argon2id hashes with their password_verify
                and password_get_info answers.
"""
import base64
import json
import random
import subprocess
import sys
from importlib.metadata import version as package_version
from pathlib import Path

import bcrypt
from argon2.low_level import core, ffi, lib, Type

HERE = Path(__file__).resolve().parent
ALPHABET = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
TYPES = {0: Type.D, 1: Type.I, 2: Type.ID}
b64 = lambda data: base64.b64encode(data).decode()


def argon2_raw(kind, version, password, salt, m, t, p, length, secret=b"", ad=b""):
    """libargon2's argon2_ctx: the full context, so secrets, associated data and version 0x10 are reachable."""
    keep = []

    def buffer(data):
        if not data:
            return ffi.NULL
        cdata = ffi.new("uint8_t[]", data)
        keep.append(cdata)
        return cdata

    out = ffi.new("uint8_t[]", length)
    ctx = ffi.new("argon2_context *", dict(
        version=version, out=out, outlen=length,
        pwd=buffer(password), pwdlen=len(password),
        salt=buffer(salt), saltlen=len(salt),
        secret=buffer(secret), secretlen=len(secret),
        ad=buffer(ad), adlen=len(ad),
        t_cost=t, m_cost=m, lanes=p, threads=p,
        allocate_cbk=ffi.NULL, free_cbk=ffi.NULL, flags=lib.ARGON2_DEFAULT_FLAGS))
    code = core(ctx, TYPES[kind].value)
    if code != lib.ARGON2_OK:
        raise RuntimeError(f"argon2_ctx failed with {code}")
    return bytes(ffi.buffer(out, length))


def password(r, i, allow_nul=True, max_length=128):
    """Password bytes of eight kinds, cycling with i."""
    kind = i % 8
    if kind == 0:
        data = "".join(r.choice([chr(c) for c in range(32, 127)]) for _ in range(r.randint(0, 20))).encode()
    elif kind == 1:
        data = "".join(r.choice([chr(c) for c in range(32, 127)]) for _ in range(r.randint(50, 100))).encode()
    elif kind == 2:
        data = bytes(r.randint(1, 255) for _ in range(r.randint(1, 30)))
    elif kind == 3:
        chars = bytearray("".join(r.choice(ALPHABET) for _ in range(r.randint(2, 24))).encode())
        for _ in range(r.randint(1, 3)):
            chars[r.randrange(len(chars))] = r.randint(0x80, 0xFF)
        data = bytes(chars)
    elif kind == 4:
        pool = "aé€ßüñ漢字한국어😀🔑Ωж"
        data = "".join(r.choice(pool) for _ in range(r.randint(1, 16))).encode()
    elif kind == 5:
        data = bytes(r.randint(1, 255) for _ in range(r.randint(1, 10))) + b"\0" + bytes(r.randint(0, 255) for _ in range(r.randint(0, 10)))
    elif kind == 6:
        data = bytes(r.randint(0x21, 0xFF) for _ in range(r.choice([71, 72, 73, 100])))
    else:
        data = bytes([r.choice([0xFF, 0x80, 0xAA, 0x55, 0x7F])]) * r.randint(1, 80)
    if not allow_nul:
        data = data.replace(b"\0", b"N")
    return data[:max_length]


def salt22(r, canonical=True):
    chars = [r.choice(ALPHABET) for _ in range(22)]
    if canonical:
        # The 22nd character carries 2 bits: only every 16th one is canonical.
        chars[21] = ALPHABET[ALPHABET.index(chars[21]) & 0x30]
    return "".join(chars)


def main():
    r = random.Random(20261215)
    corpus = {"tools": {
        "python": sys.version.split()[0],
        "bcrypt (pyca, OpenBSD semantics)": package_version("bcrypt"),
        "argon2-cffi (libargon2)": package_version("argon2-cffi"),
    }}

    # RFC 9106 section 5.
    rfc = [
        (0, "512b391b6f1162975371d30919734294f868e3be3984f3c1a13a4db9fabe4acb"),
        (1, "c814d9d1dc7f37aa13f0d77f2494bda1c8de6b016dd388d29952a4c4672b6ce8"),
        (2, "0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659"),
    ]
    corpus["rfc9106"] = []
    for kind, expected in rfc:
        tag = argon2_raw(kind, 0x13, b"\x01" * 32, b"\x02" * 16, 32, 3, 4, 32, b"\x03" * 8, b"\x04" * 12)
        assert tag.hex() == expected, (kind, tag.hex())
        corpus["rfc9106"].append([kind, 0x13, 32, 3, 4, b64(b"\x01" * 32), b64(b"\x02" * 16), b64(b"\x03" * 8), b64(b"\x04" * 12), b64(tag)])

    # libargon2.
    lengths = [4, 5, 16, 31, 32, 33, 63, 64, 65, 100, 127, 128, 129, 200]
    corpus["argon2"] = []
    for i in range(1200):
        kind = i % 3
        version = 0x10 if r.random() < 0.3 else 0x13
        lanes = r.randint(1, 7)
        memory = 8 * lanes + r.randint(0, 200)
        if i % 60 == 0:
            memory = r.randint(1024, 4096)
        iterations = r.randint(1, 3) if memory > 256 else r.randint(1, 6)
        length = r.choice(lengths) if r.random() < 0.5 else r.randint(4, 200)
        salt = bytes(r.randint(0, 255) for _ in range(r.randint(8, 48)))
        secret = bytes(r.randint(0, 255) for _ in range(r.randint(0, 32))) if r.random() < 0.25 else b""
        ad = bytes(r.randint(0, 255) for _ in range(r.randint(0, 40))) if r.random() < 0.25 else b""
        pwd = password(r, i)
        tag = argon2_raw(kind, version, pwd, salt, memory, iterations, lanes, length, secret, ad)
        corpus["argon2"].append([kind, version, memory, iterations, lanes, b64(pwd), b64(salt), b64(secret), b64(ad), b64(tag)])

    # PHP crypt(): every password under $2a$, $2b$ and $2y$ with the same salt.
    crypt_inputs = []
    for i in range(520):
        pwd = password(r, i)
        cost = 6 if i % 100 == 0 else 5 if i % 25 == 0 else 4
        salt = salt22(r, canonical=i % 5 != 0)
        for variant in ("2a", "2b", "2y"):
            crypt_inputs.append([b64(pwd), f"${variant}${cost:02d}${salt}"])

    # OpenBSD bcrypt (pyca): at most 72 bytes and no NUL, which pyca refuses; PHP's $2a$ for the same input.
    openbsd = []
    for i in range(400):
        pwd = password(r, i, allow_nul=False, max_length=72)
        salt = salt22(r)
        openbsd.append((pwd, salt, bcrypt.hashpw(pwd, f"$2a$04${salt}".encode()).decode(), bcrypt.hashpw(pwd, f"$2b$04${salt}".encode()).decode()))
        crypt_inputs.append([b64(pwd), f"$2a$04${salt}"])

    # password_hash() round trips.
    hash_inputs = []
    for i in range(240):
        # LaraNet's Hasher takes a .NET string (form input is UTF-8 text): valid UTF-8 only.
        pwd = password(r, i, allow_nul=False, max_length=100)
        while True:
            try:
                pwd.decode("utf-8")
                break
            except UnicodeDecodeError:
                pwd = password(r, 4, allow_nul=False, max_length=100)  # kind 4: UTF-8 text
        algo = ("2y", "argon2i", "argon2id")[i % 3]
        if algo == "2y":
            options = {"cost": r.choice([4, 4, 5])}
        else:
            threads = r.randint(1, 3)
            options = {"memory_cost": r.randint(8 * threads, 2048), "time_cost": r.randint(1, 3), "threads": threads}
        hash_inputs.append([b64(pwd), algo, options])

    php = subprocess.run(["php", str(HERE / "php-side.php")], input=json.dumps({"crypt": crypt_inputs, "passwordHash": hash_inputs}),
                         capture_output=True, text=True, check=True)
    answers = json.loads(php.stdout)
    corpus["tools"]["php"] = answers["php"]

    crypt_count = len(crypt_inputs) - len(openbsd)
    corpus["crypt"] = [[p, s, h] for (p, s), h in zip(crypt_inputs[:crypt_count], answers["crypt"][:crypt_count])]
    corpus["openbsd"] = [[b64(pwd), salt, a, b, php2a] for (pwd, salt, a, b), php2a in zip(openbsd, answers["crypt"][crypt_count:])]
    corpus["passwordHash"] = [[algo, options, p, answer["hash"], answer["verify"], answer["verifyWrong"], answer["algoName"], answer["options"]]
                              for (p, algo, options), answer in zip(hash_inputs, answers["passwordHash"])]

    countermeasure = sum(1 for _, _, a, _, php2a in corpus["openbsd"] if a != php2a)
    corpus["tools"]["openbsdTwoAThatDifferFromPhp"] = countermeasure

    # One vector per line: a diff shows exactly what changed.
    with open(HERE / "vectors.json", "w", encoding="utf-8") as f:
        f.write("{\n")
        f.write(f' "tools": {json.dumps(corpus["tools"], ensure_ascii=False)},\n')
        sections = ["rfc9106", "argon2", "crypt", "openbsd", "passwordHash"]
        for n, section in enumerate(sections):
            f.write(f' "{section}": [\n')
            rows = corpus[section]
            for k, row in enumerate(rows):
                f.write("  " + json.dumps(row, separators=(",", ":"), ensure_ascii=False) + ("," if k < len(rows) - 1 else "") + "\n")
            f.write(" ]" + ("," if n < len(sections) - 1 else "") + "\n")
        f.write("}\n")
    counts = {s: len(corpus[s]) for s in ["rfc9106", "argon2", "crypt", "openbsd", "passwordHash"]}
    print(f"vectors.json: {counts}, OpenBSD $2a$ differing from PHP: {countermeasure}", file=sys.stderr)


if __name__ == "__main__":
    main()
