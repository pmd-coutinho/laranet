# M6.2 verification pass (0ee45d1)

I fast-forwarded the worktree to `m6.2-developer-experience` at 0ee45d1. `dotnet build -c Release` gave 0 warnings and 0 errors, and `dotnet test -c Release --no-build` passed **266/266**. I changed nothing in the repository and the worktree is clean. The harnesses live in `/tmp/claude-1000/-home-pedrocoutinho-orca-workspaces-laranet-m62-review/9a1025b3-c018-4b4b-bb7a-8f100c50f754/scratchpad/`:
- `probe/`: runtime requests.
- `gen/`: in-memory generator runs.
- `probe2/`: `--routes`.
- `cache/`: new, for incremental steps.

## 1. Original findings

| # | Status | Observed on 0ee45d1 |
|---|---|---|
| 1 | **Fixed** | `POST /private-setter {}`, `/private-ctor {}`, `/field {}` and `/override {}` each returned `422 {"errors":{"name":["The name field is required."]}}`. Before the fix they returned 200 with `name=NULL`. |
| 2 | **Fixed** | `GET /query-form` (`record QueryForm(string Term, int? Page) : IFormRequest`) returned `422 {"errors":{"term":["The term field is required."]}}`. A settable `string Term` property also gets the 422 (`GET /qset`). The check is keyed by the query key, runs only after `Validate()` passes, and README:409 now documents it accurately. |
| 3 | **Fixed** | `gen/cases/01_required_set.cs` compiles. The `required { get; set; }` property is now bound in the object initializer, and README:384 documents this. |
| 4 | **Fixed** | `Probe2.dll nested --routes` printed `IRepo<int>  -> scoped Outer<int>.Repo` and exited 1, because the kept middleware error is still reported. Before the fix it threw `ArgumentOutOfRangeException` and exited 134. |
| 5 | **Fixed** | `POST /hiding {}` (`new string? Name` hiding a required base `Name`) returned 200 `name=NULL`, as declared. |
| 6 | **Fixed** (by reading the code) | `IssueListQuery.Status` now has `[FromQuery(InvalidMessage = IssueRules.StatusInvalid)]`, and `contract_check.py` covers `status=open&status=closed`. I did not rerun the contract; the coordinator reports it at 61/61. |
| 7 | **Fixed (by design)** | `ServiceProvider.IsListingRoutes` is set on every provider before `Register` runs (Application.cs:253-254), and `Build()` sets it to false. The README and XML docs now say that `Register` and `Boot` both run under `--routes`. The README snippet for this does not compile, see N1. |
| 8 | **Fixed** | `gen/cases/02_nan_default.cs` compiles. The generated code reads `double p0m0 = double.NaN;` and `double p0m1 = double.PositiveInfinity;`. |
| 9 | **Fixed** | `?n=5%00`, `?n=5%00%00%00` and `?dbl=5%00` each return 422 with the member's message. NUL is also rejected for Guid, DateOnly and DateTimeOffset. |
| 10 | **Fixed** | `at=2026-01-01T10:00:00.` and `at=…%2B0100` both return 422. The documented forms still parse (`+01:00`, `Z`, 1-7 fraction digits, no offset), and a test covers them. |
| 11 | **Fixed (by design)** | Only public constructors are counted. `gen/cases/04` (a public and an internal constructor) now compiles, and LN015 says "no public constructor" for `gen/cases/03`. The README table and the Members paragraph say so. |
| 12 | **Fixed** | `gen/cases/06` reports `LN017: Members 'Page' and 'PAGE' of 'Q' both read the query key 'page'`. |
| 13 | **Fixed (by design)** | For `enum E { A, a, @class }` the generator emits branches for `A` and `class` only, with the message `must be one of: a, class.`. The README documents that the first declared name wins. |
| 14 | **Fixed** | `AddScoped(typeof(SelfRepo<>))` is listed as `SelfRepo<int>  scoped`. |
| 15 | **Partially fixed** | Models now use `EquatableArray` throughout, and `QueryObject` compares by value. An edit in another file, or an edit of the same length, stays cached. **A length-changing edit in a controller file still re-emits**, see N2. |
| 16 | **Fixed** | Fields are nested in `private static class FormRequiredMembers` and named `F{n}_{dispatcher}_{param}`, so `gen/cases/09` (an action named `A_f_RequiredMembers`) compiles. |
| 17 | **Fixed** | `QueryBindingReviewM62Tests.BindingThroughKestrelsQueryCollectionAllocatesOnlyTheQueryObject` measures a `DefaultHttpContext`-backed request through `Raw.Query`. |
| 18 | **Fixed** | The XML doc of `RouteParameterDescription.IsNullable` and `IsFormRequest`, and of `RouteParameterAttribute.IsNullable`, now covers nullable service, body and query parameters and the null check. |

