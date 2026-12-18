# HTTP client

`LaraNet.Core.Http.Client` is Laravel's HTTP client with C# names: a fluent `PendingRequest` over one shared
`HttpClient`, Laravel's retry, throw and pool rules, and `Http.Fake` in `LaraNet.Testing`. It needs no reflection, so
it stays AOT-clean. The [parity table](../parity/http-client.md) maps each Laravel method to its LaraNet equivalent; the
[M24 decision](../decisions/2026-12-18-m24-http-gates-crypt-errors.md) explains the differences.

## Registration

```csharp
services.AddHttp(http =>
{
    // Laravel's Http::macro('github', ...): a named client with a base URL and headers.
    http.Client("github", r => r.BaseUrl("https://api.github.com").WithToken(config["GITHUB_TOKEN"]!).AcceptJson());
    // Http::globalOptions / globalRequestMiddleware: applied to every request.
    http.Global(r => r.WithUserAgent("my-app/1.0"));
    http.RequestMiddleware(request => request.WithHeader("X-Request-Source", "app"));
});
```

Inject `HttpFactory`. Every call starts a new `PendingRequest`. `http.Request()` gives an empty one;
`http.Client("github")` gives a named one; `http.WithoutGlobalConfiguration()` leaves out the global options.

```csharp
public sealed class Repositories(HttpFactory http)
{
    public async Task<Repo?> FindAsync(string owner, string name)
    {
        var response = await http.Client("github")
            .Timeout(10)
            .Retry(3, 200, when: (error, _) => error is ConnectionException)
            .GetAsync($"/repos/{owner}/{name}");

        return response.NotFound() ? null : response.Throw().Json(AppJson.Default.Repo);
    }
}
```

## Sending requests

- **Verbs:** `GetAsync(url, query)`, `HeadAsync`, `PostAsync(url, data)`, `PutAsync`, `PatchAsync`, `DeleteAsync` and
  `SendAsync(method, url)`.
- **Data:** a `JsonNode`, a dictionary, a `PhpArray`, a list or a scalar. For your own types, use the overload that takes
  a `JsonTypeInfo<T>` from a source-generated `JsonSerializerContext`. An anonymous object is refused with a message
  naming that overload.
- **Body format:** a body is JSON unless you call `AsForm()` (PHP's `http_build_query`, byte for byte), `AsMultipart()`,
  `Attach(name, contents, filename)` or `WithBody(content, contentType)`. As in Laravel, a request without a body sends
  no `Content-Type`.
- **Headers and auth:** `WithHeaders`, `WithHeader`, `ReplaceHeaders`, `Accept`, `AcceptJson`, `ContentType`,
  `WithUserAgent`, `WithToken(token, type)`, `WithBasicAuth`, and `WithCookies(cookies, domain)`. Cookies are sent only to
  that domain.
- **URLs:** `BaseUrl`, `WithQueryParameters`, and `WithUrlParameters` for `{name}` and `{+name}` templates.
- **Callbacks:** `BeforeSending`, `AfterResponse`, `WithRequestMiddleware` and `WithResponseMiddleware`.
  `WithAttributes` adds values that the recorded request carries in tests.

## Responses

A `ClientResponse` has:

- **Body:** `Body()` and `Json()`. `Json("data.items")` reads with dot notation, `Json(typeInfo)` deserializes,
  `Collect("data")` returns a list of nodes, and `response["key"]` indexes the JSON.
- **Status:** `Status` and `Reason`, plus `Successful()`, `Ok()`, `Failed()`, `ClientError()`, `ServerError()` and the
  named checks (`NotFound()`, `TooManyRequests()`, …).
- **Metadata:** `Header`, `Headers`, `Cookies` and `EffectiveUri`.
- **Errors:** `Throw()`, `ThrowIf`, `ThrowUnless`, `ThrowIfStatus`, `ThrowIfClientError`, `ThrowIfServerError`,
  `OnError` and `ToException()`.

`Throw` raises a `RequestException`. Its message is Laravel's: the status line and a body summary cut at 120
characters (`TruncateExceptionsAt`, `DontTruncateExceptions`). A failure to connect, or a timeout, raises a
`ConnectionException`.

## Retries and pools

`Retry(times, sleepMilliseconds, when, throwOnFailure)` follows Laravel exactly:

- `when` gets the exception and the pending request, and may change the request (refresh a token, say).
- A last failed response throws unless `throwOnFailure` is false.
- `Retry(int[] backoff)` and a sleep callback are also accepted.

`PoolAsync` sends requests concurrently. Results keep the order the requests were added in, whatever order they finish
in:

```csharp
var results = await http.PoolAsync(pool =>
{
    pool.As("users").Get("https://api.test/users");
    pool.As("posts").Get("https://api.test/posts");
}, concurrency: 4);
var users = results["users"].Json();
```

A connection failure in a pool is kept as a value (`results.Exception("users")`), as in Laravel. Reading it with the
indexer throws it.

## Security defaults

- **Timeouts:** 30 seconds per request and 10 seconds to connect, as Laravel. Zero waits forever.
- **TLS:** certificates are verified. `WithoutVerifying()` is the only way to turn this off.
- **Redirects:** at most 5, over `http` and `https` only, using Guzzle's method rules (303 becomes a GET without its
  body). `Authorization`, `Proxy-Authorization` and `Cookie` are dropped when a redirect leaves the origin.
  `WithoutRedirecting()` and `MaxRedirects(n)` change the limit.
