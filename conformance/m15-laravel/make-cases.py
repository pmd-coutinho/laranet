#!/usr/bin/env python3
# Some cases ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: tests/Validation/ValidationValidatorTest.php.
# See THIRD-PARTY-NOTICES.md.
"""M15 conformance corpus: writes cases.json.

Each case is data, rules and optional custom messages, attribute names, translator lines and options. laravel.php runs
every case through Laravel's real Validator and records the outcome in recorded/laravel.json; ValidationConformanceM15Tests
runs the same cases through LaraNet. Regenerate with `python3 make-cases.py`, then ./run-laravel.sh.

Values: plain JSON. {"$file": "<name>"} is an uploaded file from the "files" section. In rule lists, {"$rule": ...} is a
rule object built with Laravel's Rule/Password/File builders and LaraNet's Rule builders (see laravel.php).
"""
import base64
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
MISSING = object()

images = json.load(open(os.path.join(HERE, "fixtures.json")))


def b64(text):
    return base64.b64encode(text.encode("utf-8") if isinstance(text, str) else text).decode("ascii")


FILES = {
    "png": {"name": "photo.png", "b64": images["png"]},          # 10x20
    "jpg": {"name": "photo.jpg", "b64": images["jpg"]},          # 12x8
    "gif": {"name": "anim.gif", "b64": images["gif"]},           # 4x4
    "webp": {"name": "pic.webp", "b64": images["webp"]},         # 12x8
    "bmp": {"name": "pic.bmp", "b64": images["bmp"]},            # 4x4
    "square": {"name": "square.png", "b64": images["square"]},   # 30x30
    "pngAsTxt": {"name": "photo.txt", "b64": images["png"]},
    "txt": {"name": "notes.txt", "b64": b64("hello world\n")},
    "csv": {"name": "data.csv", "b64": b64("a,b\n1,2\n")},
    "pdf": {"name": "doc.pdf", "b64": b64("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n")},
    "svg": {"name": "icon.svg", "b64": b64('<svg xmlns="http://www.w3.org/2000/svg" width="30" height="40"></svg>')},
    "php": {"name": "shell.php", "b64": b64("<?php echo 1;\n")},
    "phpAsTxt": {"name": "shell.txt", "b64": b64("<?php echo 1;\n")},
    "json": {"name": "data.json", "b64": b64('{"a": 1}\n')},
    "big": {"name": "big.txt", "b64": b64("a" * 3000)},
    "latin1": {"name": "latin.txt", "b64": base64.b64encode(b"caf\xe9\n").decode("ascii")},
    "noext": {"name": "README", "b64": b64("plain text\n")},
    "failed": {"name": "huge.png", "b64": "", "failed": True},
}


def f(name):
    return {"$file": name}


# The value matrix: every parameterless rule meets each value, and parameterized ones a smaller set.
VALUES = {
    "missing": MISSING,
    "null": None,
    "empty": "",
    "space": " ",
    "abc": "abc",
    "ABC": "ABC",
    "mixed": "Abc1",
    "dash": "a-b_c",
    "utf": "été",
    "s123": "123",
    "i123": 123,
    "i0": 0,
    "s0": "0",
    "i1": 1,
    "s1": "1",
    "neg": "-5",
    "f15": 1.5,
    "s15": "1.5",
    "exp": "1e3",
    "padded": " 12 ",
    "hex": "0x1A",
    "true": True,
    "false": False,
    "strue": "true",
    "on": "on",
    "no": "no",
    "list": [1, 2, 3],
    "map": {"a": 1, "b": 2},
    "emptylist": [],
    "email": "taylor@laravel.com",
    "url": "https://laravel.com/docs?x=1#y",
    "date": "2024-02-29",
    "datetime": "2024-02-29 13:45:00",
    "uuid": "a0a2a2d2-0b87-4a18-83f2-2529882be2de",
    "ulid": "01ARZ3NDEKTSV4RRFFQ69G5FAV",
    "ip4": "192.168.0.1",
    "ip6": "2001:db8::1",
    "json": '{"a":1}',
    "png": f("png"),
    "txt": f("txt"),
}

SMALL = ["missing", "null", "empty", "abc", "s123", "i123", "i0", "f15", "s15", "true", "list", "map", "emptylist", "png", "txt", "utf", "padded"]

cases = []
ids = set()


def case(id, data, rules, **options):
    assert id not in ids, id
    ids.add(id)
    entry = {"id": id, "data": data, "rules": rules}
    entry.update({k: v for k, v in options.items() if v is not None})
    cases.append(entry)


def matrix(rule, values=None, field="field", extra=None, suffix=""):
    for name in values or VALUES:
        value = VALUES[name]
        data = dict(extra or {})
        if value is not MISSING:
            data[field] = value
        case(f"matrix/{rule}{suffix}/{name}", data, {field: rule})


# ------------------------------------------------------------------------------------------- parameterless rules

for rule in [
    "accepted", "active_url", "alpha", "alpha:ascii", "alpha_dash", "alpha_dash:ascii", "alpha_num", "alpha_num:ascii",
    "array", "ascii", "boolean", "boolean:strict", "date", "declined", "email", "file", "filled", "hex_color", "image",
    "integer", "integer:strict", "ip", "ipv4", "ipv6", "json", "list", "lowercase", "mac_address", "missing", "nullable",
    "numeric", "numeric:strict", "present", "prohibited", "required", "string", "timezone", "ulid", "uppercase", "url",
    "uuid", "distinct", "sometimes", "bail", "exclude",
]:
    # active_url and email:dns look names up in DNS: the corpus keeps to cases that fail before any lookup.
    matrix(rule, None if rule != "active_url" else ["missing", "null", "empty", "abc", "i123", "list"])

# Combined with string/nullable/sometimes to show implicit and optional behaviour.
for rule in ["nullable|integer", "sometimes|required", "sometimes|integer", "nullable|string|min:2", "required|string",
             "string|nullable", "filled|integer", "present|nullable", "required|array", "integer|nullable"]:
    matrix(rule, SMALL)

# ------------------------------------------------------------------------------------------- size rules

for rule in ["size:3", "size:0", "min:2", "max:2", "between:1,3", "min:1.5", "max:0", "size:1.5", "between:-1,1",
             "numeric|size:3", "numeric|min:2", "integer|max:100", "string|size:3", "array|size:3", "array|max:1",
             "file|max:1", "file|min:2", "file|between:0,0.1", "max:10|numeric", "min:1e2", "size:123"]:
    matrix(rule, SMALL + ["exp", "neg", "ABC", "s0", "space"])

for size_case, value in [("bigfile", f("big")), ("hugeint", 10 ** 20), ("hugestr", "1" * 30), ("tinyfloat", 1e-7),
                         ("negzero", "-0"), ("exp-big", "1e1001"), ("exp-small", "1e-1001"), ("decimal", "2.50"),
                         ("plus", "+2"), ("float-int", 2.0), ("str-space-num", "2 "), ("leading-dot", ".5")]:
    for rule in ["numeric|size:2", "numeric|min:2", "numeric|max:2", "max:2", "min:2", "file|max:2", "integer|between:1,3"]:
        case(f"size/{size_case}/{rule}", {"field": value}, {"field": rule})

# gt/gte/lt/lte against another field and against a number.
GT_OTHERS = {"num5": 5, "str5": "5", "strabc": "abc", "list2": [1, 2], "f25": 2.5, "file": f("txt"), "null": None}
for rule in ["gt", "gte", "lt", "lte"]:
    for other_name, other in GT_OTHERS.items():
        for value_name in ["i123", "s123", "abc", "list", "f15", "i0", "null", "txt", "utf"]:
            case(f"compare/{rule}/{other_name}/{value_name}", {"field": VALUES[value_name], "other": other},
                 {"field": f"{rule}:other"})
            case(f"compare/{rule}-numeric/{other_name}/{value_name}", {"field": VALUES[value_name], "other": other},
                 {"field": f"numeric|{rule}:other"})
    for number in ["5", "1.5", "-1", "0"]:
        matrix(f"{rule}:{number}", SMALL)
        matrix(f"numeric|{rule}:{number}", SMALL)
    matrix(f"{rule}:missingfield", ["i123", "abc", "list"])

# ------------------------------------------------------------------------------------------- digits

for rule in ["digits:3", "digits_between:2,4", "max_digits:2", "min_digits:2", "decimal:2", "decimal:0,1",
             "decimal:1,3", "multiple_of:3", "multiple_of:0.5", "multiple_of:0", "multiple_of:-2"]:
    matrix(rule, SMALL + ["neg", "exp", "hex", "s0", "i1"])
for value in ["1.00", "1.0", "-1.5", "+1.5", "1.", ".5", "001", "1e2", "12.345", "0.30000000000000004", "9.9999999999999999999"]:
    for rule in ["decimal:2", "decimal:1,3", "multiple_of:0.1", "multiple_of:3", "digits:3", "integer", "numeric"]:
        case(f"digits/{value}/{rule}", {"field": value}, {"field": rule})
