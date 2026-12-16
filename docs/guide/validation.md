# Form requests and validation

## Form requests

A `[FromBody]` type that implements `IFormRequest` is validated before the action runs. Declare Laravel's rules in `Rules()` ([Validation](#validation)); a hand-written `Validate()`, shown here, is the escape hatch for checks no rule covers:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public sealed record CreateIssueRequest(string Title, string? Description) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Title)) errors["title"] = ["The title field is required."];
        return errors.Count == 0 ? null : errors;
    }
}

[Post("/issues")]
public Response Store([FromBody] CreateIssueRequest form, IIssueStore store)
    => ... store.Create(form.Title.Trim(), form.Description) ...;
```

Every non-nullable reference-type member (`string Title`) that JSON can set is never `null` in the action. System.Text.Json does not enforce nullable annotations, so a missing or `null` JSON value still arrives as `null`. After `Validate()`, the dispatcher checks every such member and answers 422 with one entry per `null` member, base type first, in declaration order:

```json
{"errors":{"title":["The title field is required."]}}
```

Everything comes in one response: when `Validate()` returns errors, the 422 holds its keys first, in its order, followed by a required entry for each `null` member whose key `Validate()` did not report. For a key it does report, its message wins, so check a member there to give it your own message. `Validate()` runs first and can still see `null` (`string.IsNullOrWhiteSpace` handles it). For example, with a `Validate()` that checks only the priority, `POST {}` answers `{"errors":{"priority":["..."],"title":["The title field is required."]}}`. The key is the JSON property name the body was read with: `[JsonPropertyName]` if present, otherwise your context's naming policy (`title` with camelCase, `display_name` with snake_case), resolved once on the first failure. A member is checked when the action can read it and JSON can set it:

- a public property with a public `set` or `init`, including record positional properties and those of a base type;
- a property with `[JsonInclude]` and a setter of any accessibility;
- a `[JsonInclude]` field that is not `readonly`. A plain public field is not checked: JSON reads fields only with `[JsonInclude]` or the `IncludeFields` option, so add `[JsonInclude]` to a field you want checked;
- a getter-only property or `[JsonInclude] readonly` field matched by a parameter of the constructor JSON uses. That is the `[JsonConstructor]` one at any accessibility; without it, the public parameterless constructor if there is one (then no parameter binds); otherwise the only public constructor.

The declaration closest to the body type that JSON can see (public, or with `[JsonInclude]`) decides: an `override string Name` of a `string?` base property is required, a `new string? Name` that hides a required base property is optional, and a `private new` member or a field without `[JsonInclude]` leaves the base property visible. An override uses its own JSON attributes, including its own name and ignore condition. These are not checked: nullable (`string?`) and value-type members, members in a `#nullable disable` context, `[JsonIgnore]` and `[JsonExtensionData]` members, and other members JSON never sets (their value comes from your own initializers or constructor). Nested objects and collection elements are not checked, and for a polymorphic body (`[JsonDerivedType]`) only the members of the declared parameter type are: validate the rest in `Validate()`.

Do not turn on `RespectNullableAnnotations` in the JSON options; with it, a missing required field becomes a 400 `Invalid JSON request payload.` instead of a 422 that names the field.

The generated dispatcher returns these responses without calling the action:

| Case | Status | Body |
|---|---|---|
| Content type is not JSON | 415 | `{"error":"Expected a JSON content type."}` |
| Empty body, malformed JSON, trailing data, wrong field types or `null` | 400 | `{"error":"Invalid JSON request payload."}` |
| `Validate()` returns errors | 422 | `{"errors":{"title":["The title field is required."]}}` |
| A non-nullable reference-type member is `null` (also added to `Validate()`'s errors when its key is not there) | 422 | `{"errors":{"title":["The title field is required."]}}` |

A `[FromBody]` type that does not implement `IFormRequest` gets the same 415 and 400 handling but no validation and no `null` check: a missing member arrives as `null` whatever its annotation. Implement `IFormRequest` (no member is required) to get the check. Parameters are bound in declaration order, which decides which check wins. Put `[FromBody]` before a route-bound model to return 422 before 404, and before services that are expensive to construct (a DbContext, for example) to reject malformed requests before those services are resolved.

## Validation

Laravel 12's validator, ported: all 109 built-in rules, Laravel's string syntax, the typed `Rule` builder and M14's messages. The [parity table](../parity/validation.md) lists every rule and every difference from Laravel. A form request declares its rules, and the generated dispatcher runs them for JSON bodies, `[FromQuery]` objects and HTML forms:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Validation;

public sealed record CreateIssueRequest(string Title, string? Description, string Priority, List<LineItem>? Lines)
    : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In("low", "normal", "high")],
        ["lines.*.sku"] = "required_with:lines|regex:/^[A-Z]{3}-\\d+$/",
    };

    public IReadOnlyDictionary<string, string>? Messages() => new Dictionary<string, string>
    {
        ["title.required"] = "Give the issue a title.",
    };

    public void PrepareForValidation(ValidationArray data)
    {
        if (data["title"] is string title) data["title"] = title.Trim();
    }
}