- **Headers:** a header name that is not a token, or a value with CR, LF, NUL or another control character but tab,
  throws `ArgumentException` where it is set, as Guzzle does: the header methods, `WithToken`, `WithBasicAuth`,
  `WithCookies` (a cookie value may not hold `;` either), `Attach` (its name, file name and part headers) and
  `ClientRequest.WithHeader` in middleware. Nothing is dropped silently.
- **Response size:** a body may be 64 MiB after decompression, whether it is chunked or has a `Content-Length`; a longer
  one throws `ResponseTooLargeException` while it streams. Guzzle has no limit; a .NET process serves every request,
  so one decompression bomb would end them all. Change it with `AddHttp(o => o.WithMaxResponseSize(bytes))` (null
  removes it), or per request with `MaxResponseSize(bytes)` or `WithoutResponseSizeLimit()`.
- **URL parameters:** a `{name}` value of `.` or `..`, and a `.` or `..` segment of a `{+name}` value, is sent as `%2E`
  or `%2E%2E`, so a parameter cannot climb out of the path it was put in. A literal URL is sent as written. The
  receiving server may still decode `%2E%2E` itself; validate identifiers before you put them in a URL.
- **Untrusted URLs:** `DenyPrivateNetworks()` refuses loopback, private, link-local, multicast and the IPv6 forms that
  embed them (IPv4-mapped, IPv4-compatible, IPv4-translated, NAT64, 6to4) at connect time, for every redirect hop and
  after DNS, so DNS rebinding cannot reach them. Such a request uses no proxy, because a proxy would connect for it.
  Add a lower `MaxResponseSize(bytes)` when the URL comes from a user.
- **Cookies:** `WithCookies` cookies go only to their domain, so a redirect to another host drops them.
- **Connections:** handlers are shared per TLS and network-guard setting (four at most), so connections are reused; the
  connect timeout is applied per request. Pooled connections are renewed every two minutes so DNS changes are seen.

Mail's `Attachment.FromUrl` uses these guards. See [Mail](mail.md).

## Events

When an `IEventDispatcher` is registered, the client dispatches `RequestSending`, `ResponseReceived` and
`ConnectionFailed` (from `LaraNet.Core.Http.Client.Events`).

## Testing

`Http.Fake` replaces the transport for one application:

```csharp
using var fake = Http.Fake(app, new Dictionary<string, object?>
{
    ["github.com/*"] = Http.Response(new JsonObject { ["name"] = "laranet" }),
    ["api.test/flaky"] = Http.Sequence().PushStatus(500).Push("ok"),
    ["*"] = 404,
});
fake.PreventStrayRequests();

// ... exercise the application ...

fake.AssertSent(request => request.Url == "https://github.com/repos/x" && request.HasHeader("Authorization"));
fake.AssertSentCount(2);
fake.AssertSequencesAreEmpty();
```

Patterns match as Laravel's `Str::is` on the full URL, with a `*` added in front: `api.test/*` also matches
`otherapi.test/x`. Every stub runs for every request and the first answer wins, so a later sequence still advances.
`Http.Fake(app)` with no stubs answers every request with an empty 200, before any stub added later. The
`AssertSent`, `AssertNotSent`, `AssertNothingSent`, `AssertSentInOrder` and `AssertSequencesAreEmpty` assertions fail
with Laravel's messages. See [Testing](testing.md).