for value in [0.3, 0.1, 7.5, 9.0, 1e16]:
    for rule in ["multiple_of:0.1", "multiple_of:1.5", "multiple_of:3"]:
        case(f"multiple/{value}/{rule}", {"field": value}, {"field": rule})

# ------------------------------------------------------------------------------------------- strings

for rule in ["starts_with:ab,x", "ends_with:bc,1", "doesnt_start_with:ab", "doesnt_end_with:c", "in:abc,123,1",
             "not_in:abc,123", "in:1,true", "in:0", "not_in:0", "contains:1", "contains:a", "doesnt_contain:2",
             "in_array_keys:a,x", "required_array_keys:a,b", "array:a,b", "array:a", "regex:/^[a-z]+$/",
             "regex:/^\\d+$/u", "not_regex:/a/i", "regex:/^.{3}$/u", "regex:/^abc$/D", "regex:#^1#", "regex:{^[0-9]+$}",
             "regex:/^\\w+$/", "regex:/^\\w+$/u", "regex:/^[[:alpha:]]+$/", "regex:/^a++b?$/", "lowercase|alpha",
             "encoding:UTF-8", "encoding:ISO-8859-1", "uuid:4", "uuid:7", "uuid:nil", "uuid:max", "uuid:0"]:
    matrix(rule, SMALL + ["ABC", "mixed", "dash", "s1", "i1", "uuid"])

for value in ["Ünïcödé", "ÄBC", "ǅ", "日本", "abc\n", "a b", "abc123", "123abc", "a_b-c", "١٢٣", "𝔘nicode", "x²"]:
    for rule in ["alpha", "alpha:ascii", "alpha_num", "alpha_num:ascii", "alpha_dash", "alpha_dash:ascii", "ascii",
                 "lowercase", "uppercase", "string|size:3", "max:2", "regex:/^\\w+$/u", "regex:/^\\w+$/"]:
        case(f"strings/{value}/{rule}", {"field": value}, {"field": rule})

# ------------------------------------------------------------------------------------------- formats

EMAILS = [
    "taylor@laravel.com", "taylor@localhost", "taylor.otwell@laravel.co.uk", "taylor+tag@laravel.com",
    "\"taylor otwell\"@laravel.com", "taylor@[127.0.0.1]", "taylor@[IPv6:2001:db8::1]", "taylor@-laravel.com",
    "taylor@laravel-.com", ".taylor@laravel.com", "taylor.@laravel.com", "tay..lor@laravel.com", "taylor@laravel..com",
    "taylor@laravel.com.", "taylor", "@laravel.com", "taylor@", "taylor@@laravel.com", "tay lor@laravel.com",
    "taylor@lara vel.com", "täylor@laravel.com", "taylor@läravel.com", "taylor@laravel.c", "(comment)taylor@laravel.com",
    "taylor(comment)@laravel.com", "taylor@laravel.com(comment)", "a" * 65 + "@laravel.com", "taylor@" + "a" * 64 + ".com",
    "taylor@" + "a" * 63 + ".com", "x@" + ("a" * 60 + ".") * 4 + "com", "taylor@laravel.com\n", "taylor\\@x@laravel.com",
    "user@sub_domain.com", "user@123.123.123.123", "user@xn--bcher-kva.ch", "\"\"@laravel.com", "a\"b@laravel.com",
    "test@laravel.com ", " test@laravel.com", "test@ laravel.com", "!#$%&'*+-/=?^_`{|}~@laravel.com", "τest@laravel.com",
    "test@laravel.com>", "<test@laravel.com>", "test@laravel,com", "test@[1.2.3.4", "test@[1.2.3.4]x", "a@b",
    "Taylor <taylor@laravel.com>", "taylor@laravel.com;", "😀@laravel.com", "test@laravel.com ",
]
for i, email in enumerate(EMAILS):
    for rule in ["email", "email:rfc", "email:strict", "email:filter", "email:filter_unicode", "email:rfc,filter",
                 "email:spoof"]:
        case(f"email/{i}/{rule}", {"field": email}, {"field": rule})
for rule in ["email:dns", "email:rfc,dns"]:
    for email in ["taylor@localhost", "taylor@laravel.test", "taylor@x.invalid", "taylor"]:
        case(f"email-dns/{email}/{rule}", {"field": email}, {"field": rule})
for email in ["tаylor@laravel.com", "taylor@laravel.com", "ταylor@laravel.com", "日本@例え.jp"]:
    case(f"email-spoof/{email}", {"field": email}, {"field": "email:spoof"})

URLS = [
    "https://laravel.com", "http://laravel.com/docs/12.x/validation#rule-url", "laravel.com", "//laravel.com",
    "https://", "https://localhost", "https://localhost:8000/path", "ftp://user:pass@ftp.example.com/x",
    "https://[2001:db8::1]:8080/", "https://192.168.0.1/", "https://999.999.999.999/", "https://ex ample.com",
    "https://example.com/a b", "https://例え.jp/パス", "https://xn--r8jz45g.jp", "https://example.com:abc",
    "mailto:taylor@laravel.com", "javascript:alert(1)", "https://example.com/?q=a&b[]=1", "https://example.com/%zz",
    "https://example.com/%20", "HTTPS://EXAMPLE.COM", "https://under_score.example.com", "https://-dash.com",
    "https://example.com.", "https://a.b-c.d", "https://example.com/\n", "custom://example.com", "https://.com",
    "https://e", "http://user@example.com", "http://a:b:c@example.com", "https://example.com#frag#frag",
    "https://example.com/path?query=with space",
]
for i, url in enumerate(URLS):
    for rule in ["url", "url:http,https", "url:custom", "active_url" if url in ("laravel.com", "//laravel.com", "https://") else "url:ftp"]:
        case(f"url/{i}/{rule}", {"field": url}, {"field": rule})

IPS = ["127.0.0.1", "0.0.0.0", "255.255.255.255", "256.0.0.1", "1.2.3", "01.2.3.4", "1.2.3.4 ", "::1", "::", "2001:db8::1",
       "2001:db8:0:0:0:0:2:1", "2001:db8::2::1", "::ffff:192.168.0.1", "fe80::1%eth0", "1:2:3:4:5:6:7:8", "1:2:3:4:5:6:7:8:9",
       "gggg::1", "1.2.3.04", "::ffff:1.2.3.256", "[::1]", "1::", ":1::"]
for ip in IPS:
    for rule in ["ip", "ipv4", "ipv6"]:
        case(f"ip/{ip}/{rule}", {"field": ip}, {"field": rule})

MACS = ["00:1A:2B:3C:4D:5E", "00-1a-2b-3c-4d-5e", "001A.2B3C.4D5E", "00:1A:2B:3C:4D", "00:1A:2B:3C:4D:5G", "001A2B3C4D5E",
        "00:1a-2b:3c:4d:5e", "0:1A:2B:3C:4D:5E"]
for mac in MACS:
    case(f"mac/{mac}", {"field": mac}, {"field": "mac_address"})

UUIDS = ["a0a2a2d2-0b87-4a18-83f2-2529882be2de", "A0A2A2D2-0B87-4A18-83F2-2529882BE2DE", "00000000-0000-0000-0000-000000000000",
         "ffffffff-ffff-ffff-ffff-ffffffffffff", "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF", "a0a2a2d20b874a1883f22529882be2de",
         "{a0a2a2d2-0b87-4a18-83f2-2529882be2de}", "urn:uuid:a0a2a2d2-0b87-4a18-83f2-2529882be2de",
         "01890a5d-ac96-774b-bcce-b302099a8057", "a0a2a2d2-0b87-1a18-83f2-2529882be2de", "a0a2a2d2-0b87-4a18-03f2-2529882be2de",
         "a0a2a2d2-0b87-9a18-83f2-2529882be2de", "a0a2a2d2-0b87-4a18-83f2-2529882be2d", "g0a2a2d2-0b87-4a18-83f2-2529882be2de",
         "a0a2a2d2-0b87-4a18-83f2-2529882be2de\n"]
for uuid in UUIDS:
    for rule in ["uuid", "uuid:4", "uuid:1", "uuid:7", "uuid:nil", "uuid:max", "uuid:0", "uuid:9"]:
        case(f"uuid/{uuid}/{rule}", {"field": uuid}, {"field": rule})

for ulid in ["01ARZ3NDEKTSV4RRFFQ69G5FAV", "01arz3ndektsv4rrffq69g5fav", "81ARZ3NDEKTSV4RRFFQ69G5FAV", "01ARZ3NDEKTSV4RRFFQ69G5FA",
             "01ARZ3NDEKTSV4RRFFQ69G5FAU", "7ZZZZZZZZZZZZZZZZZZZZZZZZZ", "01ARZ3NDEKTSV4RRFFQ69G5FAI"]:
    case(f"ulid/{ulid}", {"field": ulid}, {"field": "ulid"})

