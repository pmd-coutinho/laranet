# Strict query binding · Second consumer

**2026-12-14 · Accepted by the owner. Strict query binding is supported for its documented scalar contract, no longer provisional. Do not add a lenient mode yet.**

The [M6.2 correction](2026-12-14-m62-correction.md) kept `[FromQuery]` **provisional** until a second consumer used the same strict contract. The issue tracker's `GET /issues` was the only consumer, with two keys. The publishing API in `src/PoC.App` deliberately parses leniently and was not migrated.

This record adds the second consumer, `GET /issues/search`, to the issue tracker. It has seven keys. We wrote its strict contract in [SPEC.md](../../samples/SPEC.md#get-issuessearch) before implementing it. We then built it three ways:

- with `[FromQuery]` in the LaraNet sample;
- by hand in the Minimal API sample;
- by hand on a raw LaraNet `Request`, in the test suite.

All three give byte-for-byte identical answers. That held for every valid query and for all 46 bad queries in the suite. Base `3e08b45`. LaraNet was built from source and packed as `0.4.0-local`, with no framework changes.

## The consumer

`GET /issues/search?q=&status=&priority=&owner=&sort=&page=&per_page=` returns `{"items":[…],"page":p,"perPage":n,"total":t}`.

| Key | Contract | What it exercises |
|---|---|---|
| `q` | required, 1–100 characters after trimming, no control characters | A required key, with separate messages for missing and invalid values |
| `status` | `open` or `closed` | A case-sensitive closed set, shared with `GET /issues` |
| `priority` | a comma-separated list of `low`, `normal` and `high` | A multi-value filter |
| `owner` | an integer of 1 or more | An integer filter |
| `sort` | `newest`, `oldest` or `priority`, case-sensitive | A sort key |
| `page` | 1–1000, default 1 | Paging |
| `per_page` | 1–100, default 20 | Paging with a renamed key |

Every key is strict. Each key gives one message, whether the value is missing, repeated, empty, out of range, of the wrong type or contains NUL. Integers take digits only. All invalid keys are reported together in one 422. The order of the keys in `errors` is not part of the contract (see gap 4).

### `[FromQuery]` version

From [`SearchQuery.cs`](../../samples/IssueTracker.LaraNet/SearchQuery.cs):

```csharp
public sealed record IssueSearchQuery(
    [FromQuery(InvalidMessage = IssueRules.SearchTextInvalid)] string Q,
    [FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status,
    [FromQuery(InvalidMessage = IssueRules.PriorityFilterInvalid)] string? Priority,
    [FromQuery(InvalidMessage = IssueRules.OwnerInvalid)] int? Owner,
    [FromQuery(InvalidMessage = IssueRules.SortInvalid)] string? Sort,
    [FromQuery(InvalidMessage = IssueRules.PageInvalid)] int? Page,
    [FromQuery(Name = "per_page", InvalidMessage = IssueRules.PerPageInvalid)] int? PerPage) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateSearch(Q, Status, Priority, Owner, Sort, Page, PerPage);

    public IssueSearch ToSearch() => IssueRules.ToSearch(Q, Status, Priority, Owner, Sort, Page, PerPage);
}

[Get("/issues/search")]
public Response Search([FromQuery] IssueSearchQuery query, IIssueStore store)
    => Response.Json(store.Search(query.ToSearch()), AppJsonContext.Default.IssueSearchPage);
```

### Hand-parsed versions

- **Minimal API.** `Search`, `Single` and `Integer` in [`IssueEndpoints.cs`](../../samples/IssueTracker.MinimalApi/IssueEndpoints.cs).
- **LaraNet.** `SearchByHand` in [`QueryBindingSecondConsumerTests.cs`](../../tests/LaraNet.Tests/QueryBindingSecondConsumerTests.cs).

Both versions follow the same steps:

1. Read each key's raw values.
2. Reject a repeated key.
3. Parse integers as digits only, rejecting NUL.
4. Run the same domain validator.
5. Let each binding error replace the validator's message for its key.

The domain rules in `IssueRules.ValidateSearch`, `ToSearch` and `ParsePriorities` are shared by all three versions, so they are not counted below.

## Comparison

### Code

Counts exclude blank lines and comments.

| | `[FromQuery]` | By hand on LaraNet `Request` | By hand on Minimal API |
|---|---:|---:|---:|
| Query type | 13 | — | — |
| Action, including its route attribute or `MapGet` line | 3 | 22 | 23 |
| Parsing helpers | — | 18 | 19 |
| **Total for the HTTP layer** | **16** | **40** | **42** |

**Parsing that `[FromQuery]` removed:**

- seven repeated-key checks;
- three strict integer parses, including NUL rejection;
- the 422 response;
- merging the binding errors with the validator's errors.

Two keys are still parsed by domain code rather than by the binder: the `priority` list and the case-sensitive `sort` (see gaps 1 and 2). The hand-parsed versions use that same domain code. In this consumer, `[FromQuery]` never needed more code than hand parsing.

### Bad input

Every row passed on all three versions with an identical status and body. For the full lists, see the [contract checker](../../samples/contract_check.py) (44 cases over HTTP) and the [test suite](../../tests/LaraNet.Tests/QueryBindingSecondConsumerTests.cs) (46 cases).

The last column shows what ASP.NET Core's own binding does when the same keys are bound with `[AsParameters]`. This is the Minimal API equivalent of `[FromQuery]`. The results come from a [scratch probe](../evidence/query-binding-second-consumer/aspnet-asparameters-probe.md).

| Input | `[FromQuery]` and both hand parsers | ASP.NET Core `[AsParameters]` |
|---|---|---|
| Missing required `q` | 422 `{"errors":{"q":["The q field is required."]}}` | 400, empty body |
| Empty: `q=`, `owner=`, `sort=` | 422 with that key's message | `q=` is accepted as an empty string. `owner=` and `sort=` give 400 with an empty body |
| Repeated: `q=a&q=b`, `owner=1&owner=2`, `status=open&status=` | 422 with that key's message | `q` is joined to `"a,b"` and accepted with 200. `owner` gives 400. `status` drops the empty value and is accepted as `open` |
| Out of range: `owner=0`, `page=1001`, `per_page=101` | 422 with that key's message | Accepted. The action would have to check the range |
| Wrong type: `owner=abc`, `owner=99999999999`, `page=x` | 422 with that key's message | 400, empty body |
| Signs and whitespace: `owner=+1`, `owner=%201` | 422 | Accepted as 1 |
| NUL: `owner=1%00` | 422 | Accepted as 1 |
| NUL in text: `q=a%00b` | 422, rejected by the domain validator | Accepted |
| Case: `status=Open`, `sort=NEWEST` | 422 | `sort=NEWEST` gives 400, because the enum parse is case-sensitive. `sort=1` binds to `Oldest` |
| Several bad keys | One 422 that lists every key | 400, empty body |

The strict contract fits `[FromQuery]` with no workaround for missing, empty, repeated, wrong-type and NUL values on scalar keys. With `[AsParameters]`, the Minimal API version would have needed hand parsing for all of them. That is why the sample reads `request.Query` directly, as it already did for `GET /issues`.

## Gaps found

None of these gaps needed a framework change. Each has a workaround that is no longer than hand parsing.

1. **Lists.** A list member is a build error (LN016), and a repeated key is always a 422. A multi-value filter must therefore be a comma-separated `string` that `Validate()` splits. The contract was written as a comma list from the start. A contract that uses repeated keys, such as `priority=low&priority=high`, could not be bound at all and would need a `Request` parameter.
2. **Case-sensitive values.** An enum member accepts its names in any case, so `sort=NEWEST` would bind as `Newest`. The contract says values are case-sensitive, consistent with `status`, so `sort` is a `string` checked by the domain. Enum values also cannot be renamed on the wire, so a value like `-created` cannot be expressed as an enum. ASP.NET Core does the opposite: its enum parse is case-sensitive and accepts numbers.
3. **One message per key needs `InvalidMessage` on every member.** Without it, `owner=abc` would get the binder's message, `The owner field must be a whole number.`, but `owner=0` would get the domain's message, `The owner must be a positive integer.` To give one message per key, all seven members repeat the attribute. This adds noise but needs no workaround.
4. **Key order in combined errors comes from the binder.** The validator's keys come first, followed by binding errors in declaration order. For example, with `owner=abc&sort=x&page=0`, `owner` is reported after `sort` and `page`. This SPEC leaves key order out of the contract. The `GET /issues` contract fixes the order instead, by writing the binder's rule into the SPEC. A hand parser has to merge errors the same way to match byte for byte. The suite pins the actual bytes.
5. **Signed integers are parsed before the range check.** The binder accepts `-1`, and the range check then rejects it. Because every key here has one message, this cannot be observed. It would become observable if a contract gave "not a number" and "out of range" different messages.

## Lenient consumers

**They can coexist today.** `[FromQuery]` is opt-in per parameter. The publishing API reads `request.Query(...)` and uses `PageRequest.FromQuery(string?, string?)`, which falls back to defaults. That code is untouched, and its tests still pass. One application can mix both styles, as the issue tracker now does with two strict endpoints next to its body-bound ones. No switch is needed.

**They cannot adopt `[FromQuery]` without a behavior change.** For example, `GET /api/v1/posts?page=abc` returns page 1 today, but would get a 422. The same applies to these inputs:

- `page=+2` and `page=%202`, which `NumberStyles.Integer` accepts;
- `page=1&page=2`, which `Request.Query` joins to `"1,2"` and which then falls back to the default.

Declaring the members as `string?` and parsing them in a computed property would keep the current behavior. But that is hand parsing moved into another place, so it is no gain.

**Smallest change, if a lenient consumer asks for typed binding.** Add one option to the existing attribute:

```csharp
[FromQuery(OnInvalid = QueryInvalid.UseDefault)] int? Page   // QueryInvalid { Reject (default), UseDefault }
```

With `UseDefault`, the generated code would:

- parse with `NumberStyles.Integer`;
- leave the member at its default, without an error, when a value is unparsable, empty or repeated.

Clamping, such as limiting `pageSize` to 100, would stay in a get-only computed property. The change touches the attribute and one branch in the generator's emit step. Nothing asks for it today: the publishing API's lenient parsing takes one line per endpoint with `PageRequest.FromQuery`. **Not implemented.** Implement it only when a lenient endpoint is actually migrated.

## Verification

```sh
scripts/pack-local.sh
dotnet build samples/IssueTracker.LaraNet -c Release --force
dotnet build samples/IssueTracker.MinimalApi -c Release
# Start each sample fresh (ports 5181 and 5182), run samples/contract_check.py against each, then stop both.
dotnet test LaraNet.PoC.sln -c Release
```

- **Contract.** Both samples pass 142 of 142 checks on fresh processes ([LaraNet](../evidence/query-binding-second-consumer/contract-laranet.txt), [Minimal API](../evidence/query-binding-second-consumer/contract-minimalapi.txt)). Before this change there were 68. The 74 new checks are 10 valid searches, each checked for status, results and paging, and 44 bad queries. For 12 representative bad queries, the two samples' raw bodies were also compared directly, and they were identical, including key order.
- **Suite.** The Release build had no warnings, and 338 of 338 tests passed: the 280 existing tests and 58 new ones. The new tests run every case through the `[FromQuery]` action and the hand-parsed action on the same in-memory app. They assert that the two answer the same bytes, check the error set for each bad query, and check that the `[FromQuery]` action never runs on bad input. They also check the route listing and the exact bytes of one combined error.
- **Test project.** The test project now references `IssueTracker.Domain` and links the sample's `SearchQuery.cs`. The query type is therefore compiled by the in-repo generator, not the packaged one. The shared `UnusedRouteServices` registers a throwing `IIssueStore`, so the two end-to-end tests that map every generated route still pass startup validation.
- **Performance.** No load benchmark was run, as agreed for this machine. The new endpoint is not on any benchmark path, and `GET /issues` was not changed.

## Decision

**Strict query binding is supported for its documented scalar contract.** It is no longer provisional. We wrote a second consumer's strict contract before implementing it. That contract has seven keys, including a required key, three integers, a renamed key and paging. `[FromQuery]` implemented it without framework changes, in 16 lines against 40–42 by hand. It matched two independent hand parsers byte for byte on every bad input the contract names. The publishing API coexists cleanly, and its behavior is unchanged.

- **No lenient mode now.** If a lenient endpoint is migrated, implement the `OnInvalid = UseDefault` option above, and nothing larger.
- **Do not add list members or case-sensitive enums until a consumer needs them.** Gaps 1 and 2 are the first candidates. A consumer whose contract uses repeated keys, or exact-case enum values, would be the trigger. Until then, the workaround is a `string` member checked by `Validate()`.
- **The README is unchanged.** It never described the feature as provisional. It already documents the behavior behind gaps 1–4: LN016, enum names in any case, `InvalidMessage`, and the merge order. The [roadmap](../../ROADMAP.md) and the [M6.2 correction record](2026-12-14-m62-correction.md) now point to this record.

**Caveat.** The same author wrote the second consumer's contract and all three implementations, inside the same sample application. The contract was written before the code, and it chose natural rules (exact-case values, a comma list) even where they were awkward for the binder. Still, the consumer is not an independent application that asked for strictness. This caveat was put to the owner, who accepted the decision with it.

**What would reopen this decision:**

- an independent consumer whose strict contract the binder cannot express without falling back to `Request`;
- a case where `[FromQuery]` and a hand parser of the same contract disagree;
- a supported non-nullable member that reaches an action as null.
