# M21 routing, controllers, resources and responses

The reference is Laravel 12.77.0 under PHP 8.4.28. [Regenerate the recording](../../conformance/m21-laravel/run-laravel.sh) with Composer and PHP, or run the .NET tests directly against [the recorded JSON](../../conformance/m21-laravel/recorded/laravel.json). The [guide](../guide/resources.md) gives working patterns. See also the [decision record](../decisions/2026-12-17-m21-routing.md).

**Recorded** means the test compares the listed observable values with PHP. **Typed** means an equivalent is tested through a C# contract with the differences below. **Extension** describes LaraNet checks. **Deferred** and **omitted** make no parity claim. Test names refer to [RoutingConformanceM21Tests](../../tests/LaraNet.Tests/Routing/RoutingConformanceM21Tests.cs), [RoutingM21Tests](../../tests/LaraNet.Tests/Routing/RoutingM21Tests.cs) and [RoutingRegressionM21Tests](../../tests/LaraNet.Tests/Routing/RoutingRegressionM21Tests.cs). P numbers identify test method prefixes.

## Router, RouteCollection, RouteRegistrar and Route

| Laravel API | LaraNet and scope | Status | Test |
|---|---|---|---|
| get, post, put, patch, delete, options | Same verbs, Map also accepts explicit HEAD and other methods | Recorded | HttpCases |
| HEAD on GET | Execute GET, keep headers, suppress standard body and streaming output | Recorded | HttpCases, Routing.AotProof |
| methodNotAllowed, automatic OPTIONS | 405 with spaced Allow and JSON message, 200 with compact Allow, explicit OPTIONS wins. Web requests can render an HTML error page | Recorded | HttpCases, WrongMethodNegotiatesHtmlOrJson, P02 |
| match, any | Match maps specified verbs, Any maps Laravel's seven verbs | Typed | P18 |
| optional parameters, defaults | Trailing segments, nullable or defaulted scalar action arguments, Defaults for RouteParam | Recorded | HttpCases, GeneratedActions |
| where, whereNumber, whereAlpha, whereAlphaNumeric | .NET regex; lookaround and backreference patterns are bounded by a 1 ms timeout that counts as a miss, like PCRE's backtrack limit. Includes terminal multi-segment captures, ASCII built-ins | Recorded | HttpCases, P09, P09b, R2 |
| whereUuid, whereUlid, whereIn | Canonical UUID, Crockford ULID, ordinal literal membership | Recorded | HttpCases |
| pattern, patterns | Register before mapping affected routes | Typed | HttpCases, GroupAliasesPatternsRedirectAndCurrentRoute |
| fallback | GET/HEAD catch-all after ordinary routes and unmatched handlers such as static files and Vite | Recorded | HttpCases, GroupsAndViews, P01, FallbackIsListedValidatedAndCapturesThePath |
| redirect, permanentRedirect | Compare status and Location. Responses omit Symfony's HTML refresh page | Recorded | HttpCases, GroupAliasesPatternsRedirectAndCurrentRoute |
| view | Typed render callback with status and headers | Typed | GroupsAndViews |
| prefix, name, as, group, current, currentRouteName | Prefix, Name on group builder, NameGroup, As, Request.CurrentRoute and CurrentRouteName | Typed | GroupsAndViews, GroupAliasesPatternsRedirectAndCurrentRoute |
| middleware, withoutMiddleware | Typed factories, exclude group and controller middleware | Typed | P16, P17 |
| can | Can on a mapped route or group builder. Uses M17 typed policies | Typed | Policies, P10b, ScopeAndPolicyGroupsCheckTheResolvedChild |
| domain, controller string lookup, dynamic macros | No domain matcher or runtime controller lookup | Omitted | Outside M21 |

## ImplicitRouteBinding, SubstituteBindings and controllers