for color in ["#fff", "#FFF", "#ffff", "#ffffff", "#ffffffff", "fff", "#ggg", "#12345", "#1234567", " #fff"]:
    case(f"hex/{color}", {"field": color}, {"field": "hex_color"})

for value in ['{"a":1}', "[1,2]", "1", "\"x\"", "null", "true", "{a:1}", "", "[", "1e999", '{"a":1}x', " {} "]:
    case(f"json/{value}", {"field": value}, {"field": "json"})

for zone in ["UTC", "utc", "Europe/Lisbon", "europe/lisbon", "America/Argentina/Buenos_Aires", "US/Eastern", "GMT", "Etc/GMT+1",
             "Mars/Olympus", "Europe/Kyiv", "Europe/Kiev", "Asia/Calcutta", "Asia/Kolkata", ""]:
    for rule in ["timezone", "timezone:all", "timezone:all_with_bc", "timezone:Europe", "timezone:per_country,PT",
                 "timezone:per_country,us", "timezone:utc", "timezone:america"]:
        case(f"timezone/{zone}/{rule}", {"field": zone}, {"field": rule})

# ------------------------------------------------------------------------------------------- booleans

for value in [True, False, 1, 0, "1", "0", "true", "false", "yes", "no", "on", "off", 2, "TRUE", 1.0, 0.0, None, "", [1]]:
    for rule in ["boolean", "boolean:strict", "accepted", "declined", "required|boolean"]:
        case(f"bool/{json.dumps(value)}/{rule}", {"field": value}, {"field": rule})

# ------------------------------------------------------------------------------------------- dates

DATES = ["2024-02-29", "2023-02-29", "2024-13-01", "2024-01-01 10:00", "2024-01-01T10:00:00Z", "2024-01-01T10:00:00+02:00",
         "01/02/2024", "02.01.2024", "1 January 2024", "Jan 1 2024", "today", "tomorrow", "yesterday", "now", "+1 day",
         "next monday", "last day of february 2024", "@1700000000", "1700000000", "2024", "10:00", "not a date", "",
         "2024-1-1", "0000-00-00", "2024-01-01 25:00", "first monday of january 2024", "2024-W05", "20240101"]
for value in DATES:
    for rule in ["date", "date_format:Y-m-d", "date_format:Y-m-d H:i", "date_format:d/m/Y", "date_format:Y-m-d,d/m/Y",
                 "date_format:U", "date_format:!Y-m-d", "date_format:D, d M Y", "date_format:Y-m-d\\TH:i:sP",
                 "after:2024-01-01", "before:2024-06-01", "after_or_equal:2024-02-29", "before_or_equal:2024-02-29",
                 "date_equals:2024-02-29", "after:yesterday", "before:tomorrow", "date|after:2000-01-01",
                 "date_format:Y-m-d|after:2024-01-01", "after:not a date", "date_equals:today"]:
        case(f"date/{value}/{rule}", {"field": value}, {"field": rule})
for value in ["2024-01-01", "2024-03-01", "2024-02-29", "nope", None, ""]:
    for rule in ["after:start", "before:start", "after_or_equal:start", "date_equals:start", "date_format:Y-m-d|after:start"]:
        for start in ["2024-02-29", "nope", None]:
            case(f"date-field/{value}/{rule}/{start}", {"field": value, "start": start}, {"field": rule})
        case(f"date-field/{value}/{rule}/missing", {"field": value}, {"field": rule})
for value in [1700000000, 1.5, ["2024-01-01"], True]:
    for rule in ["date", "after:2000-01-01", "date_format:U"]:
        case(f"date-type/{json.dumps(value)}/{rule}", {"field": value}, {"field": rule})
for fmt, values in {
    "Y-m-d H:i:s": ["2024-02-29 13:45:00", "2024-02-29 13:45", "2024-02-29 24:00:00"],
    "H:i": ["13:45", "1:45", "25:00", "13:60"],
    "d M Y": ["29 Feb 2024", "29 feb 2024", "29 February 2024"],
    "j/n/y": ["1/2/24", "01/02/24", "1/2/2024"],
    "Y-m-d\\TH:i:s.uP": ["2024-02-29T13:45:00.123456+00:00", "2024-02-29T13:45:00+00:00"],
    "l jS F Y": ["Thursday 29th February 2024", "Friday 29th February 2024"],
    "Y-m-d e": ["2024-02-29 Europe/Lisbon", "2024-02-29 UTC"],
    "G:i A": ["1:45 PM", "13:45 PM", "1:45 pm"],
    "Ymd": ["20240229", "2024229"],
    "Y-z": ["2024-59", "2024-366"],
}.items():
    for value in values:
        case(f"date-format/{fmt}/{value}", {"field": value}, {"field": f"date_format:{fmt}"})

# ------------------------------------------------------------------------------------------- files

FILE_VALUES = ["png", "jpg", "gif", "webp", "bmp", "square", "pngAsTxt", "txt", "csv", "pdf", "svg", "php", "phpAsTxt",
               "json", "big", "latin1", "noext", "failed"]
for rule in ["file", "image", "image:allow_svg", "mimes:png,jpg", "mimes:jpeg", "mimes:txt", "mimes:csv,txt", "mimes:svg",
             "mimes:php", "mimes:bin", "mimetypes:image/png", "mimetypes:image/*", "mimetypes:text/plain",
             "extensions:png,jpg", "extensions:txt", "extensions:PNG", "max:1", "min:1", "size:0", "between:1,5",
             "dimensions:min_width=10", "dimensions:width=10,height=20", "dimensions:max_width=11,max_height=11",
             "dimensions:ratio=1/2", "dimensions:ratio=1", "dimensions:ratio=3/2", "dimensions:min_ratio=1/2,max_ratio=1",
             "dimensions:width=30,height=40", "encoding:UTF-8", "encoding:ASCII", "encoding:ISO-8859-1", "required|file",
             "nullable|image", "image|max:1", "file|mimes:png|max:2", "string"]:
    for name in FILE_VALUES:
        case(f"files/{rule}/{name}", {"field": f(name)}, {"field": rule})
for rule in ["image", "mimes:png", "file", "dimensions:min_width=1", "max:1", "extensions:png"]:
    for name in ["abc", "i123", "list", "null", "empty"]:
        case(f"files-nonfile/{rule}/{name}", {"field": VALUES[name]}, {"field": rule})
case("files/list-of-files", {"photos": [f("png"), f("jpg"), f("txt")]}, {"photos": "array|max:2", "photos.*": "image|max:1"})
case("files/nested", {"user": {"avatar": f("svg")}}, {"user.avatar": "required|image"})
case("files/required-failed", {"field": f("failed")}, {"field": "required"})
case("files/nullable-failed", {"field": f("failed")}, {"field": "nullable|max:1"})

# ------------------------------------------------------------------------------------------- dependent rules

OTHERS = {
    "missing": MISSING, "null": None, "empty": "", "foo": "foo", "bar": "bar", "true": True, "false": False, "s1": "1",
    "i1": 1, "s0": "0", "i0": 0, "yes": "yes", "list": ["foo"], "emptylist": [],
}
DEPENDENT = [
    "required_if:other,foo", "required_if:other,foo,bar", "required_if:other,null", "required_if:other,true",
    "required_if:other,1", "required_if:other,false", "required_unless:other,foo", "required_unless:other,null",
    "required_with:other", "required_with_all:other,third", "required_without:other", "required_without_all:other,third",
    "required_if_accepted:other", "required_if_declined:other", "accepted_if:other,foo", "declined_if:other,foo",
    "prohibited_if:other,foo", "prohibited_unless:other,foo", "prohibited_if_accepted:other", "prohibited_if_declined:other",
    "prohibits:other", "present_if:other,foo", "present_unless:other,foo", "present_with:other", "present_with_all:other,third",
    "missing_if:other,foo", "missing_unless:other,foo", "missing_with:other", "missing_with_all:other,third",
    "exclude_if:other,foo", "exclude_unless:other,foo", "exclude_with:other", "exclude_without:other",
    "same:other", "different:other", "confirmed", "confirmed:other", "in_array:other.*", "in_array:other",
    "exclude_if:other,foo|required", "exclude_unless:other,foo|integer", "exclude_without:other|required",
]
for rule in DEPENDENT:
    for field_name in ["missing", "null", "empty", "foo", "s1", "true", "list"]:
        for other_name in ["missing", "null", "empty", "foo", "bar", "true", "false", "s1", "i1", "s0", "yes", "list"]:
            data = {}
            if OTHERS[field_name] is not MISSING:
                data["field"] = OTHERS[field_name]
            if OTHERS[other_name] is not MISSING:
                data["other"] = OTHERS[other_name]
                data["field_confirmation"] = OTHERS[other_name]
            case(f"dependent/{rule}/{field_name}/{other_name}", data, {"field": rule})
