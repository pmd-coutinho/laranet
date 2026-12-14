# M6.2 adversarial review: findings

Reviewed: `git diff m6-second-application...HEAD -- LaraNet.PoC` (HEAD b1b1257). Nothing in the repository was changed; the worktree is clean.

Full suite: `dotnet build -c Release` 0 warnings, 0 errors; `dotnet test -c Release --no-build` **230/230 passed**.

Repro harnesses (outside the repo, in the scratchpad):
- `probe/` is a console app referencing `LaraNet.Core` and the generator as an analyzer. It sends requests through `app.Kernel` with a real `DefaultHttpContext` query string.
- `gen/` runs `RouteDispatcherGenerator` in memory over `gen/cases/*.cs` and prints generator diagnostics and the errors that remain in the compiled output.
- `probe2/` covers the route listing, `--routes`, exit codes and the middleware check.

All paths are under `/tmp/claude-1000/-home-pedrocoutinho-orca-workspaces-laranet-m62-review/9a1025b3-c018-4b4b-bb7a-8f100c50f754/scratchpad/`.

---

## Major

### 1. The non-null guarantee for `IFormRequest` bodies can be bypassed: the action receives `null` for a non-nullable member
`src/LaraNet.Generators/FormRequiredMembers.cs:72-90`

`Collect` treats a member as one JSON can set only in three cases: it has a **public** setter, it matches a parameter of a **public** constructor, or it is a non-override **property**. System.Text.Json sets members in more ways than that. The README says (Core README:312) "A non-nullable reference-type member (`string Title`) is never `null` in the action" and that the check "covers the public properties JSON can set ... and those of a base type". Both statements are false for the cases below.

Repro (`probe/Program.cs`, body `{}`). Every case should give 422 `The name field is required.`; every case gave the following:
```csharp
public sealed class PrivateSetterForm : IFormRequest   // [JsonInclude] + private setter
{ [JsonInclude] public string Name { get; private set; } = null!; public Dictionary<string,string[]>? Validate() => null; }
public sealed class PrivateCtorForm : IFormRequest     // non-public [JsonConstructor] (supported since .NET 8)
{ [JsonConstructor] private PrivateCtorForm(string name) => Name = name; public string Name { get; } ... }
public sealed class FieldForm : IFormRequest           // [JsonInclude] field
{ [JsonInclude] public string Name = null!; ... }
public abstract class AbsForm : IFormRequest { public abstract string? Name { get; set; } ... }
public sealed class OverrideForm : AbsForm { public override string Name { get; set; } = null!; }  // IsOverride => skipped
```
```
POST /private-setter {} => 200 name=NULL
POST /private-ctor   {} => 200 name=NULL
POST /field          {} => 200 name=NULL
POST /override       {} => 200 name=NULL
```
Suggested fix:
- Treat a property as settable when it has `[JsonInclude]`, whatever its setter's accessibility.
- Take constructor parameters from the constructor STJ would actually use: the `[JsonConstructor]` one at any accessibility, otherwise the single public one.
- Collect `[JsonInclude]` fields, and public fields too, because `IncludeFields` is a runtime option and the check is cheap.
- For an override, use the most-derived declaration's annotation instead of skipping it: walk the chain most-derived first and key `seen` by name.
- At minimum, correct the README's "never null" sentence.

### 2. A `[FromQuery]` type that implements `IFormRequest` gets no null check, and the docs contradict each other on this
`src/LaraNet.Generators/RouteDispatcherGenerator.Query.cs:367-400` (`EmitQueryBinding`); Core README:385; `RouteListing.cs:70`

Feature 1 guards bodies only. The query path passes `p0mN!` into a non-nullable `string` constructor parameter and calls the action. Repro:
```csharp
public sealed record QueryForm(string Term, int? Page) : IFormRequest { public Dictionary<string,string[]>? Validate() => null; }
[Get("/query-form")] public Response F([FromQuery] QueryForm q) => Response.Text(q.Term is null ? "NULL" : q.Term);
```
`GET /query-form` returned `200 term=NULL`.

The README contradicts itself in three places:
- README:385 says a non-nullable query string "still receives `null` for a missing key, **as a JSON body does**". That is no longer true for `IFormRequest` bodies after this milestone.
- README:312 says a non-nullable member of an `IFormRequest` is "never null in the action".
- The listing prints `query, IFormRequest`, and `RouteParameterDescription.IsFormRequest` is documented as "validated before the action".

`Validate()` also runs **even when binding failed**, so a `Validate()` that dereferences `Term` throws `NullReferenceException`, which surfaces as a 500 instead of a 422.