public sealed record LineItem(string Sku, int Quantity);
```

- The rules see the bound form by JSON name (camelCase, `[JsonPropertyName]` or `[FromQuery(Name)]`). A `null` member is a missing key. Generated code builds the data, without reflection. `confirmed` reads `{key}_confirmation`, so name that member `[JsonPropertyName("password_confirmation")]`.
- The form itself is not filtered: a member excluded by `exclude_*`, or with no rule, still holds what the client sent. Read data that must be validated from `request.Validated()`, as Laravel apps read `$request->validated()`.
- `Attributes()`, `StopOnFirstFailure` and `WithValidator(v)` (Laravel's `after` hooks) are optional. A `Validate()` still runs after the rules, and its errors are appended to theirs.
- `request.Validated()` returns `validated()`.
- A precognitive request (`Precognition: true`) never runs the action, on API, web and Inertia routes alike, as Laravel's precognition dispatchers do: it is answered with `204` (`Precognition-Success: true`) or `422`. With `Precognition-Validate-Only`, only the listed fields are validated.
- `Validator.Make(data, rules, messages, attributes, translator, services)` validates anything else: `ValidationArray.FromJson(element)`, `FormValidationData.FromForm(form)` (PHP-style nesting, uploads as `ValidationFile`), or a `ValidationArray` you build. Call `Passes()`/`Fails()`, then read `Errors` and `Validated()`, or call `Validate()` to throw a `ValidationException`.
- Custom rules extend `ValidationRule`, or are registered by name with `Validator.Extend`.
- `unique` and `exists` need a presence verifier. `services.AddLaraNetPresenceVerifier<AppDbContext>()` (LaraNet.Data) runs them on the context's database with parameterized SQL. Tables and columns are entity or table names and property or column names. `Rule.Unique("users", "email").Ignore(id)` and the `Where*` clauses work as in Laravel.

The generator checks the literal rules in `Rules()`, and the form's members, at build time:

| Code | Severity | Finding |
|---|---|---|
| LN200 | Warning | Unknown rule, with the nearest name: a different case, or at most two edits (a rule may be added at run time with `Validator.Extend`) |
| LN201 | Error | Too few parameters (`between:1`) |
| LN202 | Error | Invalid parameter: a PCRE pattern .NET cannot run, or a non-number for a size rule |
| LN203 | Warning | A key segment names no member of the form |
| LN204 | Error | A key goes through a scalar member (`title.*`) |
| LN205 | Error | The rule cannot apply to the member's type (`image` on a `string`, `email` on an `int`) |
| LN206 | Warning | A field parameter (`same:x`, `required_with:x`) names no member |
| LN207 | Error | The form is generic or not accessible to generated code |
| LN208 | Warning | Too many parameters |
| LN209 | Error | A member named like an `IFormRequest` member (`Rules()`, `Messages()`, `Attributes()`, ...) that does not implement it, so validation never calls it: a wrong signature, or a derived type whose base already implements the interface |
| LN210 | Warning | `confirmed` on a key whose `{key}_confirmation` field names no member |

## Query strings

Take the query string as a typed object instead of a `Request`. Mark a class or record parameter `[FromQuery]`; the generator emits the code that reads and parses each member:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public enum IssueSort { Newest, Oldest }

public sealed record IssueListQuery(
    string? Status,
    [FromQuery(InvalidMessage = "The limit must be an integer between 1 and 100.")] int? Limit,
    IssueSort Sort = IssueSort.Newest,
    [FromQuery(Name = "created_after")] DateOnly? CreatedAfter = null) : IFormRequest
{
    public int ListLimit => Limit ?? 20;   // get-only: computed, not bound

    public Dictionary<string, string[]>? Validate()
        => Limit is < 1 or > 100 ? new() { ["limit"] = ["The limit must be an integer between 1 and 100."] } : null;
}

[Get("/issues")]
public Response Index([FromQuery] IssueListQuery query, IIssueStore store)
    => Response.Json(new IssueList(store.List(query.Status, query.ListLimit)), AppJsonContext.Default.IssueList);
```

**Members.** The type needs exactly one public constructor; internal and private ones are ignored. Its parameters are bound, and so are public properties with a public `set` or `init` accessor that no constructor parameter covers. A positional record and a class with settable properties both work. Get-only properties are not bound. A `required` property is set in the object initializer, like an `init` one.

**Keys.** A member reads the camelCase form of its name (`CreatedAfter` reads `createdAfter`), the same rule as the JSON naming policy. `[FromQuery(Name = "created_after")]` on the member, or on the positional record parameter, changes the key. Keys match case-insensitively. Keys that match no member are ignored.

