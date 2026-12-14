#!/usr/bin/env python3
"""HTTP contract check for the M6 issue tracker samples (see SPEC.md).

Usage: python3 contract_check.py [base_url]     (default http://127.0.0.1:5080)
Run it against a freshly started app: it expects the 200 seeded issues and nothing else.
Exits 0 when every check passes, 1 otherwise.
"""
import json
import sys
import urllib.error
import urllib.request

BASE = (sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:5080").rstrip("/")
ALICE = {"Authorization": "Bearer alice-token"}
BOB = {"Authorization": "Bearer bob-token"}
JSON = {"Content-Type": "application/json"}
ISSUE_KEYS = {"id", "ownerId", "title", "description", "priority", "status", "createdAt", "updatedAt"}
failures = []


def call(method, path, body=None, headers=None):
    data = body.encode() if isinstance(body, str) else body
    req = urllib.request.Request(BASE + path, data=data, method=method, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=10) as res:
            return res.status, dict(res.headers), res.read().decode()
    except urllib.error.HTTPError as err:
        return err.code, dict(err.headers), err.read().decode()


def parse(text):
    try:
        return json.loads(text)
    except ValueError:
        return None


def check(name, condition, detail=""):
    if condition:
        print(f"  ok   {name}")
    else:
        print(f"  FAIL {name} {detail}")
        failures.append(name)


def expect(name, response, status, body=None, error=None, errors=None):
    code, headers, text = response
    payload = parse(text)
    ok = code == status
    if error is not None:
        ok = ok and isinstance(payload, dict) and payload == {"error": error}
    if errors is not None:
        ok = ok and isinstance(payload, dict) and payload == {"errors": errors}
    if body is not None:
        ok = ok and text == body
    check(name, ok, f"-> {code} {text[:300]!r}")
    return code, headers, payload


def header(headers, name):
    for key, value in headers.items():
        if key.lower() == name.lower():
            return value
    return None


def top_id():
    _, _, payload = expect("list for top id", call("GET", "/issues?limit=1"), 200)
    return payload["items"][0]["id"] if payload and payload.get("items") else None


def create_body(**fields):
    base = {"title": "Login button misaligned", "description": "Shifted 4px on Safari.", "priority": "high"}
    base.update(fields)
    return json.dumps({k: v for k, v in base.items() if v is not ...})


print(f"Contract check against {BASE}")

# Health
expect("GET /health", call("GET", "/health"), 200, body="OK")

# Listing
_, _, page = expect("GET /issues", call("GET", "/issues"), 200)
items = (page or {}).get("items") or []
check("default limit 20, newest first", [i.get("id") for i in items] == list(range(200, 180, -1)),
      f"ids={[i.get('id') for i in items][:5]}...")
check("issue JSON uses the contract's camelCase keys", bool(items) and set(items[0]) == ISSUE_KEYS,
      f"keys={sorted(items[0]) if items else None}")
check("list body has only 'items'", isinstance(page, dict) and set(page) == {"items"})
_, _, closed = expect("GET /issues?status=closed&limit=5", call("GET", "/issues?status=closed&limit=5"), 200)
check("status filter", [i["id"] for i in (closed or {}).get("items", [])] == [198, 195, 192, 189, 186])
limit_err = {"limit": ["The limit must be an integer between 1 and 100."]}
status_err = {"status": ["The status must be one of: open, closed."]}
expect("limit=0 -> 422", call("GET", "/issues?limit=0"), 422, errors=limit_err)
expect("limit=101 -> 422", call("GET", "/issues?limit=101"), 422, errors=limit_err)
expect("limit=abc -> 422", call("GET", "/issues?limit=abc"), 422, errors=limit_err)
expect("status=bogus -> 422", call("GET", "/issues?status=bogus"), 422, errors=status_err)
# An empty value is a value, not a missing parameter, and an integer takes no leading '+'.
expect("limit= -> 422", call("GET", "/issues?limit="), 422, errors=limit_err)
expect("status= -> 422", call("GET", "/issues?status="), 422, errors=status_err)
expect("limit=+5 -> 422", call("GET", "/issues?limit=%2B5"), 422, errors=limit_err)
expect("limit=-5 -> 422", call("GET", "/issues?limit=-5"), 422, errors=limit_err)
expect("status=open&status=closed -> 422", call("GET", "/issues?status=open&status=closed"), 422, errors=status_err)
# Exact bytes matter for deterministic errors. Validation errors precede parse errors.
for query, expected in [
    ("limit=5%00", limit_err),
    ("limit=1&limit=", limit_err),
    ("limit=&limit=1", limit_err),
    ("status=open&status=", status_err),
    ("status=open&status=closed&limit=0", {**limit_err, **status_err}),
    ("status=open&status=closed&limit=abc", {**status_err, **limit_err}),
    ("status=bad&limit=abc", {**status_err, **limit_err}),
]:
    expect(query, call("GET", "/issues?" + query), 422,
           body=json.dumps({"errors": expected}, separators=(",", ":")))
expect("limit=100 ok", call("GET", "/issues?limit=100"), 200)

# Show
_, _, seven = expect("GET /issues/7", call("GET", "/issues/7"), 200)
check("issue 7 belongs to alice", isinstance(seven, dict) and seven.get("id") == 7 and seven.get("ownerId") == 1
      and seven.get("title") == "Seed issue 7" and seven.get("priority") == "normal" and seven.get("status") == "open")
expect("GET missing issue -> 404", call("GET", "/issues/99999"), 404, error="Issue not found.")
code, _, _ = call("GET", "/issues/abc")
check("GET /issues/abc -> 404", code == 404, f"-> {code}")

# Create: authentication first
before = top_id()
code, headers, _ = expect("POST anonymous -> 401", call("POST", "/issues", create_body(), JSON), 401,
                          error="Authentication required.")
check("401 has WWW-Authenticate: Bearer", header(headers, "WWW-Authenticate") == "Bearer")
expect("POST unknown token -> 401", call("POST", "/issues", create_body(), {**JSON, "Authorization": "Bearer nope"}),
       401, error="Authentication required.")
expect("POST anonymous malformed -> 401 (auth before body)", call("POST", "/issues", "{", JSON), 401,
       error="Authentication required.")

# Create: body handling
expect("POST text/plain -> 415", call("POST", "/issues", create_body(), {**ALICE, "Content-Type": "text/plain"}),
       415, error="Expected a JSON content type.")
for label, raw in [("malformed", "{"), ("empty", ""), ("null", "null"), ("wrong type", '{"title":5}'),
                   ("trailing data", create_body() + " {}")]:
    expect(f"POST {label} body -> 400", call("POST", "/issues", raw, {**ALICE, **JSON}), 400,
           error="Invalid JSON request payload.")
expect("POST invalid fields -> 422", call("POST", "/issues", create_body(title="  ", priority="urgent"), {**ALICE, **JSON}),
       422, errors={"title": ["The title field is required."], "priority": ["The priority must be one of: low, normal, high."]})
expect("POST short title -> 422", call("POST", "/issues", create_body(title="ab"), {**ALICE, **JSON}), 422,
       errors={"title": ["The title must be between 3 and 120 characters."]})
expect("POST long description -> 422", call("POST", "/issues", create_body(description="x" * 2001), {**ALICE, **JSON}), 422,
       errors={"description": ["The description may not be greater than 2000 characters."]})
expect("POST missing priority -> 422", call("POST", "/issues", create_body(priority=...), {**ALICE, **JSON}), 422,
       errors={"priority": ["The priority must be one of: low, normal, high."]})
check("rejected creates stored nothing", top_id() == before, f"top id moved from {before}")

code, headers, created = expect("POST valid -> 201", call("POST", "/issues", create_body(title="  Crash on save  ", description=...),
                                                       {**ALICE, "Content-Type": "application/json; charset=utf-8"}), 201)
new_id = created.get("id") if isinstance(created, dict) else None
check("created issue fields", isinstance(created, dict) and new_id == 201 and created.get("ownerId") == 1
      and created.get("title") == "Crash on save" and created.get("description") == "" and created.get("priority") == "high"
      and created.get("status") == "open" and set(created) == ISSUE_KEYS, f"{created}")
check("Location header", header(headers, "Location") == f"/issues/{new_id}", f"Location={header(headers, 'Location')}")
_, _, fetched = expect("created issue is readable", call("GET", f"/issues/{new_id}"), 200)
check("readback matches", fetched == created)

# Update
update = json.dumps({"title": "Crash on save (Safari)", "description": "Repro attached.", "priority": "low", "status": "closed"})
invalid_update = json.dumps({"title": "x", "priority": "low", "status": "done"})
update_errors = {"title": ["The title must be between 3 and 120 characters."], "status": ["The status must be one of: open, closed."]}
expect("PUT anonymous -> 401", call("PUT", f"/issues/{new_id}", update, JSON), 401, error="Authentication required.")
expect("PUT text/plain -> 415", call("PUT", f"/issues/{new_id}", update, {**ALICE, "Content-Type": "text/plain"}), 415,
       error="Expected a JSON content type.")
expect("PUT malformed -> 400", call("PUT", f"/issues/{new_id}", "{", {**ALICE, **JSON}), 400, error="Invalid JSON request payload.")
expect("PUT invalid -> 422", call("PUT", f"/issues/{new_id}", invalid_update, {**ALICE, **JSON}), 422, errors=update_errors)
expect("PUT missing status -> 422", call("PUT", f"/issues/{new_id}", create_body(), {**ALICE, **JSON}), 422,
       errors={"status": ["The status must be one of: open, closed."]})
expect("PUT invalid on missing issue -> 422 (body before 404)", call("PUT", "/issues/99999", invalid_update, {**ALICE, **JSON}),
       422, errors=update_errors)
expect("PUT invalid by non-owner -> 422 (body before 403)", call("PUT", f"/issues/{new_id}", invalid_update, {**BOB, **JSON}),
       422, errors=update_errors)
expect("PUT missing issue -> 404", call("PUT", "/issues/99999", update, {**ALICE, **JSON}), 404, error="Issue not found.")
expect("PUT by non-owner -> 403", call("PUT", f"/issues/{new_id}", update, {**BOB, **JSON}), 403,
       error="Only the issue owner can update it.")
_, _, unchanged = expect("denied update changed nothing", call("GET", f"/issues/{new_id}"), 200)
check("still the created issue", unchanged == created)
_, _, updated = expect("PUT by owner -> 200", call("PUT", f"/issues/{new_id}", update, {**ALICE, **JSON}), 200)
check("updated fields", isinstance(updated, dict) and updated.get("title") == "Crash on save (Safari)"
      and updated.get("description") == "Repro attached." and updated.get("priority") == "low"
      and updated.get("status") == "closed" and updated.get("createdAt") == created.get("createdAt")
      and updated.get("id") == new_id and updated.get("ownerId") == 1, f"{updated}")
_, _, after = expect("update is readable", call("GET", f"/issues/{new_id}"), 200)
check("readback after update", after == updated)
_, _, seed_update = expect("bob updates his own issue 8", call("PUT", "/issues/8", update, {**BOB, **JSON}), 200)
check("issue 8 owner unchanged", isinstance(seed_update, dict) and seed_update.get("ownerId") == 2)
code, _, _ = call("PUT", "/issues/abc", update, {**ALICE, **JSON})
check("PUT /issues/abc -> 404", code == 404, f"-> {code}")

print()
if failures:
    print(f"{len(failures)} check(s) failed: {', '.join(failures)}")
    sys.exit(1)
print("All contract checks passed.")
