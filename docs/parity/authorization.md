# M24 · Authorization: gates and policies, parity with Laravel 12

This table maps Laravel 12's authorization (`Illuminate\Auth\Access`: `Gate`, `Response`, `AuthorizationException`,
`HandlesAuthorization`; the `can` middleware; `@can`; a form request's `authorize()`) to LaraNet. M4 added resource
policies and `[Can]`, M10 `@can`, M17 the guards; M24 adds gates and makes all of them share one path. The reference is
`laravel/framework` v12.77.0 ([`conformance/m24-laravel`](../../conformance/m24-laravel)) and the
[authorization documentation](https://laravel.com/docs/12.x/authorization). The decision record is
[2026-12-18-m24-http-gates-crypt-errors.md](../decisions/2026-12-18-m24-http-gates-crypt-errors.md); the guide is
[Authentication and authorization](../guide/authentication.md#gates).

Status words: **Same**, **Different**, **Extension** and **Left out**, as in the [storage table](storage.md). Test names
are `Class.Method` in `tests/LaraNet.Tests/Authorization/`.

## One path

Every check runs the same steps, in Laravel's order:

1. the `Before` hooks, in order; the first non-null answer is final;
2. otherwise, when the first argument has a registered `IResourcePolicy<TUser, TResource>`, that policy (its `Before`
   first, if it implements `IPolicyBefore<TUser>`); otherwise the gate ability `Define`d under the name; otherwise null;
3. the `After` hooks, in order; one can only fill in a null result (`$result ??= $afterResult`);
4. a null or plain `false` result is a denial (`DefaultDenialResponse`, else `This action is unauthorized.`), a true
   result an allow.

`[Can]` on an action, the `Can` route middleware, `@can` in a view, `request.Gate()` and a form request's `Authorize`
all go through it, so a `Before` hook (an administrator bypass) applies to policies too, as in Laravel. When no gate is
registered (`AddGate` not called), `[Can]` and `@can` call the policy directly, as before M24. An application's own
`IViewAuthorizer` answers `@can` alone, with or without a gate, as it did in M4.

## Gates (`Gate`)

The shared case table is 41 cases in `conformance/m24-laravel/laravel.php`, each set up the same way in
`GateConformanceM24Tests` and compared on the answer (`allowed`, `message`, `code`, `status`) and on the JSON that
`authorize()`'s exception renders to: `GateConformanceM24Tests.Gates_and_policies_give_laravels_answers` (named "the
case table" below).

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Gate::define('ability', fn (User $user, ...) => ...)` | `services.AddGate<User>(gate => gate.Define("ability", user => ...))`, with zero, one or two typed arguments | Same | A callback returns `bool`, `PolicyResult` or null (`PolicyResult?`). The case table; `GateM24Tests.Facade_methods` |
| `Gate::define('ability', [Policy::class, 'method'])`, `'Class@method'`, `Gate::resource` | — | Left out | Callables by name need reflection; write `gate.Define<Post>("ability", (user, post) => policy.Method(user, post))` |
| `Gate::has` | `request.Gate().Has(abilities)` | Same | `GateM24Tests.Facade_methods` |
| `Gate::allows`, `denies`, `check` (every ability), `any`, `none` | `request.Gate().Allows`, `Denies`, `Check`, `Any`, `None` | Same | `GateConformanceM24Tests.Any_none_and_check_match_laravel`, `GateM24Tests.Facade_methods` |
| `Gate::authorize` throws `AuthorizationException` | `Authorize` throws `AuthorizationException` | Same | The case table |
| `Gate::inspect` returns a `Response` | `Inspect` returns a `PolicyResult` | Same | The case table |
| `Gate::raw` | — | Left out | `Inspect` keeps the answer |
| `Gate::forUser($user)` | `request.Gate().ForUser(user)`, or `services.GateFor(user)` outside a request | Same | `GateM24Tests.Facade_methods` |
| `Gate::before`, `Gate::after` | `gate.Before(...)`, `gate.After(...)` | Same | A non-null `Before` wins and a null one falls through; `After` fills in only a null result. The case table; `GateM24Tests.Before_returning_null_falls_through` |
| Guests: a callback is called with `null` only when its user parameter is nullable (`?User`) | `DefineAllowingGuests`, `BeforeAllowingGuests`, `AfterAllowingGuests` take `Func<TUser?, ...>`; the others are never called for a guest | Different | C# cannot see `?User` without reflection, so it is a separate method. A guest otherwise gets a denial. The case table; `GateM24Tests.Guests_reach_only_abilities_that_allow_them` |
| `Gate::allowIf`, `Gate::denyIf` | `request.Gate().AllowIf`, `DenyIf` | Same | `GateM24Tests.Facade_methods` |
| `Gate::defaultDenialResponse` | `gate.DefaultDenialResponse(...)`: replaces a plain `false` or no answer, never a `PolicyResult` denial | Same | The case table (`default_denial_*`) |
| `Gate::policy`, policy discovery by name, `#[UsePolicy]` | `services.AddPolicy<TUser, TResource, TPolicy>()` (M4) | Different | No discovery by name. The case table (`policy_*`) |
| Policy `before($user, $ability)` | `IPolicyBefore<TUser>.Before(user, ability)` | Same | The case table (`policy_before`) |
| Policy methods without a model (`create`): `Gate::allows('create', Post::class)` | `request.Gate().AllowsFor<Post>("create")`, answered by the policy's `Authorize(user, ability)` overload (default: no answer, so a denial) | Same | The case table (`policy_without_model_*`) |
| `GateEvaluated` event | `GateEvaluated` through `IEventDispatcher` when listened to | Same | `GateM24Tests.Gate_evaluated_is_dispatched` |
| An exception in a gate | Propagates (a 500); never an allow. An `AuthorizationException` thrown in a callback is a denial with its response, as Laravel's `inspect` | Same | `GateM24Tests.Exceptions_in_a_gate_never_allow`; the case table (`callback_throws_authorization`) |
| An undefined ability | Denied | Same | The case table (`undefined`); `GateM24Tests.Undefined_abilities_deny` |
| Wrong argument types | `ArgumentException` (a bug, not a denial) | Different | Laravel raises a `TypeError`. `GateM24Tests.Wrong_arguments_are_errors_not_denials` |
| A check's cost | A dictionary lookup and delegate calls: at most 8 bytes per check after warm-up | Extension | `GateM24Tests.A_gate_check_allocates_little` |

## Responses (`Response`, `AuthorizationException`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Response::allow($message, $code)`, `deny($message, $code)` | `PolicyResult.Allow(message, code)`, `PolicyResult.Denied(message, code)`; M4's `PolicyResult.Deny(reason)` stays | Different | M4's `Deny()` keeps its default reason `Forbidden`; `Denied()` has Laravel's null message, rendered as `This action is unauthorized.` The case table |
| `denyWithStatus($status, $message, $code)`, `denyAsNotFound`, `withStatus`, `asNotFound` | Same names on `PolicyResult` | Same | The case table (`deny_*`) |
| Comparing two responses | `PolicyResult` equality: the outcome, status code, message and code; `HasStatus` is left out, so M4's `PolicyResult.Deny("x", 404) == new PolicyResult(false, 404, "x")` holds | Extension | `ReviewFixesM24Tests.Policy_result_equality_ignores_has_status` |
| `allowed`, `denied`, `message`, `code`, `status`, `authorize` | `IsAllowed`, `IsDenied`, `Message`, `Code`, `Status`, `Authorize()` | Same | The case table |
| `toArray` | — | Left out | Read the members |
| `new AuthorizationException($message, $code)`, `withStatus`, `asNotFound`, `response()`, `hasStatus()`, `status()` | `new AuthorizationException(message, code)`, `WithStatus`, `AsNotFound`, `Response`/`HasResponse`, `HasStatus`, `Status` | Same | Without a response, a status renders with the status text, as Laravel's `prepareException`. `ErrorConformanceM24Tests.Json_without_debug_matches_laravel` (`authorization_*`) |
| `AuthorizationException` rendered: 403 with the message (default `This action is unauthorized.`); with a status, that status and the response's message or the status text | The same through M24's exception handler: `{"message": ...}` for JSON, the status page for HTML | Same | The case table; `GateHttpM24Tests.Authorization_exceptions_render_as_laravel_does` |

## Where checks run

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `can:ability` middleware without a model | `.Can(ability)` on a route or group, `Requires.Can(ability)` | Same answers | `GateHttpM24Tests.Can_middleware_checks_an_ability_without_a_model`, `GateHttpM24Tests.Can_middleware_uses_the_denial_status` |
| `can:ability,model` middleware | `.Can<TUser, TResource>(ability, parameter)` and `[Can<TUser>]` (M4), through the gate when one is registered | Same answers | Through `RouteAuthorization.Authorize`, which the generated dispatcher, `IAuthorizer` and broadcast channels call: `GateHttpM24Tests.Gate_hooks_apply_to_policies_on_the_shared_path`, `GateHttpM24Tests.Without_a_gate_policies_answer_alone`, `DeveloperExperienceM61Tests.CurrentUserIsCheckedFirstAndThePolicyLast` (the generated call), and a gate `Before` hook through a generated `[Can]` route end to end: `ReviewFixesM24Tests.A_gate_before_hook_reaches_a_generated_can_route` |
| The middleware's denial body: Laravel's handler JSON `{"message": ...}` | M4's `IAuthorizationResponses` denial, `{"error": "..."}` by default, with the answer's status and message | Different | Kept from M4 so existing clients see no change; register an `IAuthorizationResponses` for another shape. A thrown `AuthorizationException` renders Laravel's shape |
| `$this->authorize()` in a controller | `request.Gate().Authorize(...)` | Same | `GateHttpM24Tests.Authorization_exceptions_render_as_laravel_does` |
| `@can('ability')`, `@can('ability', $model)`, `@cannot` | Same, through the gate when one is registered (the same path as `[Can]`); an application's own `IViewAuthorizer` replaces the gate for `@can` | Same | `GateHttpM24Tests.View_can_asks_the_gate`, `GateHttpM24Tests.View_can_without_a_gate_says_how_to_register_one`, `ReviewFixesM24Tests.View_can_goes_through_the_gate_when_the_built_in_authorizer_is_registered`, `ReviewFixesM24Tests.A_custom_view_authorizer_replaces_the_gate` |
| `@canany` | — | Left out | As in M10: write `@if` with several checks |
| Form request `authorize()`, failing as `AuthorizationException` before validation | `IFormRequest.Authorize(Request)` returning `PolicyResult` (default: allow), checked after `PrepareForValidation` and before the rules run, as `validateResolved()` orders them, on every validation path | Different | One order differs: `Rules()` is called before `Authorize`, because the compiled plan is chosen from the rules. The request-less helpers (`FormRequest.Validate<T>`, `QueryBinding.Validate`, `ValidateAndMerge`, `CollectErrors`) cannot authorize and are `[Obsolete]`. `GateHttpM24Tests.Form_request_authorize_runs_before_validation`, `ReviewFixesM24Tests.Authorize_runs_after_prepare_for_validation_on_the_rules_path`, `ReviewFixesM24Tests.Authorize_runs_on_the_hand_written_path_too`, `ReviewFixesM24Tests.The_request_less_helpers_are_obsolete` |
| `Rule::can` | — | Left out | As in M15 |