Suggested fix (either option works):
- (a) Emit the same `FormRequiredMembers` check after `QueryBinding.Validate` for `IsForm` query objects, keyed by the query key. This is cheap and consistent.
- (b) Issue a warning, for example LN020, for a non-nullable `string` member of a query type, and rewrite README:385 to drop "as a JSON body does" and say that `IFormRequest` query objects are not null-checked.

---

## Minor

### 3. A `required` settable property on a query type makes the generated code fail to compile (CS9035), with no LN diagnostic
`RouteDispatcherGenerator.Query.cs:300-309, 380-389`

A `{ get; set; }` property is assigned *after* `new T()`, so `required` members are never set in an object initializer. Repro (`gen/cases/01_required_set.cs`):
```csharp
public sealed class Q { public required string Name { get; set; } public int? Page { get; set; } }
public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text(q.Name); }
```
Output: `CS9035 Required member 'Q.Name' must be set in the object initializer` inside `GeneratedRouteRegistry.g.cs`. `required ... { get; init; }` works, because it goes through the initializer. Two fixes are possible:
- Treat `IsRequired` properties like `init`: read them into a local and set them in the initializer.
- Report an LN diagnostic. Unless the constructor has `[SetsRequiredMembers]`.

### 4. `--routes` crashes when an open-generic registration's implementation is a nested type of a generic class
`src/LaraNet.Core/Routing/RouteListing.cs:429`

`type.Name[..type.Name.IndexOf('`')]` assumes the name has a backtick. `Outer<>.Repo` has the name `Repo`, with no backtick, but `IsGenericTypeDefinition` is true for it. Repro (`probe2`, mode `nested`):
```csharp
public interface IRepo<T> { }  public sealed class Outer<T> { public sealed class Repo : IRepo<T> { } }
s.AddScoped(typeof(IRepo<>), typeof(Outer<>.Repo));      // valid for MS DI
[Get("/a")] public Response A(IRepo<int> repo) => ...;
```
`dotnet Probe2.dll --routes` threw `ArgumentOutOfRangeException: length ('-1')` from `RegistrationLookup.Describe`, and the process exited with 134 instead of printing the listing. Suggested fix: when there is no backtick, use `TypeName(type)` for the name, or strip the arity only when `IndexOf('`') >= 0`.

### 5. A `new`-hidden *nullable* member is wrongly required (false 422)
`FormRequiredMembers.cs:66-96`

`Collect` walks the chain from the base type first. With `seen` keyed by name, the base's non-nullable `Name` is added. The derived `new string? Name` is skipped because it is nullable. STJ and the generated access `form.Name` both use the derived property. Repro:
```csharp
public class BaseForm : IFormRequest { public string Name { get; set; } = ""; ... }
public sealed class HidingForm : BaseForm { public new string? Name { get; set; } }
```
`POST /hiding {}` and `{"name":null}` both returned `422 {"errors":{"name":["The name field is required."]}}`, although the member is declared optional. Suggested fix: walk the chain from the most-derived type and let the first declaration of a name decide, including its nullability. The query collector already does this (`Query.cs:209-221`).

### 6. Sample contract drift: a repeated `status` key now gets a message that is not in the contract
`samples/IssueTracker.LaraNet/Requests.cs:25-32`; `samples/SPEC.md:28`

The SPEC says invalid list values "return 422 with the errors [`IssueRules.ValidateListQuery`] returns". Before M6.2, LaraNet joined repeated values (`request.Query` gives `"open,closed"`) and returned `IssueRules.StatusInvalid`. The Minimal API sample's `string? status` still does the same, because `StringValues` converts to a comma-joined string. LaraNet now returns `{"errors":{"status":["The status field may only be given once."]}}`. The same mechanism is shown generically by `GET /q?N=1&n=2` → `422 {"errors":{"n":["The n field may only be given once."]}}`. `limit` is unaffected, because `InvalidMessage` also replaces the repeated message. Suggested fix: add `[FromQuery(InvalidMessage = IssueRules.StatusInvalid)]` to `Status`, and add `status=open&status=closed` to `contract_check.py`. Alternatively, document the difference in SPEC.

### 7. `--routes` still runs every provider's `Boot`, but the docs say nothing starts
`src/LaraNet.Core/Hosting/Application.cs:256-258`; Core README:219; `Application.RunAsync(string[])` XML doc

`Build(args)` builds the container and calls `provider.Boot(serviceProvider)` before the listing. `Boot` is where an app would migrate or warm a database, or resolve singletons that open connections. The README says `--routes` "returns without starting the server or any worker". That holds for Kestrel and `IHostedService`, but users will read it as "no side effects". Suggested fix: say explicitly that `Register` and `Boot` run under `--routes`. Optionally expose `Application.IsRouteListingRequested` in the provider docs so that `Boot` can skip expensive work.