for rule in ["required_with_all:other,third", "required_without_all:other,third", "present_with_all:other,third",
             "missing_with_all:other,third", "prohibits:other,third"]:
    for combo in [{}, {"other": "x"}, {"third": "x"}, {"other": "x", "third": "x"}, {"other": "", "third": "x"}]:
        for value in [MISSING, "", "v"]:
            data = dict(combo)
            if value is not MISSING:
                data["field"] = value
            case(f"dependent-all/{rule}/{json.dumps(combo)}/{'missing' if value is MISSING else json.dumps(value)}", data,
                 {"field": rule})

# required_if with booleans, numbers and nested fields (Laravel's convertValuesToBoolean / convertValuesToNull).
for other in [True, False, "true", "false", 1, 0, "1", "0", None, "null", "NULL"]:
    for rule in ["required_if:other,true", "required_if:other,false", "required_if:other,null", "required_if:other,1",
                 "required_unless:other,true", "prohibited_if:other,true", "required_if:other,0"]:
        rules = {"field": rule}
        case(f"bool-dependent/{json.dumps(other)}/{rule}", {"other": other}, rules)
        rules = {"other": "boolean", "field": rule}
        case(f"bool-dependent/{json.dumps(other)}/{rule}/with-boolean", {"other": other}, rules)
        rules = {"other": "nullable", "field": rule}
        case(f"bool-dependent/{json.dumps(other)}/{rule}/with-nullable", {"other": other}, rules)

# ------------------------------------------------------------------------------------------- arrays and wildcards

case("wild/basic", {"users": [{"name": "a"}, {"name": ""}, {}]}, {"users.*.name": "required|string"})
case("wild/nested", {"users": [{"tags": ["a", "", 3]}, {"tags": "x"}]}, {"users.*.tags.*": "required|string"})
case("wild/empty", {"users": []}, {"users.*.name": "required"})
case("wild/missing-parent", {}, {"users.*.name": "required"})
case("wild/scalar-parent", {"users": "x"}, {"users.*.name": "required"})
case("wild/map", {"users": {"x": {"name": 1}, "y": {"name": "b"}}}, {"users.*.name": "string"})
case("wild/position", {"items": [{"qty": 0}, {"qty": 5}, {"qty": "x"}]}, {"items.*.qty": "integer|min:1"},
     messages={"items.*.qty.min": "Item :position (:index, :ordinal-position) needs :min, got :input."})
case("wild/second-level-position", {"a": [{"b": ["x", 1]}, {"b": [2]}]}, {"a.*.b.*": "string"},
     messages={"a.*.b.*.string": ":attribute :index :position :second-index :second-position"})
case("wild/distinct", {"items": ["a", "b", "a", "A"]}, {"items.*": "distinct"})
case("wild/distinct-strict", {"items": ["1", 1, "a"]}, {"items.*": "distinct:strict"})
case("wild/distinct-ignore-case", {"items": ["a", "A", "b"]}, {"items.*": "distinct:ignore_case"})
case("wild/distinct-nested", {"users": [{"email": "a@x"}, {"email": "b@x"}, {"email": "a@x"}]}, {"users.*.email": "distinct"})
case("wild/distinct-null", {"items": [None, None, "a"]}, {"items.*": "distinct"})
case("wild/distinct-nullable", {"items": [None, None, "a"]}, {"items.*": "nullable|distinct"})
case("wild/in-array", {"picked": ["a", "z"], "options": ["a", "b"]}, {"picked.*": "in_array:options.*"})
case("wild/required-if-sibling", {"items": [{"type": "a", "v": None}, {"type": "b"}]}, {"items.*.v": "required_if:items.*.type,a"})
case("wild/same-sibling", {"items": [{"a": 1, "b": 1}, {"a": 1, "b": 2}]}, {"items.*.a": "same:items.*.b"})
case("wild/confirmed", {"items": [{"p": "x", "p_confirmation": "x"}, {"p": "y", "p_confirmation": "z"}]}, {"items.*.p": "confirmed"})
case("wild/dot-in-key", {"a.b": "x", "a": {"b": 1}}, {"a\\.b": "integer", "a.b": "string"})
case("wild/dot-in-data-key", {"user": {"first.name": ""}}, {"user.first\\.name": "required"})
case("wild/star-in-key", {"items": {"*": "x"}}, {"items.*": "integer"})
case("wild/numeric-keys", {"items": {"1": "a", "3": "b"}}, {"items.*": "integer"})
case("wild/size-of-array", {"items": [1, 2, 3]}, {"items": "array|size:2", "items.*": "integer"})
case("wild/array-keys", {"user": {"name": "a", "role": "x"}}, {"user": "array:name"})
case("wild/array-keys-ok", {"user": {"name": "a"}}, {"user": "array:name,role"})
case("wild/list", {"a": {"0": 1, "1": 2}, "b": {"1": 1}}, {"a": "list", "b": "list"})
case("wild/required-array-keys", {"user": {"name": "a"}}, {"user": "required_array_keys:name,email"})
case("wild/explicit-and-wildcard", {"items": ["a", 1]}, {"items.*": "string", "items.1": "integer"})
case("wild/order", {"b": "", "a": "", "c": {"x": ""}}, {"c.*": "required", "a": "required", "b": "required"})
case("wild/deep-missing", {"a": [{"b": {}}]}, {"a.*.b.c": "required"})
case("wild/null-element", {"a": [None, {"b": 1}]}, {"a.*.b": "required"})
case("wild/attribute-names", {"users": [{"first_name": ""}]}, {"users.*.first_name": "required"})
case("wild/custom-wildcard-attribute", {"users": [{"name": ""}]}, {"users.*.name": "required"},
     attributes={"users.*.name": "user name"})
case("wild/custom-wildcard-message", {"users": [{"name": ""}, {"name": ""}]}, {"users.*.name": "required"},
     messages={"users.*.name.required": "Name :position is required"})
case("wild/custom-specific-message", {"users": [{"name": ""}, {"name": ""}]}, {"users.*.name": "required"},
     messages={"users.1.name.required": "Second name"})
case("wild/gt-sibling", {"items": [{"min": 1, "max": 5}, {"min": 5, "max": 1}]}, {"items.*.max": "gt:items.*.min"})
case("wild/before-sibling", {"items": [{"s": "2024-01-01", "e": "2023-01-01"}]}, {"items.*.e": "after:items.*.s"})
case("wild/required-with-sibling", {"items": [{"a": 1}, {"b": 1}]}, {"items.*.b": "required_with:items.*.a"})
case("wild/exclude", {"items": [{"t": "x", "v": "a"}, {"t": "y", "v": 1}]},
     {"items.*.t": "required", "items.*.v": "exclude_if:items.*.t,x|integer"})

# ------------------------------------------------------------------------------------------- validator features

case("feature/bail", {"field": "ab"}, {"field": "bail|integer|min:5"})
case("feature/no-bail", {"field": "ab"}, {"field": "integer|min:5|email"})
case("feature/bail-later", {"field": "ab"}, {"field": "integer|bail|min:5|email"})
case("feature/stop-on-first-failure", {"a": "", "b": ""}, {"a": "required", "b": "required"}, stop=True)
case("feature/stop-on-first-failure-pass", {"a": "x", "b": ""}, {"a": "required", "b": "required|min:3"}, stop=True)
case("feature/required-stops-implicit", {"field": ""}, {"field": "required|string|min:3"})
case("feature/nullable-null", {"field": None}, {"field": "nullable|integer|min:3"})
case("feature/nullable-empty", {"field": ""}, {"field": "nullable|integer"})
case("feature/sometimes-missing", {}, {"field": "sometimes|required|integer"})
case("feature/sometimes-present", {"field": ""}, {"field": "sometimes|required|integer"})
case("feature/exclude-validated", {"a": "x", "b": "y"}, {"a": "exclude", "b": "string"})
case("feature/exclude-if-validated", {"type": "free", "price": "abc"}, {"type": "required", "price": "exclude_if:type,free|integer"})
case("feature/exclude-unless-validated", {"type": "free", "price": "abc"}, {"type": "required", "price": "exclude_unless:type,paid|integer"})
case("feature/exclude-nested", {"a": {"b": 1, "c": 2}}, {"a.b": "exclude", "a.c": "integer"})
case("feature/exclude-wildcard", {"items": [{"x": 1, "y": 2}]}, {"items.*.x": "exclude", "items.*.y": "integer"})
case("feature/validated-unvalidated-keys", {"user": {"name": "a", "admin": True}}, {"user": "array", "user.name": "string"})
case("feature/validated-unvalidated-keys-off", {"user": {"name": "a", "admin": True}}, {"user": "array", "user.name": "string"},
     excludeUnvalidated=False)
