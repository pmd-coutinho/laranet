# M19 adoption rewrites: original assertions mapped to their rewrites

**2026-12-15.** The answer to review finding 8. All 35 rewrites in `tests/LaraNet.Tests/Testing/Adoption/` are mapped
here to their originals, assertion by assertion. The originals stay in the suite, unchanged.

**How to read it.** Each test has one row per original assertion, in order, and the rewrite's assertion beside it.
- **=** the rewrite asserts the same thing.
- **>** it asserts more: an exact value where the original checked a substring, or a check the original did not make.
- **restored** marks what the review found lost or weakened (finding 8), or what this re-check found. It is asserted
  again now.
- **differs** marks a deliberate difference, with the reason.

**Two changes apply to every rewrite:**
1. **Form posts.** They carry the `_token` that the last page rendered, as the original's `Browser.PostFormAsync` did
   (`RenderedTokenForms`). The test client's automatic `X-CSRF-TOKEN` is not used. So each post again proves that the
   page renders the session's current token. A stale or missing token answers 419.
2. **Inertia form posts.** They send the XSRF-TOKEN cookie back as `X-XSRF-TOKEN`, after a first GET, as the
   originals (and Axios) did.

**Requests that differ in their host only.** The originals ran on `127.0.0.1:{port}`. The rewrites run in process on
`localhost`, so absolute URLs say `http://localhost/...`. `InProcessParityM19Tests` shows that the two transports
answer the same bytes. `KestrelRulesM19Tests` shows that they refuse the same things.

**Re-check result:**
- 38 table rows are marked **restored**. They cover the review's five findings and these further losses, found by
  this re-check:
  - the status checks of the original's `VisitAsync` (200, `X-Inertia`, JSON) on 11 Inertia tests;
  - the 200 of a first visit;
  - following the actual `Location`;
  - six 302s that `AssertRedirect` or `FollowingRedirects` let through;
  - three exact error messages;
  - a single `X-Auth` header;
  - API clients without cookies;
  - tokens read from the page instead of the session store.
- Form posts carry the page's token again in 12 tests: numbers 23–35, except 33.
- Deliberate differences: 4, each listed below with its reason:
  - the `/context` check (number 17);
  - the chunked upload (number 30);
  - the warm-up visit before a partial reload (number 7);
  - the race gate (number 22).

## InertiaAdoptionM19Tests (14) ← InertiaProtocolM11Tests

`Visited(...)` is the original's `VisitAsync`. It checks 200, a single `X-Inertia: true` and the `application/json`
media type on each Inertia visit. Where the rewrite had dropped it, it is **restored**.

### 1. FirstVisit_RendersTheRootViewWithThePageInAScriptElement
| Original | Rewrite | |
|---|---|---|
| status 200 | `AssertOk` | = |
| Content-Type `text/html; charset=utf-8` | `AssertHeader("Content-Type", ...)` | = |
| `Vary` contains `X-Inertia` | `AssertHeader("Vary", "X-Inertia")` (exact) | > |
| no `X-Inertia` header | `AssertHeaderMissing("X-Inertia")` | = |
| body contains `<div id="app"></div>` | `AssertSee(..., escape: false)` | = |
| no `</script><script>alert` | `AssertDontSee` | = |
| contains `<\/script>` and `a\/b` | `AssertSee([...])` | = |
| page parsed **from the HTML** | `PageFromHtml(response.Content)`, deep-equal to the asserted page | restored |
| page keys `component, props, url, version, sharedProps` | `Keys(PageFromHtml(...))` | restored (read from the HTML again) |
| component, url, version | `Component`, `Url`, `Version` | = |
| props keys `errors, appName, title, path` | `Keys(page["props"])` | = |
| title value | `Where("title", ...)` | = |
| errors empty | `Has("errors", 0)` | = |

### 2. FirstVisit_PassesViewDataToTheRootView
| Original | Rewrite | |
|---|---|---|
| body contains `<title>From view data</title>` | `AssertSee` | = |
| the page **in the HTML** does not contain it | `PageFromHtml(...)` | restored |