### 8. A `NaN` or infinity default on a `double` constructor parameter generates code that does not compile
`RouteDispatcherGenerator.Query.cs:331`

`number.ToString("R") + "d"` produces `NaNd` and `Infinityd`. Repro (`gen/cases/02_nan_default.cs`): `public sealed record Q(double Ratio = double.NaN, double Max = double.PositiveInfinity);` gives `CS0103 The name 'NaNd' does not exist` and `'Infinityd'`. Suggested fix: emit `double.NaN`, `double.PositiveInfinity` and `double.NegativeInfinity`. `SymbolDisplay.FormatPrimitive` does not handle these either.

---

## Nits

9. **Numbers accept trailing NUL characters.** `QueryBinding.cs:91-134`. .NET's number parser ignores trailing `\0`, so the following are accepted: `?n=5%00` → 200 `n=5`, `?n=5%00%00%00` → `n=5`, `?dbl=5%00` → `dbl=5`. The README says "digits with an optional leading `-` ... no spaces". This is harmless, but it contradicts the "strict" claim. Fix: reject the value when it contains `'\0'`, or check `value.AsSpan().IndexOfAnyExcept("0123456789-.eE+")`.
10. **DateTimeOffset is laxer than documented.** `QueryBinding.cs:146-150`. `.FFFFFFF` accepts a bare trailing dot: `2026-01-01T10:00:00.` → 200. `K` accepts `+0100` with no colon. Both are outside the documented `yyyy-MM-ddTHH:mm[:ss[.fffffff]]` with `Z` or an offset. Fix: use `.fFFFFFF` (at least one digit), or document the extra forms.
11. **LN015 counts internal constructors but says "public".** `Query.cs:193` (`Public or Internal or ProtectedOrInternal`). `class Q { public Q(){} internal Q(int x){} }` → `LN015 ... it has 2 public constructors`. README:170 says "exactly one public constructor". Fix: count public constructors only, or say "accessible".
12. **Two properties whose names differ only in case: the second is silently never bound.** `Query.cs:205-221`. The dictionary is `OrdinalIgnoreCase`, so for `public int? Page {get;set;} public int? PAGE {get;set;}` the generated code binds `Page` only. No LN017 is reported, although both would read key `page` (`gen/cases/06_case_props.cs`). Fix: report LN017 for such a pair.
13. **Enum members that differ only in case.** For `enum E { A, a, @class }` the `a` branch is unreachable, and the message reads `must be one of: a, a, class.` (`gen/cases/05_enum_case.cs`). Either warn, or de-duplicate the message.
14. **Listing shows a self-registered open generic as served by another class.** `AddScoped(typeof(SelfRepo<>))` lists as `SelfRepo<int>  -> scoped SelfRepo<int>` instead of `scoped`. `Describe` leaves `implementation` null on the open-generic path (`RouteListing.cs:427-430`), so `ImplementationType == ServiceType` is false.
15. **Incremental caching: `EquatableArray` has no effect.** `FormRequiredMembers.cs:15-48` says it exists "so incremental models that hold one still compare equal". `ParamBinding` lives inside `ImmutableArray<ParamBinding>` in `EndpointModel` and `ExtractionResult`, and `ImmutableArray<T>.Equals` is reference equality. The new `QueryObject` (a sealed record) and `QueryMember` also hold `ImmutableArray<QueryMember>` and `ImmutableArray<string>`. Model equality therefore never holds, and every edit re-emits everything. Caching was already defeated by the M6.1 models, so this is not a regression. The comment overstates what the type does; either use `EquatableArray` throughout or drop the claim.
16. **Dispatcher-level field name collision.** The field `{Controller}_{Method}_{param}_RequiredMembers` collides with the dispatcher of an action named `{Method}_{param}_RequiredMembers` on the same controller: `CS0102` and `CS0119` (`gen/cases/09_field_collision.cs`). This is contrived. Suffix the field with a character that is not valid in an identifier from source, or nest the fields in a private static class.
17. **The allocation test measures the test-only path.** `QueryBindingM62Tests.BindingAllocatesOnlyTheQueryObject` uses `Request.Create(..., query: Dictionary)`, which goes through `_testQuery`. It never exercises `Raw.Query` (`Request.QueryValues`, line 133), the production path, although the comment says "as Kestrel's parsed query does". Add a variant on a `DefaultHttpContext`-backed request, measured after a warm-up that parses `Query` once.
18. **`RouteParameterDescription.IsNullable` is under-documented.** The XML doc (`RouteListing.cs:69`) says "an optional current user, or a route model that receives null". The flag is also set for nullable service, body and query parameters.