case("feature/validated-wildcard", {"items": [{"a": 1, "b": 2}], "extra": 1}, {"items.*.a": "integer"})
case("feature/validated-missing-optional", {"a": "x"}, {"a": "string", "b": "nullable|string"})
case("feature/validated-null", {"a": None}, {"a": "nullable"})
case("feature/validated-dot-key", {"a.b": 1}, {"a\\.b": "integer"})
case("feature/messages-attribute", {"field": ""}, {"field": "required"}, messages={"field.required": "Custom :attribute"})
case("feature/messages-rule", {"field": ""}, {"field": "required"}, messages={"required": "Rule :attribute"})
case("feature/messages-attribute-only", {"field": "x"}, {"field": "integer|min:5"}, messages={"field": "Field message"})
case("feature/messages-size-typed", {"field": "x"}, {"field": "min:5"}, messages={"field.min.string": "typed string :min"})
case("feature/messages-size-array", {"field": "x"}, {"field": "min:5"}, messages={"min": {"string": "nested string :min", "numeric": "n"}})
case("feature/messages-studly-key", {"field": "x"}, {"field": "starts_with:a"}, messages={"field.starts_with": "snake key"})
case("feature/messages-star-rule", {"first_name": ""}, {"first_name": "required"}, messages={"*.required": "Star :attribute"})
case("feature/messages-star-attribute", {"user_x": ""}, {"user_x": "required"}, messages={"user_*.required": "Prefixed"})
case("feature/attributes", {"first_name": ""}, {"first_name": "required"}, attributes={"first_name": "given name"})
case("feature/attribute-snake", {"firstName": ""}, {"firstName": "required"})
case("feature/attribute-nested", {"user": {"first_name": ""}}, {"user.first_name": "required"})
case("feature/attribute-caps", {"name": ""}, {"name": "required"}, messages={"required": ":ATTRIBUTE :Attribute :attribute"})
case("feature/values", {"payment": "cc", "num": ""}, {"num": "required_if:payment,cc"})
case("feature/values-custom", {"payment": "cc", "num": ""}, {"num": "required_if:payment,cc"},
     lines={"values": {"payment": {"cc": "credit card"}}})
case("feature/lines-custom", {"email": ""}, {"email": "required"}, lines={"custom": {"email": {"required": "Line custom"}}})
case("feature/lines-custom-wildcard", {"users": [{"email": ""}]}, {"users.*.email": "required"},
     lines={"custom": {"users.*.email": {"required": "Wild custom :attribute"}}})
case("feature/lines-attributes", {"email": ""}, {"email": "required"}, lines={"attributes": {"email": "e-mail address"}})
case("feature/lines-attributes-nested", {"user": {"email": ""}}, {"user.email": "required"},
     lines={"attributes": {"user": {"email": "user e-mail"}}})
case("feature/lines-size-custom", {"name": "abcdef"}, {"name": "max:3"}, lines={"custom": {"name": {"max": {"string": "Custom max :max"}}}})
case("feature/missing-line", {"field": "x"}, {"field": "foo_bar_rule"})
case("feature/input-placeholder", {"field": "abc"}, {"field": "integer"}, messages={"field.integer": ":input is not an integer"})
case("feature/input-placeholder-array", {"field": ["a"]}, {"field": "integer"}, messages={"field.integer": "[:input]"})
case("feature/rule-list", {"field": "a|b"}, {"field": ["required", "regex:/^a\\|b$/"]})
case("feature/rule-list-pipes", {"field": "x"}, {"field": ["required|integer"]})
case("feature/rule-trailing-pipe", {"field": "x"}, {"field": "string|"})
case("feature/rule-spaces", {"field": "x"}, {"field": " required | integer "})
case("feature/rule-case", {"field": "x"}, {"field": "Integer"})
case("feature/rule-int-alias", {"field": "x"}, {"field": "int"})
case("feature/rule-bool-alias", {"field": "x"}, {"field": "bool"})
case("feature/rule-csv-params", {"field": "a,b"}, {"field": 'in:"a,b",c'})
case("feature/rule-csv-quotes", {"field": 'say "hi"'}, {"field": 'in:"say ""hi""",x'})
case("feature/in-message", {"field": "z"}, {"field": "in:a,b,c"})
case("feature/in-array-value", {"field": ["a", "z"]}, {"field": "in:a,b"})
case("feature/in-array-value-ok", {"field": ["a", "b"]}, {"field": "array|in:a,b"})
case("feature/not-in-array-value", {"field": ["a", "z"]}, {"field": "not_in:a"})
case("feature/empty-rules", {"field": "x"}, {"field": ""})
case("feature/no-rules", {"field": "x"}, {})
case("feature/required-whitespace", {"field": "   "}, {"field": "required"})
case("feature/required-nbsp", {"field": " "}, {"field": "required"})
case("feature/required-tab", {"field": "\t\n"}, {"field": "required"})
case("feature/required-zero", {"field": "0"}, {"field": "required"})
case("feature/required-file-empty-array", {"field": []}, {"field": "required"})
case("feature/filled-null", {"field": None}, {"field": "filled"})
case("feature/present-null", {"field": None}, {"field": "present|string"})
case("feature/size-integer-rule-after", {"field": "5"}, {"field": "max:3|integer"})
case("feature/size-numeric-string-no-rule", {"field": "12345"}, {"field": "max:3"})
case("feature/confirmed-message", {"password": "a", "password_confirmation": "b"}, {"password": "confirmed"})
case("feature/same-message", {"a": "1", "b": "2"}, {"a": "same:b"})
case("feature/gt-message-field", {"a": 1, "b": 2}, {"a": "numeric|gt:b"})
case("feature/gt-message-field-string", {"a": "x", "b": "yy"}, {"a": "gt:b"})
case("feature/lt-message-field-array", {"a": [1, 2], "b": [1]}, {"a": "array|lt:b"})
case("feature/digits-between-message", {"a": "1"}, {"a": "digits_between:2,4"})
case("feature/mimes-message", {"a": f("txt")}, {"a": "mimes:png,jpg"})
case("feature/dimensions-message", {"a": f("png")}, {"a": "dimensions:min_width=100"})
case("feature/date-format-message", {"a": "x"}, {"a": "date_format:Y-m-d"})
case("feature/before-message-field", {"a": "2024-05-01", "b": "2024-01-01"}, {"a": "before:b"})
case("feature/before-message-field-custom-attr", {"a": "2024-05-01", "b": "2024-01-01"}, {"a": "before:b"},
     attributes={"b": "start date"})
case("feature/required-if-message-boolean", {"a": True}, {"b": "required_if:a,true"})
case("feature/required-with-message", {"a": 1}, {"b": "required_with:a,c"}, attributes={"a": "Alpha"})
case("feature/prohibits-message", {"a": 1, "b": 2}, {"a": "prohibits:b,c"})
case("feature/uploaded-message", {"a": f("failed")}, {"a": "image"})
case("feature/starts-with-message", {"a": "x"}, {"a": "starts_with:a,b"})
case("feature/decimal-message", {"a": "1.5"}, {"a": "decimal:2,3"})
case("feature/multiple-of-message", {"a": 5}, {"a": "multiple_of:3"})
case("feature/encoding-message", {"a": f("latin1")}, {"a": "encoding:UTF-8"})
case("feature/required-array-keys-message", {"a": {"x": 1}}, {"a": "required_array_keys:x,y,z"})
case("feature/in-array-message", {"a": "z", "b": ["x"]}, {"a": "in_array:b.*"})
case("feature/in-array-keys-message", {"a": {"z": 1}}, {"a": "in_array_keys:x,y"})
case("feature/missing-with-message", {"a": 1, "b": 2}, {"b": "missing_with:a"})
case("feature/accepted-if-message", {"a": "x", "b": "no"}, {"b": "accepted_if:a,x"})
case("feature/exception-unknown-rule-param", {"a": "x"}, {"a": "size"})
case("feature/exception-digits-param", {"a": "x"}, {"a": "between:1"})
case("feature/regex-invalid", {"a": "x"}, {"a": "regex:abc"})
case("feature/timezone-bad-group", {"a": "UTC"}, {"a": "timezone:mars"})
case("feature/integer-strict", {"a": "1", "b": 1}, {"a": "integer:strict", "b": "integer:strict"})
case("feature/numeric-strict", {"a": "1.5", "b": 1.5}, {"a": "numeric:strict", "b": "numeric:strict"})
case("feature/accepted-string-numbers", {"a": "1", "b": 1, "c": "1.0"}, {"a": "accepted", "b": "accepted", "c": "accepted"})
case("feature/contains-message", {"a": ["x"]}, {"a": "array|contains:y,z"})
case("feature/doesnt-contain-message", {"a": ["x", "y"]}, {"a": "array|doesnt_contain:y,z"})

# ------------------------------------------------------------------------------------------- rule objects