**Types.** Values are parsed with the invariant culture, so a server culture with a decimal comma changes nothing:

| Member type | Accepts | Default 422 message |
|---|---|---|
| `string` | any value, including the empty string. Only a repeated key fails | `The {key} field may only be given once.` (repeated key) |
| `bool` | `true`, `false`, any case | `The {key} field must be true or false.` |
| `int`, `long` | digits with an optional leading `-`: no `+`, spaces, NUL characters, decimals or thousands separators | `The {key} field must be a whole number.` |
| `decimal` | digits, an optional leading `-` and a decimal point. No `+` or exponent | `The {key} field must be a number.` |
| `double` | digits, an optional leading `-`, a decimal point and an exponent (`1.5e3`, `1e-3`). No leading `+`, `NaN` or infinities | `The {key} field must be a number.` |
| `Guid` | any format `Guid.TryParse` accepts | `The {key} field must be a GUID.` |
| `DateOnly` | `yyyy-MM-dd` | `The {key} field must be a date (yyyy-MM-dd).` |
| `DateTimeOffset` | `yyyy-MM-ddTHH:mm[:ss[.fffffff]]` (one to seven fraction digits) followed by `Z`, an offset written `+hh:mm` or `-hh:mm`, or nothing, which is UTC. `+0100` and a bare trailing `.` are rejected. Send `+` as `%2B`: a raw `+` decodes to a space | `The {key} field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).` |
| an enum | a member name, any case. Numbers and comma lists are rejected. Of names that differ only in case, the first declared wins | `The {key} field must be one of: newest, oldest.` |

The nullable form of each (`int?`, `IssueSort?`) is supported too. Any other member type is a build error (LN016).

**Missing, empty and repeated keys.**

- Leave the key out to use the default. Only an absent key keeps the member's default: `null` for a nullable member, `default` for a non-nullable one, the constructor parameter's default value when it has one (`IssueSort Sort = IssueSort.Newest`), and the property's initializer for a `{ get; set; }` property. A settable property is assigned only when its key is present. An `init` property is always assigned, so its initializer is lost (warning LN019).
- An empty value (`?limit=`) is a value, not a missing key. A string member receives `""`, and `Validate()` decides whether that is allowed. Every other kind fails to parse it and answers 422 with the member's message.
- A repeated key (`?limit=5&limit=6`) is a 422: `The {key} field may only be given once.` Use `request.QueryValues` in an action that takes a `Request` if you need every value.
- A non-nullable `string` member of a type that implements `IFormRequest` is never `null` in the action: when its key is missing, the dispatcher answers 422 `{"errors":{"term":["The term field is required."]}}`, keyed by the query key, as it does for [form request](#form-requests) bodies, in the same response as any other errors. The dispatcher checks readable public properties after construction and validation. A constructor or validator can supply a default. A validator that clears a required property still gets a 422. For a constructor argument with no matching readable property the dispatcher can only check the argument itself. A query type that does not implement `IFormRequest` has no such check, so its non-nullable string receives `null` for a missing key: declare it `string?`, or implement `IFormRequest`.

**Errors.** A value that does not parse, or a repeated key, is a 422 in the shape of `Response.ValidationFailed`, keyed by the query key: `{"errors":{"limit":["The limit field must be a whole number."]}}`. Every member is read first, so one response lists every bad value. `[FromQuery(InvalidMessage = "...")]` on a member replaces both of its messages, the invalid-value one and the repeated-key one, for every member type including `string`. Use it to keep an existing contract, as above, where `limit=abc` and `limit=0` give the same message.

**Validation.** When the type implements `IFormRequest`, `Validate()` runs after binding, **even if binding failed**. A member that did not parse keeps its default, exactly as if its key were missing, which `Validate()` must handle anyway: like a body's `Validate()`, it can see `null` in a non-nullable `string` member (`string.IsNullOrEmpty` handles it) and `default` in a value-type one, so do not dereference a member before testing it. The response holds the keys `Validate()` returned, in its order, followed by the binding errors, then the required entries for missing members whose key is not already there; a binding error replaces `Validate()`'s message for the same key. So `?status=bogus&limit=abc` reports both fields, and the action is never called with an invalid query.

**Order.** The query object is bound where its parameter is declared, like `[FromBody]` and route models:

1. `[CurrentUser]` (401) always comes first, whatever its position, so an anonymous request is rejected before the query is read.
2. Then each parameter in declaration order: the body (415, 400, 422), the query (422) and route models (404). Put `[FromQuery]` before a route model to return the query's 422 without loading the model; put it after `[FromBody]` to let the body's errors win.
3. Then each `[Can]` policy, then the action.

Binding uses no reflection. The generated code reads each key once, parses with spans, and allocates only the query object (and the error dictionary when a value is bad). Look under `obj/Generated` to see it.
