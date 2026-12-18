# M24 · HTTP client: parity with Laravel 12

This table maps Laravel 12's HTTP client (`Illuminate\Http\Client`: `Factory`, `PendingRequest`, `Response`, `Request`,
`Pool`, `ResponseSequence`, `RequestException`, `ConnectionException`, `StrayRequestException`) and its fake and
assertions to LaraNet. The reference is `laravel/framework` v12.77.0 with Guzzle 7.19.0, pinned in
[`conformance/m24-laravel/composer.lock`](../../conformance/m24-laravel/composer.lock), and the
[HTTP client documentation](https://laravel.com/docs/12.x/http-client). The decision record is
[2026-12-18-m24-http-gates-crypt-errors.md](../decisions/2026-12-18-m24-http-gates-crypt-errors.md); the guide is
[HTTP client](../guide/http-client.md).

Status words:

- **Same** behaves as Laravel's; the named test proves it.
- **Different** exists and differs as described.
- **Extension** is a LaraNet addition.
- **Left out** does not exist; the reason is given.

Test names are `Class.Method` in `tests/LaraNet.Tests/HttpClient/` unless another path is given. The client lives in
LaraNet.Core (`LaraNet.Core.Http.Client`), because it needs only `System.Net.Http` and three packages build on it (mail's
`Attachment.FromUrl`, the testing fakes and, later, Socialite and Telescope). The fake is in LaraNet.Testing
(`LaraNet.Testing.Fakes.Http`). .NET naming applies: methods are PascalCase, and I/O methods are `async` and end in `Async`.

## Registration and the factory (`Http` facade, `Factory`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Http::` facade, `Factory` | `HttpFactory`, a singleton from `services.AddHttp()`; inject it | Different | No facades (no ambient state). `HttpClientM24Tests.Verbs_bodies_and_headers_reach_the_server` |
| One Guzzle client per request | One `SocketsHttpHandler` and `HttpClient` per handler setting (TLS verification, private-network guard), four at most, shared for the process | Different | No `HttpClient` per request; `PooledConnectionLifetime` 2 minutes so DNS changes are seen. The connect timeout travels with each request to the connect callback, so it does not add handlers. `HttpClientM24Tests.Handlers_are_reused`, `HttpReviewFixesM24Tests.Distinct_connect_timeouts_share_the_handlers` |
| `Http::macro('github', fn () => Http::withToken()->baseUrl())` | `AddHttp(o => o.Client("github", r => r.BaseUrl(...).WithToken(...)))`, then `http.Client("github")` | Different | Named clients instead of macros (no `__call`). `HttpClientM24Tests.Named_clients_have_a_base_url_and_headers` |
| `Http::globalOptions`, `globalRequestMiddleware`, `globalResponseMiddleware`, `globalMiddleware` | `o.Global(r => ...)` (applied to every pending request), `o.RequestMiddleware`, `o.ResponseMiddleware` | Different | Middleware are `Func<ClientRequest, ClientRequest?>` and `Func<ClientResponse, ClientResponse?>`, not Guzzle handlers. `HttpOptionsM24Tests.Global_options_apply_to_every_request_unless_left_out`, `HttpClientM24Tests.Before_sending_and_middleware_shape_the_request` |
| `withoutGlobalConfiguration` (on the factory) | `http.WithoutGlobalConfiguration()`: a pending request without the global options and middleware | Same | `HttpOptionsM24Tests.Global_options_apply_to_every_request_unless_left_out`, `HttpClientM24Tests.Before_sending_and_middleware_shape_the_request` |
| Events `RequestSending`, `ResponseReceived`, `ConnectionFailed` | The same three classes in `LaraNet.Core.Http.Client.Events`, dispatched through M16's `IEventDispatcher` when one is registered and listened to | Same | `HttpClientM24Tests.Events_are_dispatched` |

## Building a request (`PendingRequest`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `get($url, $query)`, `head`, `post($url, $data)`, `put`, `patch`, `delete`, `send($method, $url, $options)` | `GetAsync`, `HeadAsync`, `PostAsync`, `PutAsync`, `PatchAsync`, `DeleteAsync`, `SendAsync` | Same | `delete` without data sends no body, as Laravel. `HttpClientM24Tests.Verbs_bodies_and_headers_reach_the_server` |
| Data as a PHP array | `JsonNode`, `IEnumerable<KeyValuePair<string, object?>>`, a `PhpArray`, lists and scalars; or `PostAsync(url, value, jsonTypeInfo)` | Different | No reflection: anonymous objects are refused with a message naming the source-generated overload. `HttpOptionsM24Tests.Objects_are_refused_without_a_source_generated_type`, `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| `asJson()` (default), `asForm()`, `asMultipart()`, `bodyFormat` | `AsJson`, `AsForm`, `AsMultipart` | Same | As Laravel, a request without a body sends no `Content-Type`; a JSON body sends `application/json`. Forms are written by PHP's `http_build_query` (`a[b]=1`, `%20`), so the body matches Laravel's byte for byte. `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| `withBody($content, $contentType)` | `WithBody(string or byte[], contentType)` | Same | `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| `attach($name, $contents, $filename, $headers)` | `Attach(name, contents, filename, headers)` | Same | A name or file name with `"` or a control character is refused (Guzzle allows `"`). `HttpClientM24Tests.Attachments_are_sent_as_multipart`, `HttpFakeM24Tests.Assertions_see_bodies_headers_and_files`, `HttpReviewFixesM24Tests.Cookie_values_cannot_add_attributes_and_part_names_cannot_close_their_quotes` |
| `withQueryParameters`, a `get` query | `WithQueryParameters`, `GetAsync(url, query)` | Same | Built with `http_build_query`. `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| `withUrlParameters` and `{+endpoint}` URI templates | `WithUrlParameters` | Different | RFC 6570 level 2; other operators are left out. A `{name}` value of `.` or `..`, and a `.` or `..` segment of a `{+name}` value, is sent as `%2E` or `%2E%2E`, so a parameter never changes the path's structure; Guzzle sends `..` as is and the server resolves it. `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them`, `HttpReviewFixesM24Tests.A_url_parameter_never_changes_the_path_structure`, `HttpReviewFixesM24Tests.A_reserved_url_parameter_keeps_its_slashes_but_not_its_dot_segments` |
| A literal URL is sent as written | The same: no dot-segment removal and no `%2e` decoding; bytes outside RFC 3986 (a space) are percent-encoded | Same | .NET's `Uri` canonicalization is turned off for the request. `HttpReviewFixesM24Tests.A_literal_path_is_sent_as_written` |
| `baseUrl` | `BaseUrl` | Same | A URL starting with `http://` or `https://` ignores it. `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them`, `HttpClientM24Tests.Named_clients_have_a_base_url_and_headers` |
| `withHeaders`, `withHeader`, `replaceHeaders`, `accept`, `acceptJson`, `contentType`, `withUserAgent` | Same names | Same | `HttpClientM24Tests.Verbs_bodies_and_headers_reach_the_server`, `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| PSR-7 refuses a header name that is not a token, and a value with CR, LF, NUL or another control character but tab (`InvalidArgumentException`) | The same with `ArgumentException`, at every entry point: the header methods, `WithToken`, `WithBasicAuth`, `WithCookies`, `Attach`'s part headers, `ClientRequest.WithHeader` in middleware, and the method of `SendAsync`; nothing is dropped silently | Same | The message names the header, not the value. `HttpReviewFixesM24Tests.Header_values_with_cr_lf_or_nul_are_refused_at_every_entry_point`, `HttpReviewFixesM24Tests.Header_names_that_are_not_tokens_are_refused_never_dropped`, `HttpReviewFixesM24Tests.Middleware_and_the_method_are_validated_before_anything_is_sent` |
| `withToken($token, $type)`, `withBasicAuth` | `WithToken`, `WithBasicAuth` | Same | `HttpClientM24Tests.Verbs_bodies_and_headers_reach_the_server`, `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |
| `withDigestAuth`, `withNtlmAuth` | — | Left out | Guzzle-specific handlers |
| `withCookies($cookies, $domain)` | `WithCookies(cookies, domain)` | Different | Sent only to that domain, so a redirect to another host drops them, as Guzzle's jar does. A value may not hold `;` (it would add cookie attributes), which Guzzle allows. `HttpOptionsM24Tests.Cookies_are_sent_only_to_their_domain`, `HttpReviewFixesM24Tests.Cookie_values_cannot_add_attributes_and_part_names_cannot_close_their_quotes` |
| `timeout` (default 30 s), `connectTimeout` (default 10 s) | `Timeout`, `ConnectTimeout`, same defaults | Same | Both are on unless set to zero. A timeout is a `ConnectionException`. `HttpClientM24Tests.Timeouts_end_slow_requests`, `HttpClientM24Tests.Connection_failures_are_connection_exceptions` |
| `retry($times, $sleep, $when, $throw)`, backoff arrays, a sleep closure | `Retry(times, sleepMilliseconds, when, throwOnFailure)` with `when` a `Func<Exception, PendingRequest, bool>`, `Retry(int[] backoff, ...)`, `Retry(times, Func<int, Exception, int> sleep, ...)` | Same | `when` gets the exception and the pending request and may change it (refresh a token). The retry and throw semantics are recorded from Laravel and replayed. `HttpConformanceM24Tests.Retry_and_throw_follow_laravel`, `HttpClientM24Tests.Retries_wait_and_try_again` |
| `throw($callback)`, `throwIf`, `throwUnless` | `Throw`, `ThrowIf`, `ThrowUnless` | Same | `HttpConformanceM24Tests.Retry_and_throw_follow_laravel` |
| `maxRedirects`, `withoutRedirecting` | `MaxRedirects`, `WithoutRedirecting` | Same | Guzzle's defaults: 5 redirects, http and https only, 303 and non-strict 301/302 turn into GET. `HttpSecurityM24Tests.Redirects_are_followed_up_to_five`, `HttpSecurityM24Tests.A_post_redirected_with_303_becomes_a_get_without_its_body` |
| Guzzle drops `Authorization` and `Cookie` on a redirect to another host, port or a downgrade | The same, and `Proxy-Authorization` too | Same | `HttpSecurityM24Tests.Credentials_never_follow_a_redirect_to_another_origin` |
| `withoutVerifying()` | `WithoutVerifying()` | Same | TLS verification is on by default; this is the only way to turn it off. `HttpSecurityM24Tests.Tls_is_verified_unless_turned_off`; under Native AOT, `tests/aot/LaraNet.HttpClient.AotProof` |
| Guzzle reads a response of any size (PHP's `memory_limit` ends the request) | 64 MiB by default after decompression (`HttpClientOptions.MaxResponseSize`), then `ResponseTooLargeException`; `MaxResponseSize(bytes)` per request, `WithoutResponseSizeLimit()` or `options.WithMaxResponseSize(null)` to remove it | Different | Deliberate: one .NET process serves every request, so one decompression bomb would end them all. `HttpReviewFixesM24Tests.A_gzip_bomb_is_stopped_by_the_default_limit`, `HttpReviewFixesM24Tests.Explicit_and_configured_limits_hold_for_chunked_and_content_length_bodies`, `HttpReviewFixesM24Tests.The_default_limit_is_64_mib_and_can_be_changed_or_removed`, `HttpSecurityM24Tests.Response_size_can_be_limited` |
| `withOptions(guzzle options)` | — | Left out | Guzzle's option array; the typed methods cover it |
| `sink($to)` | `Sink(Stream)` | Same | `HttpOptionsM24Tests.A_sink_receives_the_body` |
| `beforeSending`, `afterResponse` | `BeforeSending(Action<ClientRequest>)` or `BeforeSending(Func<ClientRequest, PendingRequest, ClientRequest?>)` (a non-null answer replaces the request), `AfterResponse(Func<ClientResponse, ClientResponse?>)` | Same | Laravel's callback gets the request, the options and the pending request; there are no Guzzle options here. `HttpOptionsM24Tests.Before_sending_and_after_response_see_every_exchange` |
| `withMiddleware`, `withRequestMiddleware`, `withResponseMiddleware` | `WithRequestMiddleware`, `WithResponseMiddleware` | Different | Guzzle handler middleware (`withMiddleware`) is left out. `HttpClientM24Tests.Before_sending_and_middleware_shape_the_request` |
| `withAttributes` | `WithAttributes` | Same | Read back on `ClientRequest.Attributes()`. `HttpOptionsM24Tests.Attributes_reach_the_recorded_request` |
| `truncateExceptionsAt`, `dontTruncateExceptions` | Same names, and `RequestException.TruncateAt` | Same | `HttpConformanceM24Tests.Request_exception_messages_use_guzzles_summary` |
| `async()`, promises | — | Different | Every send is a `Task`; `PoolAsync` runs them concurrently |
| `dump`, `dd` | — | Left out | A debugger or `BeforeSending` replaces them |
| `batch()` (12.x) | — | Left out | `PoolAsync` covers concurrent requests |
| — | `DenyPrivateNetworks()` | Extension | The guard `Attachment.FromUrl` uses. Refuses loopback, private, link-local, CGNAT, multicast, unspecified and documentation addresses, and IPv6 forms that embed them (IPv4-mapped, IPv4-compatible `::/96`, IPv4-translated `::ffff:0:0/96`, NAT64, 6to4), and discard-only `100::/64`, after DNS at connect time. Such a request uses no proxy, since a proxy would connect for it. `HttpSecurityM24Tests.Private_networks_can_be_refused`, `HttpSecurityM24Tests.Ipv4_mapped_ipv6_addresses_are_refused`, `HttpSecurityM24Tests.Private_ranges`; under Native AOT, `tests/aot/LaraNet.HttpClient.AotProof` |

## Pools (`Pool`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Http::pool(fn (Pool $pool) => [...], $concurrency)` | `await http.PoolAsync(pool => { pool.Get(...); pool.As("x").Post(...); }, concurrency)` | Same | Results keep the order the requests were added, by index or name, whatever order they finish in. `HttpConformanceM24Tests.Pools_keep_laravels_order`, `HttpClientM24Tests.Pools_send_concurrently_and_keep_their_order` |
| A connection failure in a pool is a `ConnectionException` value, not thrown | `PoolResults.Exception(key)`; the indexer throws it | Different | C# has no union type. `HttpConformanceM24Tests.Pools_keep_laravels_order` |

## Responses (`Response`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `body`, `json($key, $default)`, `object`, `collect($key)`, `fluent` | `Body()`, `Json()` / `Json(key, default)` (dot notation, `JsonNode`), `Json<T>(JsonTypeInfo<T>)`, `Collect(key)` (a list of `JsonNode?`) | Different | Typed reads go through source-generated contexts. `Collect` returns a list until M26's collections. `HttpClientM24Tests.Json_and_collect_read_the_response` |
| `status`, `reason`, `successful`, `ok`, `redirect`, `failed`, `clientError`, `serverError` and the named status checks (`created` … `tooManyRequests`) | Same names | Same | `reason` is the server's phrase, else Guzzle's table (`Request Time-out`, `Gateway Time-out`), which is what Laravel shows. `HttpConformanceM24Tests.Status_helpers_match_laravel` |
| `header`, `headers`, `cookies`, `effectiveUri`, `handlerStats` | `Header`, `Headers`, `Cookies`, `EffectiveUri` | Same | `handlerStats` is left out (cURL's). `HttpOptionsM24Tests.Responses_expose_headers_cookies_and_the_effective_uri` |
| `onError`, `throw`, `throwIf`, `throwUnless`, `throwIfStatus`, `throwUnlessStatus`, `throwIfClientError`, `throwIfServerError`, `toException` | Same names | Same | `HttpConformanceM24Tests.Response_throw_helpers_follow_laravel`, `HttpConformanceM24Tests.Request_exception_messages_use_guzzles_summary` (`toException`), `HttpOptionsM24Tests.File_and_response_pushes_and_on_error` (`onError`) |
| `$response['key']` | `response["key"]` | Same | `HttpClientM24Tests.Verbs_bodies_and_headers_reach_the_server` |
| `RequestException` message: the status, then a 120-character body summary (Guzzle's `bodySummary`) | The same text | Same | `HttpConformanceM24Tests.Request_exception_messages_use_guzzles_summary` |
| `close`, `resource`, `toPsrResponse`, `dump`, `dd` | — | Left out | PSR-7 and VarDumper |

## Faking (`Http::fake` and assertions), in LaraNet.Testing

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Http::fake()` | `Http.Fake(app)` | Same | Every request gets an empty 200, and that stub answers before any added later (as Laravel's). `HttpConformanceM24Tests.Stub_values_answer_as_laravel` (`no_stubs`) |
| `Http::fake(['github.com/*' => ..., '*' => ...])` | `Http.Fake(app, new() { ["github.com/*"] = ..., ["*"] = ... })` | Same | Patterns are `Str::is` after `Str::start($url, '*')`, case-sensitive, over the full URL with its query. `HttpConformanceM24Tests.Url_patterns_match_as_laravel` |
| Stub values: `Http::response($body, $status, $headers)`, an array (JSON), a string, a status code, a closure, a sequence | `Http.Response(...)`, a `JsonNode`, a string, an `int`, `Func<ClientRequest, FakeResponse?>`, a `ResponseSequence` | Same | `HttpConformanceM24Tests.Stub_values_answer_as_laravel`, `HttpFakeM24Tests.A_callback_fake_answers_every_request` |
| Several `Http::fake()` calls add stubs after the earlier ones and forget the recorded requests | The same (`fake.Stub(...)`, `Http.Fake` again) | Same | Every stub callback runs for every request and the first answer wins, so a later sequence still advances, as Laravel's `map()->first()`. `HttpConformanceM24Tests.Fake_again_merges_stubs_and_forgets_recorded_requests`, `HttpConformanceM24Tests.Sequences_answer_as_laravel` |
| `Http::sequence()`, `fakeSequence($url)`, `push`, `pushStatus`, `pushFile`, `pushFailedConnection`, `pushResponse`, `whenEmpty`, `dontFailWhenEmpty`, `isEmpty` | Same names | Same | An empty sequence throws `InvalidOperationException` with Laravel's message (`OutOfBoundsException` in PHP). `HttpConformanceM24Tests.Sequences_answer_as_laravel`, `HttpFakeM24Tests.Fake_sequence_and_sequence_assertions`, `HttpOptionsM24Tests.File_and_response_pushes_and_on_error` |
| `Http::failedConnection($message)`, `Http::failedRequest` | `Http.FailedConnection(message)`, `Http.FailedRequest(...)` | Same | `HttpConformanceM24Tests.Sequences_answer_as_laravel`, `HttpConformanceM24Tests.Pools_keep_laravels_order`, `HttpFakeM24Tests.Failed_request_builds_a_request_exception` |
| `preventStrayRequests()`, `allowStrayRequests($only)`, `preventingStrayRequests()` | Same names | Same | `StrayRequestException` with Laravel's message. `HttpConformanceM24Tests.Stray_requests_are_refused_as_laravel`, `HttpFakeM24Tests.Allowed_stray_requests_reach_the_network` |
| `assertSent`, `assertNotSent`, `assertSentCount`, `assertNothingSent`, `assertSentInOrder`, `assertSequencesAreEmpty`, `recorded` | Same names | Same | Laravel's failure messages; the recorded pairs include stubbed and real requests. `HttpConformanceM24Tests.Assertions_fail_with_laravels_messages`, `HttpFakeM24Tests.Assertions_see_bodies_headers_and_files` |
| The assertion `Request`: `url`, `method`, `hasHeader`, `hasHeaders`, `header`, `headers`, `body`, `data`, `$request['key']`, `hasFile`, `isForm`, `isJson`, `isMultipart`, `attributes` | `ClientRequest` with the same names | Different | Header names are compared case-insensitively (PSR-7's `getHeaders()` keys are case-sensitive). `data()` is a `PhpArray`, read as `parse_str` and `json_decode($body, true)` read it. `HttpFakeM24Tests.Assertions_see_bodies_headers_and_files`, `HttpConformanceM24Tests.Requests_are_built_as_laravel_builds_them` |

## Mail: `Attachment::fromUrl` (M18)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Attachment::fromUrl($url)`: `fopen` on any URL, any size | `Attachment.FromUrl(url)`, fetched asynchronously through the HTTP client when the mail is sent | Different | Only `http` and `https`; a 30-second timeout; at most 5 redirects; at most `MailOptions.MaxUrlAttachmentBytes` (10 MiB, streamed and cut off); loopback, private, link-local, multicast and unspecified addresses refused at connect time, for every redirect hop and after DNS, so DNS rebinding cannot reach them (`MailOptions.AllowPrivateNetworkAttachments` turns that off). No proxy is used while that guard is on. The global options and middleware never apply, and TLS is always verified. A failed status throws. `MailUrlAttachmentM24Tests` (all of them), including `Global_options_and_middleware_never_reach_the_attachment_host` and `A_global_without_verifying_does_not_turn_off_tls_for_attachments` |