R = lambda kind, **kw: dict({"$rule": kind}, **kw)
case("object/in", {"a": "z", "b": "x"}, {"a": [R("in", values=["x", "y"])], "b": [R("in", values=["x", "y"])]})
case("object/in-quotes", {"a": 'say "hi"'}, {"a": [R("in", values=['say "hi"', "a,b"])]})
case("object/not-in", {"a": "x"}, {"a": [R("notIn", values=["x", "y"])]})
case("object/contains", {"a": ["x"]}, {"a": ["array", R("contains", values=["x", "y"])]})
case("object/array-keys", {"a": {"x": 1, "z": 2}}, {"a": [R("array", keys=["x", "y"])]})
case("object/required-if-true", {}, {"a": [R("requiredIf", value=True)]})
case("object/required-if-false", {}, {"a": [R("requiredIf", value=False)]})
case("object/exclude-if-true", {"a": "x"}, {"a": [R("excludeIf", value=True), "integer"]})
case("object/prohibited-if-true", {"a": "x"}, {"a": [R("prohibitedIf", value=True)]})
case("object/enum", {"a": "active", "b": "nope", "c": 1, "d": 9},
     {"a": [R("enum", type="status")], "b": [R("enum", type="status")], "c": [R("enum", type="priority")], "d": [R("enum", type="priority")]})
case("object/enum-only", {"a": "active", "b": "inactive"},
     {"a": [R("enum", type="status", only=["active"])], "b": [R("enum", type="status", only=["active"])]})
case("object/enum-except", {"a": "active", "b": "inactive"},
     {"a": [R("enum", type="status", **{"except": ["active"]})], "b": [R("enum", type="status", **{"except": ["active"]})]})
case("object/enum-string-int", {"a": "1", "b": "1.0", "c": True}, {"a": [R("enum", type="priority")], "b": [R("enum", type="priority")], "c": [R("enum", type="priority")]})
case("object/enum-null", {"a": None}, {"a": [R("enum", type="status")]})
case("object/enum-nullable", {"a": None}, {"a": ["nullable", R("enum", type="status")]})
for name, chain, values in [
    ("min", [["min", 8]], ["short", "longenough", "", None, 12345678]),
    ("letters", [["min", 1], ["letters"]], ["1234", "a123", "é123"]),
    ("mixed", [["min", 1], ["mixedCase"]], ["abc", "ABC", "aBc", "ÁÉ", "áÉ"]),
    ("numbers", [["min", 1], ["numbers"]], ["abc", "a1", "a١"]),
    ("symbols", [["min", 1], ["symbols"]], ["abc", "a!", "a_", "a b", "a€"]),
    ("all", [["min", 4], ["letters"], ["mixedCase"], ["numbers"], ["symbols"]], ["aB1!", "ab1!", "aB!", "aB1", "x"]),
    ("max", [["min", 1], ["max", 4]], ["abcde", "abcd"]),
    ("default", [["default"]], ["short", "longenough"]),
]:
    for i, value in enumerate(values):
        case(f"object/password/{name}/{i}", {"password": value}, {"password": [R("password", chain=chain)]})
case("object/password-required", {}, {"password": ["required", R("password", chain=[["min", 8]])]})
case("object/password-missing", {}, {"password": [R("password", chain=[["min", 8]])]})
case("object/password-string-rules", {"password": "abcdefghi"}, {"password": [R("password", chain=[["min", 8], ["max", 6]])]})
for name, start, chain in [
    ("types", ["types", ["png", "jpg"]], []),
    ("types-mime", ["types", ["image/png"]], []),
    ("image", ["image"], []),
    ("image-svg", ["image", True], []),
    ("max", ["types", ["png", "txt"]], [["max", 1]]),
    ("max-kb", ["types", ["png", "txt"]], [["max", "1kb"]]),
    ("min-string", ["types", ["png", "txt"]], [["min", "2kb"]]),
    ("between", ["types", ["png", "txt"]], [["between", 1, 2]]),
    ("size", ["types", ["txt"]], [["size", 1]]),
    ("extensions", ["types", ["png", "txt"]], [["extensions", ["png"]]]),
    ("dimensions", ["image"], [["dimensions", [["maxWidth", 11], ["maxHeight", 11]]]]),
    ("encoding", ["types", ["txt"]], [["encoding", "UTF-8"]]),
    ("default", ["default"], []),
]:
    for value in ["png", "jpg", "txt", "big", "svg", "latin1", "failed"]:
        case(f"object/file/{name}/{value}", {"a": f(value)}, {"a": [R("file", start=start, chain=chain)]})
    case(f"object/file/{name}/string", {"a": "x"}, {"a": [R("file", start=start, chain=chain)]})
for name, chain in [
    ("min-width", [["minWidth", 11]]), ("ratio", [["ratio", 0.5]]), ("width-height", [["width", 10], ["height", 20]]),
    ("min-max-ratio", [["minRatio", 0.25], ["maxRatio", 0.4]]),
]:
    for value in ["png", "jpg", "square", "svg", "txt"]:
        case(f"object/dimensions/{name}/{value}", {"a": f(value)}, {"a": [R("dimensions", chain=chain)]})
for name, chain in [
    ("format", [["format", "Y-m-d"]]), ("after", [["after", "2024-01-01"]]), ("before-or-equal", [["beforeOrEqual", "2024-02-29"]]),
    ("between", [["between", "2024-01-01", "2024-12-31"]]), ("after-today", [["afterToday"]]),
]:
    for value in ["2024-02-29", "2025-01-01", "29/02/2024", "x"]:
        case(f"object/date/{name}/{value}", {"a": value}, {"a": [R("date", chain=chain)]})
for name, chain in [
    ("min", [["min", 2]]), ("integer", [["integer"]]), ("between", [["between", 1, 10]]), ("decimal", [["decimal", 1, 2]]),
    ("max-digits", [["maxDigits", 2]]), ("gt", [["greaterThan", "b"]]), ("multiple", [["multipleOf", 5]]),
]:
    for value in [1, "5", 5.25, "abc", 100]:
        case(f"object/numeric/{name}/{json.dumps(value)}", {"a": value, "b": 4}, {"a": [R("numeric", chain=chain)]})
for name, chain in [("rfc", [["rfcCompliant"]]), ("strict", [["rfcCompliant", True]]), ("filter", [["withNativeValidation"]]),
                    ("filter-unicode", [["withNativeValidation", True]]), ("default", [])]:
    for value in ["taylor@laravel.com", "taylor@localhost", "täylor@laravel.com", "x"]:
        case(f"object/email/{name}/{value}", {"a": value}, {"a": [R("email", chain=chain)]})
case("object/any-of", {"a": "abc", "b": 5, "c": [1]},
     {"a": [R("anyOf", rules=[["integer"], ["string", "min:2"]])], "b": [R("anyOf", rules=[["integer"], ["string"]])],
      "c": [R("anyOf", rules=[["integer"], ["string"]])]})

# ------------------------------------------------------------------------------------------- database rules

TABLES = {
    "users": {"columns": [["id", "integer"], ["email", "text"], ["name", "text"], ["deleted_at", "text"],
                          ["team_id", "integer"], ["uid", "text"]],
              "rows": [[1, "taylor@laravel.com", "Taylor", None, 1, "u1"], [2, "dayle@laravel.com", "Dayle", "2024-01-01", 1, "u2"],
                       [3, "TAYLOR@LARAVEL.COM", "Upper", None, 2, "u3"], [4, "", "Empty", None, 2, "u4"]]},
    "tags": {"columns": [["id", "integer"], ["name", "text"]], "rows": [[1, "php"], [2, "laravel"], [3, "dotnet"]]},
}
for value in ["taylor@laravel.com", "dayle@laravel.com", "nobody@laravel.com", "TAYLOR@LARAVEL.COM", ""]:
    for rule in ["unique:users,email", "unique:users", "unique:users,email,1", "unique:users,email,1,id",
                 "unique:users,email,u1,uid", "unique:users,email,NULL,id,deleted_at,NULL",
                 "unique:users,email,NULL,id,team_id,2", "unique:users,email,NULL,id,team_id,!1",
                 "unique:users,email,NULL,id,deleted_at,NOT_NULL", "exists:users,email", "exists:users",
                 "exists:users,email,deleted_at,NULL", "exists:users,email,team_id,1", "exists:users,email,team_id,!1",
                 "exists:users,email,deleted_at,NOT_NULL"]:
        case(f"db/{rule}/{value}", {"email": value}, {"email": rule})
case("db/exists-array", {"tags": ["php", "ruby"]}, {"tags": "array|exists:tags,name"})
case("db/exists-array-ok", {"tags": ["php", "dotnet", "php"]}, {"tags": "array|exists:tags,name"})
case("db/exists-wildcard", {"tags": ["php", "ruby"]}, {"tags.*": "exists:tags,name"})
case("db/unique-wildcard", {"users": [{"email": "taylor@laravel.com"}, {"email": "x@y.z"}]}, {"users.*.email": "unique:users,email"})
case("db/unique-object-ignore", {"email": "taylor@laravel.com"}, {"email": [R("unique", table="users", column="email", ignore=1)]})
case("db/unique-object-ignore-other", {"email": "taylor@laravel.com"}, {"email": [R("unique", table="users", column="email", ignore=2)]})
case("db/unique-object-ignore-column", {"email": "taylor@laravel.com"},
     {"email": [R("unique", table="users", column="email", ignore="u1", ignoreColumn="uid")]})