### 3. InertiaVisit_AnswersJsonWithXInertiaAndVary
| Original | Rewrite | |
|---|---|---|
| 200 | `AssertOk` | = |
| single `X-Inertia: true` | `AssertHeader` | = |
| `Vary` contains `X-Inertia` | `AssertHeader` (exact) | > |
| component `Basic` | `Component("Basic")` | = |
| sharedProps `["errors","appName"]` | `AssertJsonPath("sharedProps", [...])` | = |

### 4. Url_KeepsTheTrailingSlashAndNormalizesTheQuery
| Original | Rewrite | |
|---|---|---|
| `VisitAsync`: 200, X-Inertia, JSON (twice) | `Visited` | restored |
| url `/m11/basic/` | `Url(...)` | = |
| url `/m11/basic?a=1&b=hello%20world` | `Url(...)` | = |

### 5. StaleVersion_OnGet_Answers409WithTheLocation_AndKeepsTheFlash
| Original | Rewrite | |
|---|---|---|
| GET, then POST `/m11/flash` with `X-XSRF-TOKEN` → 302 | same requests, `AssertFound` | = (the request was restored) |
| stale GET → 409 | `AssertStatus(409)` | = |
| single `X-Inertia-Location` = base + `/m11/basic` | `AssertHeader` + `Assert.Single` | = (differs in host only) |
| no `X-Inertia` | `AssertHeaderMissing` | = |
| full reload: flash in the **HTML page** | `PageFromHtml(reload.Content)["flash"]["status"]` | restored |
| next visit (`VisitAsync`): flash null | `Visited` + `InertiaPage()["flash"]` null | restored (the visit's status checks) |

### 6. StaleVersion_OnPost_IsNotAConflict
| Original | Rewrite | |
|---|---|---|
| GET first, POST with an old version and `X-XSRF-TOKEN` → 302 | same requests, `AssertFound` | = (the request was restored) |

### 7. PartialData_SendsOnlyTheNamedPropsAndTheAlwaysProps_AndSkipsTheOthersClosures
| Original | Rewrite | |
|---|---|---|
| `VisitAsync` with partial headers: 200, X-Inertia, JSON | `Visited(ReloadOnlyAsync(...))` | restored |
| props keys `errors, a, nested, always` | `Keys(...)` | = |
| nested keys `y` | `Keys(...)` | = |
| the lazy counter is unchanged | `Volatile.Read` | = |

**differs:** the rewrite makes a first visit before the partial reload, as a client does. The original sent the
partial headers cold. The counter is read after that first visit, so it still measures the reload alone.

### 8. PartialExcept_DropsTheNamedProps
| Original | Rewrite | |
|---|---|---|
| `VisitAsync`: 200, X-Inertia, JSON | `Visited` | restored |
| props keys `errors, b, nested, always, optional` | `Keys(...)` | = |

### 9. PartialForAnotherComponent_IsAFullVisit
| Original | Rewrite | |
|---|---|---|
| `VisitAsync`: 200, X-Inertia, JSON | `VisitAsync` helper | restored |
| props keys `errors, appName, a, b, nested, always` | `Keys(...)` | = |

### 10. OptionalProps_AreOnlySentWhenAsked
| Original | Rewrite | |
|---|---|---|
| first visit (`VisitAsync`) | `VisitAsync` helper | restored |
| `optional` not in props | `Missing("optional")` | = |
| reload (`VisitAsync`) | `Visited(ReloadOnlyAsync("optional"))` | restored |
| `optional` = `O` | `Where("optional", "O")` | = |

### 11. DeferredProps_AreListedByGroup_ThenResolvedByAPartialReload
| Original | Rewrite | |
|---|---|---|
| `VisitAsync` | `VisitAsync` helper | restored |
| props keys exactly `errors, appName, plain` | `Keys(first.InertiaProps())` | restored (review: an eager deferred prop passed) |
| deferredProps groups `default, sidebar` | `Keys(...)` | = |
| `default` = `["d1","d3"]` | `Strings(...)` | restored |
| `sidebar` = `["d2"]` | `Strings(...)` | restored |
| reload with `X-Inertia-Partial-Data: d1,d3` | `LoadDeferredPropsAsync("default")` + the sent header asserted `d1,d3` | = |
| reload (`VisitAsync`) | `Visited` | restored |
| `d1` = `one` | `Where("d1", "one")` | = |
| no deferredProps | `AssertJsonMissingPath("deferredProps")` | = |
| `d3` not in props | `Missing("d3")` | = |
| rescuedProps `["d3"]` | `AssertJsonPath("rescuedProps", ...)` | = |

### 12. FailedValidation_RedirectsBackWith303_AndSharesTheFirstErrorPerField
| Original | Rewrite | |
|---|---|---|
| GET, then PUT with Referer and `X-XSRF-TOKEN` | same requests | = (the request was restored) |
| 303 | `AssertStatus(303)` | = |
| Location ends with `/m11/status` | `Assert.EndsWith` | = |
| the action did not run | call counter | = |
| `VisitAsync` | `VisitAsync` helper | restored |
| errors.name, errors.age values | `Where("errors.name", ...)`, `Where("errors.age", ...)` | = |
| next visit: errors empty | `Has("errors", 0)` (+ `Visited`) | = |

### 13. ErrorBag_NestsTheErrorsUnderTheBag
| Original | Rewrite | |
|---|---|---|
| GET, then PUT with the bag and `X-XSRF-TOKEN` | same requests | = (the request was restored) |
| `VisitAsync` | `VisitAsync` helper | restored |
| errors keys exactly `signup` | `Has("errors", e => e.Has("signup", ...))`: the interaction check fails on any other key | = |
| `signup.name` value | `Where("name", ...)` | = |
| | `signup` holds only `name` (interaction check in that scope) | > |

### 14. SuccessfulForm_FlashesInertiaFlashData_ForTheNextPageOnly
| Original | Rewrite | |
|---|---|---|
| GET, then PUT with `X-XSRF-TOKEN` → 303 | same requests, `AssertStatus(303)` | = |
| `VisitAsync` | `VisitAsync` helper | restored |
| flash status `Saved Ada.` | `WhereFlash` | = |
| page keys `component, props, url, version, sharedProps, flash` | `Keys(...)` | = |
| next visit: flash null | `VisitAsync` + null | = |

## InertiaPagesAdoptionM19Tests (2) ← InertiaPagesM11Tests

### 15. HomeLoginUploadLogout_WithoutADatabase
The original `InertiaClient` sends the Inertia headers, the current page as the Referer, and `X-XSRF-TOKEN`. It
follows each redirect with a GET. The rewrite's `ClientHeaders` and `SubmitAsync` do the same.

| Original | Rewrite | |
|---|---|---|
| first visit 200 | `AssertOk` | restored |
| page **from the HTML** | `PageFromHtml(...)` deep-equal to the asserted page | restored |
| component, url, framework, hasPosts false, auth.user null | `Component`, `Url`, `Where`, `WhereNull` | = |
| sharedProps | `Assert.Equal(...)` | = |
| visit `/inertia/login` (`VisitAsync`: 200) → `Auth/Login` | `Visited(...)` + `Component` | restored |
| invalid submit: 302 | `Assert.Equal(302, status)` | = |
| **followed the Location** → `Auth/Login`, two error messages | `SubmitAsync` follows `Location`; `Component`, `Where` ×2 | restored (the rewrite had made a fresh GET) |
| wrong credentials → the message | `SubmitAsync` + `Where` | = |
| success: 302 | `Assert.Equal(302, status)` | = |
| Home, auth.user.name, errors empty | `Component`, `Where`, `Has("errors", 0)` | = |
| flash starts with `Welcome back, Ada` | `WhereFlash("status", "Welcome back, Ada Lovelace.")` (exact) | > |
| upload: 200, `Uploads/Show`, file name, sha256 | `AssertOk`, `Component`, `Where` ×2 | = |
| logout: **302** | `Assert.Equal(302, status)` | restored (`FollowingRedirects` had hidden it) |
| flash, auth.user null, clearHistory true | `WhereFlash`, `WhereNull`, `Assert.True` | = |

### 16. ACsrfFailure_IsTheVueErrorPage_AndTheBladePagesAreUnchanged
| Original | Rewrite | |
|---|---|---|
| first visit 200 | `AssertOk` | restored |
| 419 | `AssertInertia(419, ...)` | = |
| component `Error`, props.status 419 | `Component`, `Where` | = |
| Blade `/login`: 200, no `data-page`, `Vary` lacks `X-Inertia` | `AssertOk`, `AssertDontSee`, `AssertHeaderMissing("Vary")` | > |
| Blade post: 419, `text/html`, no `data-page` | `AssertStatus`, `AssertContentType("text/html; charset=utf-8")`, `AssertDontSee` | > |

## ApiAdoptionM19Tests (6)

### 17. SourceGeneratedControllersWorkEndToEnd ← SourceGeneratorAndIntegrationTests
| Original | Rewrite | |
|---|---|---|
| `/health` 200 `OK` | `AssertOk().AssertContent("OK")` | = |
| `/async` = `async` | `AssertContent` | = |
| `/context` = `ready` (Kestrel's pooled `HttpContext`) | — | **differs:** this is a property of the socket host. The original keeps it, and the in-process transport has no pooled context. |
| `/items/77` 200, id 77, title | `AssertOk().AssertExactJson(...)` | > |
| POST 201, single `X-Auth: ok`, id 99, title | `AssertCreated`, `AssertHeader` + `Assert.Single`, `AssertExactJson` | = (`Single` restored) |
| deny → 401 | `AssertUnauthorized` | = |
| unknown → 404 | `AssertNotFound` | = |

### 18–19. ValidQueriesSearchTheSeededIssues, CombinedErrorsFollowTheBinderOrderNotDeclarationOrder ← QueryBindingSecondConsumerTests
| Original | Rewrite | |
|---|---|---|
| typed and by-hand: same status and body | `Both` | = |
| `(200, expected)` | `AssertOk().AssertContent(expected)` | = |
| combined errors body, exact | `AssertContent(...)` | = |

### 20. InMemoryHostDoesNotExposeDraftEditEndpoint ← AccessPolicyM4Tests
404 → `AssertNotFound` (=). The original goes through the kernel; the rewrite goes through HTTP with the same
headers.

### 21. KernelCatchesUnhandledExceptionsAndReturns500 ← MiddlewareAndKernelTests
500 → `AssertInternalServerError` (=).

### 22. CreateDraftReturns201ReadsBackInFreshScopeAndHandlesSimultaneousDuplicateSlug ← PersistentPostsM1Tests
| Original | Rewrite | |
|---|---|---|
| 201 | `AssertCreated` | = |
| id > 0, slug, title, body, status Draft | `AssertJson(Where(...))` | = |
| read back 200, equal record | `AssertOk().AssertExactJson(created.Content)` | > |
| the row: id, status Draft | `AssertDatabaseHas("posts", id, slug, status)` | > |
| race: one 201, one 409 containing the message | `Assert.Single` ×2, `AssertSee` | = |
| one row for the slug | `CountAsync` = 1 | = |
| | total rows = seed + 2 | > |

**differs:** the original releases both race requests from a gate; the rewrite starts both with `Task.WhenAll`. Both
accept the 201/409 outcome whichever request wins.

## DraftPagesAdoptionM19Tests (2) ← BrowserM9DatabaseTests

### 23. DraftPages_CreateEditPublish_WithValidationRedirectsPoliciesAndNamedRoutes
Every post now carries the page's `_token`. The original's GETs before each post are back. The API call that finds the
error message has no cookies, as in the original.

| Original | Rewrite | |
|---|---|---|
| PostgreSQL session store | `Assert.IsType` | = |
| `/posts/create` → `/login` | `AssertRedirect("/login")` | = |
| login → `/posts/create` | `AssertRedirect` | = |
| invalid → `/posts/create` | `AssertRedirect` | = |
| the page shows the API's slug message (HTML-encoded) | `AssertSee(apiSlugError)` (escaped) | = |
| old title, old body escaped | `AssertSee(..., escape: false)` ×2 | = |
| duplicate → back; the message | `AssertRedirect`, `AssertSee` | = |
| created → edit route; flash; `_method` field | `AssertRedirect`, `AssertSee` ×2 | = |
| the row: title, body, Draft | `AssertDatabaseHas` | = |
| invalid PUT → back; error marker; old body; row unchanged | `AssertRedirect`, `AssertSee` ×2, `AssertDatabaseHas` | = |
| valid PUT → edit; flash; row | `AssertRedirect`, `AssertSee`, `AssertDatabaseHas` | = |
| Grace: 403 + message; PUT 403; publish 403; row unchanged | `AssertForbidden` ×3, `AssertSee`, `AssertDatabaseHas` | = |
| 404 + `404 \| Not Found` | `AssertNotFound().AssertSee(...)` | = |
| publish → `/posts`; flash (encoded quotes); list item | `AssertRedirect`, `AssertSee` (escaped), `AssertSee` | = |
| status Published | `AssertDatabaseHas(... Published)` | > |
| 409 + message | `AssertStatus(409).AssertSee(...)` | = |
| API: 200 and no `Set-Cookie`; anonymous 401 + exact body; cookie → 401 | `AssertOk().AssertHeaderMissing`, `AssertUnauthorized().AssertContent`, `AssertUnauthorized` | = |

### 24. PostgresSessions_LogoutAndLoginRevokeOldIdsOnTheServer
| Original | Rewrite | |
|---|---|---|
| planted ID decrypts | `Id(...)` throws otherwise | = |
| victim logs in through the page's form | `RenderedTokenForms.LoginAsync` | restored |
| victim ID ≠ planted | `Assert.NotEqual` | = |
| attacker `/` anonymous; new ID ≠ planted | `AssertDontSee`, `Assert.NotEqual` | = |
| victim `/` shows the user | `AssertSee` | = |
| logout through the page's form | `PostFormAsync("/logout")` | restored |
| thief's copy anonymous; rows ≤ before + 1 | `AssertDontSee`, `Assert.True` | = |
| forged ID not adopted | `Assert.NotEqual` | = |
| malformed ID → 200 | `AssertOk` | = |

## BladeAdoptionM19Tests (11)

### 25. LoginLogout_RegeneratesTheSessionAndToken_AndRestoresTheUserFromTheCookie ← BrowserM9Tests
| Original | Rewrite | |
|---|---|---|
| 200, Content-Type | `AssertOk`, `AssertContentType` | = |
| session cookie: httponly, samesite=lax, path=/, not secure; XSRF not httponly | `Assert.Single` + `Contains`/`DoesNotContain` | = |
| anonymous token **from the page** | `pages.Token` | restored (the rewrite had read the session store) |
| wrong password → **302** `/login` | `AssertFound().AssertRedirect("/login")` | restored (the 302) |
| message, email kept, no password | `AssertSee` ×2, `AssertDontSee` | = |
| success → **302** `/` | `AssertFound().AssertRedirect("/")` | restored (the 302) |
| new session cookie | `Assert.NotEqual` | = |
| user name, flash | `AssertSee` ×2 | = |
| new token **on the page** | `Assert.NotEqual(anonymousToken, pages.Token)` | restored |
| flash once | `AssertDontSee` | = |
| the pre-login token → 419 | `AssertStatus(419)` | = |
| logout **with the page's token** → 302 | `pages.PostFormAsync("/logout").AssertFound()` | restored (the review's CSRF finding) |
| signed out, message | `AssertDontSee`, `AssertSee` | = |
| the login page's token ≠ the logged-in one | `pages.Token` | restored |

### 26. Csrf_RejectsEveryBypassAttempt_With419_BeforeTheActionRuns
The 15 refused forms, each 419 with its page or JSON body (=). The action did not run (=). The four accepted forms (=).
Restored: the victim's and attacker's tokens are again read from their pages, and the accepted field post uses the
page's token. GET unchecked → 200 (=).

### 27. FormBinding_UsesTheSameValidateRulesAsJson_AndTheQueryBindersTypeRules
| Original | Rewrite | |
|---|---|---|
| API (no cookies) and form errors equal, twice | `Assert.Equal` | = (the cookie-less API client was restored) |
| errors.age.0, errors.subscribe.0, errors.plan.0, **exact** | `AssertJsonPath` ×3 | restored (had been `AssertJsonValidationErrors`, which checks that the message contains the text) |
| repeated name, missing name: exact | `AssertJsonPath` | = |
| typed values | `AssertContent` | = |
| browser: **302** `/uploads` | `AssertFound().AssertRedirect` | restored (the 302) |
| the session errors contain the message | `AssertSessionHasErrors(age => message)` | > (only the age field) |
| old input, no password | `Assert.Equal`, `DoesNotContain` | = |
| API form body → 415 | `AssertUnsupportedMediaType` | = |

### 28. SessionFixation_APlantedCookieIsWorthlessAfterTheVictimSignsIn
Login through the page's form (restored). The victim's `/` shows the user, the cookies differ, the attacker is still
anonymous, and the session IDs and tokens differ (all =). The original read the sessions from the store; the rewrite
reads `response.Session`, which is the same store.

### 29. OpenRedirects_BackAndIntendedOnlyEverGoToLocalPaths
| Original | Rewrite | |
|---|---|---|
| each back: 302, a local Location | `AssertFound`, `IsLocalUrl` | = |
| same-site Referer → `/login?x=1` | `Assert.Equal` | = (differs in host only) |
| 10 hostile Referers → `/uploads` | `Assert.Equal` | = (the same shapes, on `localhost`) |
| members → **302** `/login` | `AssertFound().AssertRedirect` | restored (the 302) |
| login → the intended URL | `AssertRedirect` | = |
| XHR → 401 | `AssertUnauthorized` | = |

The posts carry the page's token again (restored).

### 30. OversizedUploads_Get413_AndValidOnesStreamThrough
| Original | Rewrite | |
|---|---|---|
| 200, hash, size | `AssertOk`, `AssertSee` ×2 | = |
| file over the limit, body over the limit → 413 + page | `Expect413` ×2 | = |
| chunked body with no length → 413 | — | **differs:** in process, every body has its length. The original keeps this case on Kestrel. |
| 50 fields (no token) → 413; long field → 413 | `Expect413` ×2 | = (the token as the original) |
| afterwards 200 | `AssertOk` | = |

### 31. CookieStore_FailedFormWithALongField_RedirectsBackWithErrors_NotA500
**302** `/m9/form` → `AssertFound().AssertRedirect` (the 302 restored). The page shows the error, the old age, and no
bio → `AssertSee` (=, escaped as the original's `Html.Encode`). The post carries the page's token (restored).

### 32. LookalikeFormContentTypes_Get4xx_NotA500 (3 cases)
Below 500 on both paths, and the expected status on the form path (=). The three `IsFormContentType` checks (=).
`X-CSRF-TOKEN` is again the page's token (restored).

### 33. PagesFollowAcceptLanguageAndEnglishStaysTheSame ← LocalizationRuntimeM14Tests
The three English and four Portuguese substrings → `AssertSee([...], escape: false)` (=).

### 34. TheLanguageSwitchIsStoredInTheSessionAndValidationIsTranslated
| Original | Rewrite | |
|---|---|---|
| switch → **302**, then followed | `AssertFound()`, then `FollowAsync` | restored (`FollowingRedirects` had accepted a 200 too) |
| lang pt, message | `AssertSee` ×2 | = |
| `/` in pt | `AssertSee` | = |
| GET `/login`, empty form, followed → two messages | the same requests, `AssertSee` ×2 | = |
| GET `/login`, wrong credentials, followed → the message | the same requests, `AssertSee` | = |
| GET `/login`, bad locale (JSON) → 422 | `AssertUnprocessable` | = |
| errors.locale.0 **exact** | `AssertJsonPath("errors.locale.0", ...)` | restored (review) |

### 35. UploadPageFormatsNumbersAndDatesInTheLocale
200 and three Portuguese substrings; two English substrings (=). The clock: the original's `FixedTime(Now)`, and the
rewrite's `TravelTo` at the same instant. The uploads carry the page's token (restored).