---

## Checked and fine

- **Query parsing.** Invariant culture under `de-DE` is covered by tests. Overflow (`2147483648`, 32-digit decimal) → 422. `1e400` → 422 (`IsFinite`). Fullwidth and other Unicode digits (`%EF%BC%95`) → 422. A leading `+` and `%2B` → 422. `-0` → 0. `.` → 422 and `5.` → 5 for decimal. An empty value is a value. Repeated keys, including keys that differ only in case (`?N=1&n=2`) → 422. Percent-encoded keys are decoded by `QueryCollection`. `DateOnly` with an impossible date → 422. `DateTimeOffset` out of range → 422. Enum names are case-insensitive; numbers, comma lists and padding are rejected. `bool` accepts `True`. `Guid` accepts whitespace padding and the `{0x..}` form, as documented ("any format Guid.TryParse accepts").
- **Generated code compiles for:** a generic query type nested in a class, a query type in the global namespace, keyword member names (`@class`, `@event`), keyword enum members, keyword form members and parameter names (`@params`), a generic `IFormRequest` body (`Env<string>` with `T Value`), `required init` on a query type, a nullable `[FromQuery] Q?` parameter, the same query type twice in one action, `[FromQuery]` on a positional parameter and on a `property:` target, an explicitly implemented `IFormRequest.Validate`, `protected internal set`, and decimal, long and int min-value defaults.
- **Constructor visibility.** A query type from another assembly whose only constructor is internal gets LN015, not a compile error.
- **Diagnostics.** IDs LN014-LN019, their severities (LN019 Warning, the rest Error) and their messages match the README table. LN016 for one type used by two actions is reported once, as documented. An invalid query type does not generate the route.
- **Merge order** of `Validate()` and binding errors matches the README: `Validate()` keys come first, then a binding error replaces the message for its key.
- **Response ordering.** 401 comes first. After that, body, query and route model run in parameter order, then `[Can]`. Both the README and the listing header state this. Parameter-order dependence is documented.
- **JSON names for required members.** `[JsonPropertyName]` wins over the naming policy (snake_case is tested). The reflection fallback uses the same `Request.DefaultJsonOptions` as `JsonAsync<T>`. `JsonIgnoreCondition` handling (Always=1; `WhenWriting*` and `Never` are still checked) and `[JsonExtensionData]` are correct.
- **Hot path vs 8efb32d.**
  - `MiddlewareFactory.For<T>()` returns a cached static delegate that costs the same as the old static lambda; the `ConditionalWeakTable` is touched only at registration and listing.
  - Nothing in the kernel or core changed for dispatch, and nothing dedupes middleware delegates by reference, so sharing one delegate per type changes no behaviour.
  - The required-member check is one `is null` test per member on the success path; the `FormRequiredMembers` statics are allocated once at type initialisation.
  - Query binding allocates only on the error path, apart from the object itself and ASP.NET's own parsed query.
  - The new metadata attributes are read only by `DescribeRoutes`.
- **The `Build()` middleware check** produced no false positives for: middleware registered in `WithServices` or a provider, `m.Use<T>()`, `UseSingleton<T>()`, middleware also used as `[Middleware<T>]` (registered by `RegisterControllers`), an open-generic middleware registered via `typeof(Mw<>)`, and hand-written factories, which are skipped. Keyed-only registrations are correctly reported as missing, because `GetRequiredService` would fail too.
- **Listing vs MS DI.** Last registration wins. `Replace` shows the replacing class with no "replaces" count, which is correct. Closed generics win over open ones. A factory shows its enclosing method. Keyed descriptors are filtered before `ImplementationType` is touched. `IEnumerable<T>` shows "provided by the container". The open-generic display works, except for findings 4 and 14.
- **`--routes` flow.**
  - Exit code: 0 when clean and 1 with kept errors (`probe2`).
  - The port is not bound and hosted services do not start.
  - `Build(args)` without `--routes` behaves exactly like `Build()` and throws.
  - `RunAsync(port)` refuses an app built with kept errors.
  - Under `--routes`, explicit maps with a bad template are kept and still listed.
- **Tests.** I read the three M6.2 test files. `RoutesFlagPrintsAndReturnsWithoutBindingThePort` really fails if the server starts, because it holds the port. The other tests assert what their names claim, except finding 17.

Not covered: polymorphic (`[JsonDerivedType]`) form bodies, where only the declared base type's members are collected. This is likely acceptable, but it is not documented. The template's generated project was not installed or run.