case("db/unique-object-where", {"email": "taylor@laravel.com"}, {"email": [R("unique", table="users", column="email", where=[["team_id", 2]])]})
case("db/unique-object-where-not", {"email": "taylor@laravel.com"}, {"email": [R("unique", table="users", column="email", whereNot=[["team_id", 1]])]})
case("db/unique-object-where-null", {"email": "dayle@laravel.com"}, {"email": [R("unique", table="users", column="email", whereNull=["deleted_at"])]})
case("db/exists-object", {"email": "dayle@laravel.com"}, {"email": [R("exists", table="users", column="email")]})
case("db/exists-object-where-null", {"email": "dayle@laravel.com"}, {"email": [R("exists", table="users", column="email", whereNull=["deleted_at"])]})
case("db/exists-object-where-not-null", {"email": "dayle@laravel.com"}, {"email": [R("exists", table="users", column="email", whereNotNull=["deleted_at"])]})
case("db/exists-object-where-in", {"email": "taylor@laravel.com"}, {"email": [R("exists", table="users", column="email", whereIn=[["team_id", [2, 3]]])]})
case("db/exists-object-where-not-in", {"email": "taylor@laravel.com"}, {"email": [R("exists", table="users", column="email", whereNotIn=[["team_id", [2, 3]]])]})
case("db/numeric-id", {"id": "2"}, {"id": "exists:users,id"})
case("db/missing-value", {}, {"email": "unique:users,email"})
case("db/null-value", {"email": None}, {"email": "nullable|exists:users,email"})

# ------------------------------------------------------------------------------------------- Laravel ValidatorTest ports

# A selection of Illuminate\Tests\Validation\ValidatorTest cases, as data (named after the test method).
case("port/testValidateRequiredWithAll", {"first": "Taylor", "last": ""}, {"last": "required_with_all:first,foo"})
case("port/testValidateRequiredWithAll2", {"first": "Taylor", "foo": "x"}, {"last": "required_with_all:first,foo"})
case("port/testRequiredWithoutMultiple", {"f1": "foo"}, {"f1": "required_without:f2,f3", "f2": "required_without:f1,f3", "f3": "required_without:f1,f2"})
case("port/testRequiredWithoutAllMultiple", {}, {"f1": "required_without_all:f2,f3", "f2": "required_without_all:f1,f3"})
case("port/testValidateRequiredIfArrayToStringConversionErrorException", {"is_customer": 1, "fullname": None}, {"fullname": "required_if:is_customer,1"})
case("port/testRequiredIfMultiple", {"first": "dayle", "last": "rees"}, {"last": "required_if:first,taylor,dayle"})
case("port/testRequiredUnlessCustomMessage", {"first": "sven"}, {"last": "required_unless:first,taylor"})
case("port/testInArrayValidation", {"foo": [1, 2], "bar": [1, 3]}, {"foo.*": "in_array:bar.*"})
case("port/testInArrayNested", {"foo": [{"bar_id": 5}, {"bar_id": 2}], "bar": [{"id": 1}, {"id": 2}]}, {"foo.*.bar_id": "in_array:bar.*.id"})
case("port/testValidateConfirmed", {"password": "foo", "password_confirmation": "bar"}, {"password": "Confirmed"})
case("port/testValidateSame", {"foo": "bar", "baz": "boom"}, {"foo": "Same:baz"})
case("port/testValidateSameNested", {"foo": {"bar": "x"}, "baz": "x"}, {"foo.bar": "same:baz"})
case("port/testValidateDifferent", {"foo": "bar", "baz": "bar"}, {"foo": "Different:baz"})
case("port/testValidateDifferentMultiple", {"foo": "bar", "baz": "boom", "fuu": "bar"}, {"foo": "Different:baz,fuu"})
case("port/testValidateAccepted", {"foo": "no"}, {"foo": "Accepted"})
case("port/testValidateStartsWithWithNumber", {"x": 1234}, {"x": "starts_with:12"})
case("port/testValidateBetweenNumeric", {"foo": "3"}, {"foo": "Numeric|Between:3,5"})
case("port/testValidateMinArray", {"foo": [1, 2, 3]}, {"foo": "Array|Min:4"})
case("port/testValidateSizeFile", {"photo": f("big")}, {"photo": "size:3"})
case("port/testSizeBigInt", {"foo": "100000000000000000000"}, {"foo": "numeric|size:100000000000000000000"})
case("port/testSizeBigDecimal", {"foo": "0.1000000000000000000001"}, {"foo": "numeric|size:0.1"})
case("port/testValidateGtNumberStrings", {"lhs": "15", "rhs": "10"}, {"lhs": "numeric|gt:rhs"})
case("port/testValidateGtArrayVsNumber", {"lhs": [1, 2, 3], "rhs": 2}, {"lhs": "gt:rhs"})
case("port/testValidateIp", {"ip": "aslsdlks"}, {"ip": "Ip"})
case("port/testValidateDistinctForTopLevelArrays", {"foo": ["foo", "foo"]}, {"foo.*": "distinct"})
case("port/testValidateDistinctIgnoreCaseMessage", {"foo": ["foo", "FOO"]}, {"foo.*": "distinct:ignore_case"})
case("port/testValidateUnicodeLowercase", {"a": "ångström"}, {"a": "lowercase"})
case("port/testValidateMaxNumericDecimal", {"foo": "211.000"}, {"foo": "numeric|max:211"})
case("port/testValidateMinFloatString", {"foo": "1.1"}, {"foo": "numeric|min:1.1"})
case("port/testBailStopsOnFirstFailureNested", {"foo": [["bar" * 1]]}, {"foo.*.*": "bail|integer|min:5"})
case("port/testValidateNestedArrayWithCommonParentChildKey", {"products": [{"price": 2, "options": [{"price": 1}]}]},
     {"products.*.price": "numeric", "products.*.options.*.price": "numeric"})
case("port/testValidateNestedArrayWithNonNumericKeys", {"item_amounts": {"item_123": 2}, "items": [{"id": 123, "amount": 1}]},
     {"items.*.amount": "max:item_amounts.item_123"})
case("port/testImplicitEachWithAsterisksForRequiredNonExistingKey", {"companies": ["spark"]}, {"companies.*.name": "required"})
case("port/testParsingArrayKeysWithDotWhenTestingExistence", {"foo": {"bar": ""}}, {"foo.bar": "required_with:foo"})
case("port/testValidateImplicitEachWithAsterisksConfirmed", {"foo": [{"password": "foo0", "password_confirmation": "foo0"},
                                                                      {"password": "foo1", "password_confirmation": "bar1"}]},
     {"foo.*.password": "confirmed"})
case("port/testValidateEmptyStringsAlwaysPassWhenNotRequired", {"x": ""}, {"x": "size:10|array|integer|min:5"})
case("port/testEmptyExistingAttributesAreValidated", {"x": ""}, {"x": "array"})
case("port/testNullable", {"x": None, "y": None, "z": None}, {"x": "string|nullable", "y": "integer|nullable", "z": "nullable|boolean"})
case("port/testNullableMakesNoDifferenceIfImplicitRuleExists", {"x": None, "y": None}, {"x": "nullable|required_with:y|integer", "y": "nullable|required_with:x|integer"})
case("port/testExcludeBeforeRequired", {"x": None, "y": "a"}, {"x": "exclude_if:y,a|required"})
case("port/testExcludeUnlessNested", {"cat": "dog", "nested": {"a": 1}}, {"cat": "required", "nested.a": "exclude_unless:cat,cat|required"})
case("port/testValidateFilledEmpty", {"name": ""}, {"name": "filled"})
case("port/testValidateMissingWithAll", {"foo": "x", "bar": "y", "baz": "z"}, {"baz": "missing_with_all:foo,bar"})
case("port/testValidateProhibitedIfDeclined", {"foo": "no", "bar": 1}, {"bar": "prohibited_if_declined:foo"})
case("port/testValidateArrayKeysWithRules", {"user": {"name": "a", "x": 1}}, {"user": "array:name", "user.name": "string"})
case("port/testValidateDecimal", {"foo": "1.88"}, {"foo": "decimal:0,1"})
case("port/testValidateMultipleOfLargeValues", {"foo": "100000000000000000000"}, {"foo": "multiple_of:10"})
case("port/testValidateMaxDigitsNegative", {"foo": "-12"}, {"foo": "max_digits:2"})
case("port/testValidateAlphaDashTrailingNewline", {"x": "abc\n"}, {"x": "alpha_dash"})
case("port/testValidateBeforeAfterWithFormat", {"start": "31/12/2000", "ends": "31/12/2012"},
     {"start": "date_format:d/m/Y|before:ends", "ends": "date_format:d/m/Y|after:start"})
case("port/testDateEqualsRespectsCarbonTestNow", {"x": "2024-01-01 00:00:00"}, {"x": "date_equals:2024-01-01"})
case("port/testInArrayKeysNested", {"a": {"b": {"c": 1}}}, {"a.b": "in_array_keys:c"})

# ------------------------------------------------------------------------------------------- M15 review additions