## 2. New findings in the fix diff (`b1b1257..0ee45d1`)

### Minor

**N1. The README `IsListingRoutes` snippet does not compile (CS0104).** `src/LaraNet.Core/README.md` "Listing routes" snippet. The snippet has both `using LaraNet.Core.DependencyInjection;` and `using Microsoft.Extensions.DependencyInjection;`, and both namespaces contain a public `ServiceProvider` class. Repro: `gen/cases2/readme_boot.cs`, the snippet verbatim with a `Database` stub, run with `CASES=…/gen/cases2 dotnet gen/bin/Release/net10.0/Gen.dll`.
```
error CS0104: 'ServiceProvider' is an ambiguous reference between 'LaraNet.Core.DependencyInjection.ServiceProvider' and 'Microsoft.Extensions.DependencyInjection.ServiceProvider'
```
Fix options:
- Drop the `Microsoft.Extensions.DependencyInjection` using and call `app.GetService(typeof(Database))`.
- Write `: LaraNet.Core.DependencyInjection.ServiceProvider`.
- Add a using alias.

The template's provider files avoid this problem; this snippet does not.

**N2. Incremental caching still breaks on any length-changing edit in a controller file, and the caching test hides this.** `EndpointModel.Location` (`LocationInfo`, which holds the span and line positions) is part of model equality. Adding one character above an endpoint therefore shifts every later endpoint's span, and the whole registry is emitted again. Typing in an action body is the most common IDE edit. Repro: `cache/Program.cs`, a controller with two endpoints, editing the first action's body text.
```
same length: Endpoints=[Cached,Cached]   output=[Cached]
longer body: Endpoints=[Cached,Modified] output=[Modified]
```
`GeneratorCachingM62Tests.RerunOnAnUnrelatedEditIsCached` replaces `BODY` with `EDIT`, which has the same length, so it never exercises this case. Fix options:
- Exclude `Location` from `EndpointModel` equality and re-derive locations only for diagnostics. A diagnostic's position can then go stale until the next real change.
- Or accept the limitation and make the test and its comment honest: add a length-changing edit and assert the current behaviour.

This is not a correctness bug. It is a gap in the claim made for #15.

**N3. A public non-`readonly` field is now always required, even though JSON does not read fields by default.** `FormRequiredMembers.cs:93-97`. With the default `IncludeFields = false`, STJ never sets the field, so a field initialised to `null!` returns 422 on every request, including requests whose JSON contains the key. Repro: `probe`, `public string Tag = null!;` on an `IFormRequest` body.
```
POST /pubfield {"tag":"x"} => 422 {"errors":{"tag":["The tag field is required."]}}
```
The README documents this ("a field it never sets stays null and is a 422 too"). The message is still misleading, though: the client sent `tag`. Before the fix this request reached the action with `null`. Fix options:
- Include public fields only when `[JsonInclude]` is present, or when `IncludeFields` is set. The generator can read `[JsonSourceGenerationOptions(IncludeFields = true)]`, and the runtime options are available in `FormRequiredMembers`.
- Or report a warning for a non-nullable public field without `[JsonInclude]`.

### Nits

**N4. The constructor choice differs from STJ when there are several public constructors.** `ConstructorParameters` (`FormRequiredMembers.cs:118-125`) unions the parameters of every public constructor. Without `[JsonConstructor]`, STJ uses the public parameterless constructor whenever one exists. A get-only property that only a second constructor sets is treated as required, but JSON never sets it, so every request returns 422. Repro (`probe`, `TwoCtorForm` with `public TwoCtorForm()`, `public TwoCtorForm(string name)` and `public string Name { get; } = null!;`):
```
POST /twoctor {"name":"x"} => 422 {"errors":{"name":["The name field is required."]}}
```
Fix: when a public parameterless constructor exists and none is marked `[JsonConstructor]`, use no constructor parameters. Otherwise use the single public constructor's parameters. The README wording "otherwise a public one" would need the same correction.