| Laravel API | LaraNet and scope | Status | Test |
|---|---|---|---|
| bind, model, implicit binding | DI-registered IRouteModelBinder with typed key, generated dispatch | Typed | GeneratedActions, DeveloperExperienceM61Tests |
| custom keys | IKeyedRouteModelBinder receives the field name and string key. Reject unknown constraints without a generated model | Typed | GeneratedActions, WrongSuffixIsRejectedAtRegistrationAndGeneration, StartupRequiresScopedAndKeyedServices |
| scopeBindings, withoutScopedBindings, scoped | IScopedRouteModelBinder receives the preceding bound parent, key and field. Explicit endpoints can override automatic custom-key scoping. Scoped resources always require their parent | Typed | GeneratedActions, P10, P15, P19, ScopedMemberRequiresParentBeforeChild |
| withTrashed | ITrashedRouteModelBinder hook for ordinary and keyed binders. EF soft-delete filters arrive in M23 | Typed | GeneratedActions |
| missing | Request callback on route or resource returning a Response | Typed | GeneratedActions |
| implicit enum binding | C# member names ignoring case or canonical defined integers. No PHP string backing | Typed | GeneratedActions, P08 |
| resource, apiResource | Resource and ApiResource controller attributes. Index, create, store, show, edit, update and destroy, omitting create and edit in API mode | Recorded | GeneratedTables |
| resources, apiResources | Resources and ApiResources take multiple paths per controller. Shared action parameters default to the first path’s member name | Typed | PluralResources, P20 |
| only, except, names, parameters | Attribute arrays. Overrides use key=value entries | Recorded | GeneratedTables |
| nested, shallow | Dotted path and Shallow. English singularization with explicit Parameters overrides | Recorded | GeneratedTables, ResourceNamesMatchEnglishInflector |
| singleton, apiSingleton, creatable, destroyable | Singleton and ApiSingleton attributes | Recorded | GeneratedTables |
| __invoke | Invoke attribute on a controller declaring Invoke or InvokeAsync | Typed | GeneratedActions |
| HasMiddleware, only, except | Compile Middleware attributes and filter by action | Typed | GeneratedActions, PluralResources |
| missing action, route clash | LN320 and LN321 on generated routes. ExplicitRoutes opts out of automatic registration | Extension | Diagnostics, P05, P06, P07c |
| invalid Missing, duplicate imperative routes | LN322 for invalid resource callback. A second registration of the same method and URI replaces the first, whatever the constraints, as Laravel's route collection does | Extension | P07b, P03, R1 |
| resourceVerbs, global inflection, controller scaffolding | Fixed English verbs and English inflection. No command generator | Omitted | Artisan follows in M22 |

GeneratedTables compares the generated mapping statements with each ordered PHP table, including URI, name, action and verbs. PUT and PATCH become separate endpoints and HEAD is implicit on GET. HttpCases independently exercises HEAD. Build diagnostics cannot see arbitrary imperative registration code.

## JsonResource and ResourceCollection

| Laravel API | LaraNet and scope | Status | Test |
|---|---|---|---|
| toArray, resolve, toResponse | Shaped in ToResponse, written straight to Utf8JsonWriter with no reflection. Resolve gives a JsonNode copy. Tests compare bytes | Recorded | Resources, JsonResourceM21Tests, Routing.AotProof |
| collection | ResourceCollection resolves items without their outer wrapper or metadata | Recorded | Resources |
| when, mergeWhen, MissingValue, MergeValue | Lazy insertion at any depth through ResourceObject and ResourceArray. Contiguous arrays only: PHP arrays that mix integer and string keys are outside the contract, because JSON cannot represent them faithfully | Recorded | Resources |
| whenNotNull | Omit null fields | Recorded | Resources |
| whenLoaded, whenCounted | Supply an explicit loaded flag or nullable count, including zero | Typed | ConditionalFields |
| additional, with | Additional and With merge top-level metadata | Recorded | Resources |
| wrap, withoutWrapping | Per-instance wrapping, default data restored for metadata | Recorded | Resources |
| withResponse | Override WithResponse and return the customized response | Typed | ConditionalFields |
| paginationInformation, links, meta | Override With on a collection when M23 supplies pagination | Deferred | M23 |
| preserveKeys, whenPivotLoaded, whenAggregated, whenHas, whenAppended, attributes | No Eloquent introspection or keyed collection builder | Omitted | Use explicit fields |

## ResponseFactory and Symfony streaming responses

| Laravel API | LaraNet and scope | Status | Test |
|---|---|---|---|
| make, view, redirectTo | Text, Html, typed View, Redirect | Typed | GroupsAndViews, HttpCases, GroupAliasesPatternsRedirectAndCurrentRoute |
| download, file | Download with attachment or inline disposition, M20 single ranges and filename encoding | Typed | Downloads, P13, InlineDownloadInfersMimeAndUsesSharedValidator, OldStorageAssemblyForwardsPublicTypes |
| stream, streamDownload | Async stream callback with cancellation. No inferred length or ranges for generated streams | Typed | Downloads, Routing.AotProof |
| eventStream, StreamedEvent | Event name, string data, headers, default/custom/absent terminator. Single-line framing recorded. Unlike Laravel, each CR, LF or CRLF starts a new data line | Recorded | EventStream, P11, P12, EventStreamPrefixesOnlyHttpLineBreaks |
| noContent | NoContent, default 204 | Typed | Downloads |
| json | Explicit JsonNode overload with Default, PrettyPrint, UnescapedSlashes, UnescapedUnicode, ForceObject, PreserveZeroFraction, HexTag, HexAmp, HexApos and HexQuot | Recorded | Options |
| jsonp, streamJson, macros, unsupported PHP encoding flags | No dedicated wrappers. Stream accepts a custom writer | Omitted | Outside M21 |

The JSON option comparison checks bytes for the eight recorded documents. Numeric formatting outside the corpus follows System.Text.Json. The existing DTO overloads keep their own serialization options. The tests compare resource documents byte for byte after normalizing the recording through System.Text.Json, and an equivalence test compares the writer with the original tree path. A resource is shaped in memory when the controller returns it and written directly to the response, as downloads and streams are.