# n2: wildcards, validated() on arrays, exclude_* and sometimes/bail under wildcards.
case("review/validated-array-with-child-rules", {"user": {"name": "a", "x": 1, "tags": ["a", "b"]}},
     {"user": "array", "user.name": "string", "user.tags.*": "string"})
case("review/validated-array-without-child-rules", {"user": {"name": "a", "x": 1}}, {"user": "array"})
case("review/validated-list-of-objects", {"items": [{"a": 1, "b": 2}, {"a": 3}]}, {"items": "array", "items.*.a": "integer"})
case("review/validated-list-rule", {"items": [{"a": 1, "b": 2}]}, {"items": "list", "items.*.a": "integer"})
case("review/validated-nested-wildcards", {"o": [{"i": [{"v": 1, "w": 2}]}, {"i": []}]}, {"o": "array", "o.*.i": "array", "o.*.i.*.v": "integer"})
case("review/nested-exclude", {"orders": [{"items": [{"t": "x", "v": "a"}, {"t": "y", "v": 2}]}]},
     {"orders.*.items.*.v": "exclude_if:orders.*.items.*.t,x|integer"})
case("review/exclude-whole-item", {"items": [{"keep": False, "v": "a"}, {"keep": True, "v": "b"}]},
     {"items.*": "exclude_if:items.*.keep,false", "items.*.v": "string"})
case("review/exclude-unless-nested", {"items": [{"t": "a", "n": {"x": 1}}, {"t": "b", "n": {"x": "z"}}]},
     {"items.*.n.x": "exclude_unless:items.*.t,a|integer"})
case("review/sometimes-under-wildcard", {"items": [{"a": ""}, {}]}, {"items.*.a": "sometimes|required"})
case("review/sometimes-nested-wildcard", {"items": [{"o": {"x": None}}, {"o": {}}, {"o": {"x": 1}}]}, {"items.*.o.x": "sometimes|string"})
case("review/bail-under-wildcard", {"items": [{"n": "ab"}, {"n": 5}]}, {"items.*.n": "bail|string|min:3|integer"})
case("review/no-bail-under-wildcard", {"items": [{"n": "ab"}, {"n": 5}]}, {"items.*.n": "string|min:3|integer"})
case("review/required-empty-nested-array", {"a": [{"b": []}, {"b": [1]}]}, {"a.*.b": "required|array"})
case("review/distinct-many", {"items": list(range(200)) + [5]}, {"items.*": "distinct"})
case("review/distinct-numeric-strings", {"items": ["1", "01", "1.0", "a", "A", " 2", "2"]}, {"items.*": "distinct"})
case("review/distinct-strict-numbers", {"items": ["1", 1, 1.0, "1.0", 2]}, {"items.*": "distinct:strict"})
case("review/distinct-loose-bool-null", {"items": [True, 1, None, "", 0, "0", False, "a"]}, {"items.*": "distinct"})
case("review/distinct-ignore-case-newline", {"items": ["Ab", "aB\n", "c", "C\n\n"]}, {"items.*": "distinct:ignore_case"})
case("review/distinct-nested-objects", {"items": [{"a": [1, 2]}, {"a": [1, 2]}, {"a": [2, 1]}]}, {"items.*.a": "distinct"})
case("review/in-array-numeric", {"picked": [1, "01", "x", 2.0], "options": ["1", "2"]}, {"picked.*": "in_array:options.*"})

# m4: without u, PCRE matches bytes; with u, characters.
case("review/regex-bytes-kelvin", {"x": "K"}, {"x": "regex:/^[a-z]+$/i"})
case("review/regex-chars-kelvin", {"x": "K"}, {"x": "regex:/^[a-z]+$/iu"})
case("review/regex-bytes-dot", {"x": "ééé"}, {"x": "regex:/^.{1,5}$/"})
case("review/regex-chars-dot", {"x": "ééé"}, {"x": "regex:/^.{1,5}$/u"})
case("review/regex-bytes-negated-class", {"x": "é"}, {"x": "regex:/^[^a-z]$/"})
case("review/regex-bytes-quantifier", {"x": "éé"}, {"x": "regex:/^é+$/"})
case("review/regex-bytes-quantifier-last-byte", {"x": "é©"}, {"x": "regex:/^é+$/"})
case("review/regex-bytes-class", {"x": "é"}, {"x": "regex:/^[é]$/"})
case("review/regex-bytes-class-repeated", {"x": "é"}, {"x": "regex:/^[é]+$/"})
case("review/regex-bytes-hex", {"x": "é"}, {"x": "regex:/^\\x{e9}$/"})
case("review/regex-chars-hex", {"x": "é"}, {"x": "regex:/^\\x{e9}$/u"})
case("review/regex-bytes-i-latin", {"x": "É"}, {"x": "regex:/^é$/i"})
case("review/regex-chars-i-latin", {"x": "É"}, {"x": "regex:/^é$/iu"})
case("review/not-regex-bytes", {"x": "ü"}, {"x": "not_regex:/^[a-z]$/i"})
# Bytes 0x80-0xFF without u: no case, not word characters, octal and \x escapes, \h and \v.
case("review/regex-bytes-i-high-byte", {"x": "あ"}, {"x": "regex:/^\\xc3/i"})
case("review/regex-bytes-word-boundary-before", {"x": "aé"}, {"x": "regex:/\\bé/"})
case("review/regex-bytes-word-boundary-after", {"x": "aé"}, {"x": "regex:/^a\\b/"})
case("review/regex-bytes-octal", {"x": "é"}, {"x": "regex:/^\\303\\251$/"})
case("review/regex-bytes-hex-class", {"x": "é"}, {"x": "regex:/^[\\xc3][\\xa9]$/"})
case("review/regex-bytes-hex-mixed", {"x": "é"}, {"x": "regex:/^\\x{c3}\\xA9$/"})
case("review/regex-bytes-h", {"x": "\u00a0"}, {"x": "regex:/^\\xc2\\h$/"})
case("review/regex-bytes-h-alone", {"x": "\u00a0"}, {"x": "regex:/^\\h$/"})
case("review/regex-bytes-v", {"x": "\u0085"}, {"x": "regex:/^\\xc2\\v$/"})
case("review/regex-bytes-high-range", {"x": "éあ"}, {"x": "regex:/^[\\x80-\\xff]+$/"})
case("review/regex-bytes-negated-ascii", {"x": "é"}, {"x": "regex:/^[^\\x00-\\x7f]+$/"})
case("review/regex-bytes-w-i", {"x": "é"}, {"x": "regex:/^\\w+$/i"})
case("review/regex-bytes-class-i", {"x": "É"}, {"x": "regex:/^[a-zé]+$/i"})
case("review/regex-bytes-W", {"x": "é"}, {"x": "regex:/^\\W\\W$/"})
case("review/regex-bytes-posix-alpha", {"x": "é"}, {"x": "regex:/^[[:alpha:]]+$/"})
case("review/regex-bytes-S-D", {"x": "é"}, {"x": "regex:/^\\S\\D$/"})

# M2: a pattern that hits pcre.backtrack_limit; preg_match returns false and both rules fail.
case("review/regex-backtrack-limit-lookahead", {"x": "a" * 40 + "!"}, {"x": "regex:/^(a+)+(?!x)$/"})
case("review/not-regex-backtrack-limit-lookahead", {"x": "a" * 40 + "!"}, {"x": "not_regex:/^(a+)+(?!x)$/"})
case("review/regex-backtrack-limit", {"x": "a" * 40 + "!"}, {"x": "regex:/^(a+)+$/"})
case("review/not-regex-backtrack-limit", {"x": "a" * 40 + "!"}, {"x": "not_regex:/^(a+)+$/"})

# M1: decimal's pattern on shapes the linear scan must agree with.
case("review/decimal-trailing-newline", {"x": "1.5\n"}, {"x": "decimal:1"})
case("review/decimal-exponent", {"x": "111e1"}, {"x": "decimal:0,2"})
case("review/decimal-sign-dot", {"x": "-.25"}, {"x": "decimal:2"})
case("review/decimal-trailing-dot", {"x": "+3."}, {"x": "decimal:0"})
case("review/decimal-leading-space", {"x": " 1.5"}, {"x": "decimal:1"})

# m1: unique and exists with an array value.
case("review/unique-array", {"email": ["taylor@laravel.com"]}, {"email": "unique:users,email"})
case("review/unique-array-nested", {"email": [["taylor@laravel.com"], "x@y.z"]}, {"email": "unique:users,email"})
case("review/unique-array-free", {"email": ["x@y.z", "taylor@laravel.com"]}, {"email": "unique:users,email"})
case("review/exists-array-duplicates", {"id": [1, "1", 2]}, {"id": "exists:users,id"})

out = {"files": FILES, "tables": TABLES, "cases": cases}
with open(os.path.join(HERE, "cases.json"), "w", encoding="utf-8") as handle:
    json.dump(out, handle, ensure_ascii=False, indent=None, separators=(",", ":"))
    handle.write("\n")
print(f"{len(cases)} cases")