**N5. A private `new` member that hides a required public base property disables the check.** `deciding` takes the derived private declaration, which is skipped as non-public. STJ binds the base public property instead, which can be null, and the action reads it. Repro (`probe`, `class PrivateHide : PubBase { private new string? Name { get; set; } }`):
```
POST /privhide {} => 200 name=NULL
```
This case is contrived. Fix: when the deciding declaration is invisible to JSON (non-public and without `[JsonInclude]`), continue to the next declaration of the same name.

**N6. The query null check tests the value passed to the constructor, not the member.** A constructor parameter `string sort` whose constructor normalises the value (`Sort = sort ?? "new"`) still returns 422 `The sort field is required.` when the key is missing. The same happens for a non-nullable string constructor parameter that maps to no property. This follows from the design ("tested on the value the binder passed in"). It could be documented in one line ("declare the parameter `string?` if your constructor supplies a default").

**N7. Stale comments.**
- `EquatableArray.cs:12-13` still says "QueryObject still holds ImmutableArrays, so an endpoint with a [FromQuery] parameter is re-emitted until that model is converted too". `QueryObject` has been converted.
- The class summary of `GeneratorCachingM62Tests` says "(Query objects are not covered yet ...)", but the test includes `[FromQuery] IssueListQuery` and asserts that its dispatcher is generated.
- The XML doc of `RouteParameterAttribute.IsFormRequest` (`RouteMetadataAttributes.cs:54`) still says "The body type implements IFormRequest", but the attribute is also set for query objects.

**N8. The field index is computed by rescanning the buffer.** `EmitRequiredMemberCheck` computes `F{index}` as `fields.ToString().Count('\n') / 4`. This allocates and scans the whole buffer once per form parameter (quadratic), and it is tied to each field emitting exactly four lines. Pass a counter instead.

## Checked and fine (new code)

- **`FormRequiredMembers.Collect`:**
  - `[JsonInclude]` with a setter of any accessibility.
  - Non-public `[JsonConstructor]`, with constructor parameters taken from the most-derived type only, as STJ does.
  - An override inheriting the base's `[JsonIgnore]` and `[JsonPropertyName]` through `OverriddenProperty`.
  - The most-derived declaration decides, while output stays base-first.
  - Implicitly declared members (backing fields) are skipped.
  - Getters the generated code cannot read are skipped (`IsAccessible` with `GivesAccessTo`).
- **Query null check:** it is emitted after `QueryBinding.Validate`, and the 422 keys and messages are literal query keys. Settable members are tested through the getter, and members without a readable getter are skipped. `InvalidMessage` does not replace the required message: a repeated key gives `Pick a term.` and a missing key gives `The term field is required.`, which is consistent with the README.
- **QueryBinding strictness:** `HasIsoOffsetOrNone` handles `Z`, `±hh:mm`, no offset, and a raw `+` decoded to a space (rejected later by ParseExact). Lowercase `t`/`z` and out-of-range offsets are still rejected. The NUL checks use vectorised `Contains`, so the success path costs nothing measurable.
- **Nested `FormRequiredMembers` class:** it cannot collide with a dispatcher name (dispatcher names always contain `_`). Generated code refers to the Core type through `global::`. The `F{n}_` prefix is unique.
- **`EquatableArray`:** `default` and `Empty` compare equal and hash the same. The implicit conversion from `ImmutableArray` handles `IsDefault`. `QueryObject` (a sealed record) and `QueryMember` compare by value (`QueryModelsHaveValueEquality`).
- **Route listing `TypeName(type, substitute)`:** it handles nested generics and inherited type parameters (`Outer<int>.Repo`) and self-registered open generics. Non-generic paths are unchanged.
- **Hot path:** the per-request dispatch and kernel code did not change. The only additions on the path are NUL and offset scans in `QueryBinding`, and the query null tests, which are one `is null` test per non-nullable string of an `IFormRequest` query.
- **README vs code:** the Form requests member rules, the Query strings rows for int/long, DateTimeOffset and enums, the LN015 and LN017 table rows, the Validation paragraph, and the `IsListingRoutes` text all match the behaviour observed above, except the snippet in N1.
