// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Testing\TestResponse (its failure messages).
// See THIRD-PARTY-NOTICES.md.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using LaraNet.Testing.Http;
using LaraNet.Testing.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace LaraNet.Testing;

/// <summary>
/// A response from <see cref="TestApplication"/>, with Laravel's <c>TestResponse</c> assertions. Every assertion
/// returns the response, so they chain, and throws <see cref="AssertionFailedException"/> when it fails.
/// </summary>
public sealed partial class TestResponse
{
    private readonly TestApplication _app;
    private readonly InProcessTransport.Exchange _exchange;
    private readonly List<Template> _views;
    private string? _content;
    private JsonNode? _json;
    private bool _jsonParsed;
    private List<SetCookieHeaderValue>? _cookies;

    internal TestResponse(TestApplication app, string method, string target, InProcessTransport.Exchange exchange, List<Template> views, SessionState? session)
    {
        _app = app;
        _exchange = exchange;
        _views = views;
        Method = method;
        Uri = target;
        Session = session;
    }

    /// <summary>The method of the request this answers.</summary>
    public string Method { get; }

    /// <summary>The path and query of the request this answers.</summary>
    public string Uri { get; }

    /// <summary>The HTTP status code.</summary>
    public int StatusCode => _exchange.StatusCode;

    /// <summary>The headers, in the order the application set them, as Kestrel would send them (without <c>Date</c> and <c>Server</c>).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _exchange.Headers;

    /// <summary>The body bytes.</summary>
    public byte[] Body => _exchange.Body;

    /// <summary>The body as UTF-8 text (Laravel's <c>getContent()</c>).</summary>
    public string Content => _content ??= Encoding.UTF8.GetString(_exchange.Body);

    /// <summary>The LaraNet <see cref="Core.Http.Response"/> the pipeline returned (Laravel's <c>baseResponse</c>).</summary>
    public Response? BaseResponse => _exchange.Response;

    /// <summary>
    /// The exception that escaped the application before the response started, which Kestrel answers with an empty
    /// 500 (Laravel's <c>$response-&gt;exception</c>), or null.
    /// </summary>
    public Exception? Exception => _exchange.Unhandled;

    /// <summary>The request as the application saw it, after its middleware ran.</summary>
    public Request Request => _exchange.Request;

    /// <summary>
    /// The session after the response, read from the store: the one the response's session cookie names, or, when the
    /// response set none, the one the test's cookies carry (Laravel's assertions read the test's session store). Null
    /// when the test has no session at all.
    /// </summary>
    public SessionState? Session { get; }

    /// <summary>The views the request rendered with <c>request.View</c> (a page's generated <c>Render(request, model)</c>), in order.</summary>
    public IReadOnlyList<Template> Views => _views;

    /// <summary>The first value of a header, or null (Laravel's <c>headers-&gt;get</c>).</summary>
    public string? Header(string name)
        => _exchange.Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } h ? h.Value : null;

    /// <summary>Every value of a header.</summary>
    public IReadOnlyList<string> HeaderValues(string name)
        => _exchange.Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static h => h.Value).ToList();

    /// <summary>True for 201, 301, 302, 303, 307 and 308, as Symfony's <c>isRedirect</c>.</summary>
    public bool IsRedirect => StatusCode is 201 or 301 or 302 or 303 or 307 or 308;

    /// <summary>The <c>Location</c> header, or null.</summary>
    public string? Location => Header("Location");

    /// <summary>The body parsed as JSON (Laravel's <c>json()</c>). Throws an assertion failure when it is not JSON.</summary>
    public JsonNode? Json()
    {
        if (!_jsonParsed)
        {
            try
            {
                _json = Content.Length == 0 ? null : JsonNode.Parse(Content);
            }
            catch (JsonException error)
            {
                throw new AssertionFailedException($"Invalid JSON was returned from the route.\n\n{Snippet(Content)}", error);
            }
            _jsonParsed = true;
        }
        return _json;
    }

    /// <summary>The JSON value at a dot path (Laravel's <c>json('data.0.title')</c>).</summary>
    public JsonNode? Json(string path) => JsonPath.Get(Json(), path);

    // ---------------------------------------------------------------- status

    /// <summary>Asserts the status code (Laravel's <c>assertStatus</c>).</summary>
    public TestResponse AssertStatus(int status)
    {
        Check.That(StatusCode == status, StatusMessage(status));
        return this;
    }

    public TestResponse AssertOk() => AssertStatus(200);
    public TestResponse AssertCreated() => AssertStatus(201);
    public TestResponse AssertAccepted() => AssertStatus(202);
    public TestResponse AssertMovedPermanently() => AssertStatus(301);
    public TestResponse AssertFound() => AssertStatus(302);
    public TestResponse AssertNotModified() => AssertStatus(304);
    public TestResponse AssertTemporaryRedirect() => AssertStatus(307);
    public TestResponse AssertPermanentRedirect() => AssertStatus(308);
    public TestResponse AssertBadRequest() => AssertStatus(400);
    public TestResponse AssertUnauthorized() => AssertStatus(401);
    public TestResponse AssertPaymentRequired() => AssertStatus(402);
    public TestResponse AssertForbidden() => AssertStatus(403);
    public TestResponse AssertNotFound() => AssertStatus(404);
    public TestResponse AssertMethodNotAllowed() => AssertStatus(405);
    public TestResponse AssertNotAcceptable() => AssertStatus(406);
    public TestResponse AssertRequestTimeout() => AssertStatus(408);
    public TestResponse AssertConflict() => AssertStatus(409);
    public TestResponse AssertGone() => AssertStatus(410);
    public TestResponse AssertUnsupportedMediaType() => AssertStatus(415);
    public TestResponse AssertUnprocessable() => AssertStatus(422);
    public TestResponse AssertTooManyRequests() => AssertStatus(429);
    public TestResponse AssertInternalServerError() => AssertStatus(500);
    public TestResponse AssertServiceUnavailable() => AssertStatus(503);

    /// <summary>Asserts a 2xx status (Laravel's <c>assertSuccessful</c>).</summary>
    public TestResponse AssertSuccessful()
    {
        Check.That(StatusCode is >= 200 and < 300, $"Expected response status code [>=200, <300] but received {StatusCode}.{Details()}");
        return this;
    }

    /// <summary>Asserts a 4xx status (Laravel's <c>assertClientError</c>).</summary>
    public TestResponse AssertClientError()
    {
        Check.That(StatusCode is >= 400 and < 500, $"Expected response status code [>=400, <500] but received {StatusCode}.{Details()}");
        return this;
    }

    /// <summary>Asserts a 5xx status (Laravel's <c>assertServerError</c>).</summary>
    public TestResponse AssertServerError()
    {
        Check.That(StatusCode is >= 500 and < 600, $"Expected response status code [>=500, <600] but received {StatusCode}.{Details()}");
        return this;
    }

    /// <summary>Asserts the status (204 by default) and an empty body (Laravel's <c>assertNoContent</c>).</summary>
    public TestResponse AssertNoContent(int status = 204)
    {
        AssertStatus(status);
        Check.That(Body.Length == 0, $"Response content is not empty.\n\n{Snippet(Content)}");
        return this;
    }

    // ---------------------------------------------------------------- redirects

    /// <summary>
    /// Asserts a redirect, and when <paramref name="uri"/> is given, its target (Laravel's <c>assertRedirect</c>).
    /// <c>/login</c> and <c>http://localhost/login</c> are the same target.
    /// </summary>
    public TestResponse AssertRedirect(string? uri = null)
    {
        Check.That(IsRedirect, $"Response status code [{StatusCode}] is not a redirect status code.{Details()}");
        if (uri is not null)
            AssertLocation(uri);
        return this;
    }

    /// <summary>Asserts a redirect whose target contains <paramref name="text"/> (Laravel's <c>assertRedirectContains</c>).</summary>
    public TestResponse AssertRedirectContains(string text)
    {
        AssertRedirect();
        Check.That(Location?.Contains(text, StringComparison.Ordinal) == true, $"Redirect location [{Location}] does not contain [{text}].");
        return this;
    }

    /// <summary>Asserts a redirect to a named route (Laravel's <c>assertRedirectToRoute</c>).</summary>
    public TestResponse AssertRedirectToRoute(string name, params (string Name, string? Value)[] values)
    {
        var urls = _app.Services.GetService<UrlGenerator>() ?? throw new InvalidOperationException("Named routes need services.AddWeb().");
        return AssertRedirect(urls.Route(name, values));
    }

    /// <summary>Asserts the <c>Location</c> header (Laravel's <c>assertLocation</c>).</summary>
    public TestResponse AssertLocation(string uri)
    {
        var actual = Location;
        Check.That(actual is not null && Normalize(actual) == Normalize(uri), $"Failed asserting that the redirect location [{actual ?? "(none)"}] is [{uri}].");
        return this;
    }

    private string Normalize(string uri)
    {
        foreach (var prefix in new[] { $"http://{_app.Options.Host}", $"https://{_app.Options.Host}" })
        {
            if (uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                uri = uri[prefix.Length..];
        }
        if (uri.Length == 0)
            uri = "/";
        return uri.Length > 1 ? uri.TrimEnd('/') : uri;
    }

    // ---------------------------------------------------------------- headers

    /// <summary>Asserts a header, and its value when given (Laravel's <c>assertHeader</c>).</summary>
    public TestResponse AssertHeader(string name, string? value = null)
    {
        var actual = Header(name);
        Check.That(actual is not null, $"Header [{name}] not present on response.");
        if (value is not null)
            Check.That(actual == value, $"Header [{name}] was found, but value [{actual}] does not match [{value}].");
        return this;
    }

    /// <summary>Asserts that a header is absent (Laravel's <c>assertHeaderMissing</c>).</summary>
    public TestResponse AssertHeaderMissing(string name)
    {
        Check.That(Header(name) is null, $"Unexpected header [{name}] is present on response.");
        return this;
    }

    /// <summary>Asserts the media type of <c>Content-Type</c>, ignoring parameters unless <paramref name="contentType"/> has them.</summary>
    public TestResponse AssertContentType(string contentType)
    {
        var actual = Header("Content-Type") ?? string.Empty;
        var match = contentType.Contains(';') ? actual.Equals(contentType, StringComparison.OrdinalIgnoreCase) : actual.Split(';')[0].Trim().Equals(contentType, StringComparison.OrdinalIgnoreCase);
        Check.That(match, $"Content-Type [{actual}] is not [{contentType}].");
        return this;
    }

    // ---------------------------------------------------------------- content

    /// <summary>Asserts the exact body (Laravel's <c>assertContent</c>).</summary>
    public TestResponse AssertContent(string value)
    {
        Check.That(Content == value, $"Failed asserting that the response content is [{value}].\n\nActual:\n{Snippet(Content)}");
        return this;
    }

    /// <summary>
    /// Asserts that the body contains <paramref name="value"/>, HTML-encoded first unless <paramref name="escape"/> is
    /// false (Laravel's <c>assertSee</c>). Encoding uses Blade's own rules, so <c>AssertSee("Tom &amp; Jerry")</c> finds
    /// what <c>{{ $name }}</c> wrote.
    /// </summary>
    public TestResponse AssertSee(string value, bool escape = true)
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        Check.That(Content.Contains(needle, StringComparison.Ordinal), $"Failed asserting that the response contains [{needle}].\n\n{Snippet(Content)}");
        return this;
    }

    /// <summary>Asserts that the body contains every value (Laravel's <c>assertSee([...])</c>).</summary>
    public TestResponse AssertSee(IEnumerable<string> values, bool escape = true)
    {
        foreach (var value in values)
            AssertSee(value, escape);
        return this;
    }

    /// <summary>Asserts that the body contains the values in this order (Laravel's <c>assertSeeInOrder</c>).</summary>
    public TestResponse AssertSeeInOrder(IEnumerable<string> values, bool escape = true)
    {
        InOrder(Content, values.Select(v => escape ? HtmlWriter.Encode(v) : v));
        return this;
    }

    /// <summary>Asserts that the body does not contain <paramref name="value"/> (Laravel's <c>assertDontSee</c>).</summary>
    public TestResponse AssertDontSee(string value, bool escape = true)
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        Check.That(!Content.Contains(needle, StringComparison.Ordinal), $"Failed asserting that the response does not contain [{needle}].\n\n{Snippet(Content)}");
        return this;
    }

    /// <summary>Asserts that the text of the body, without tags, contains <paramref name="value"/> (Laravel's <c>assertSeeText</c>).</summary>
    public TestResponse AssertSeeText(string value, bool escape = true)
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        var text = StripTags(Content);
        Check.That(text.Contains(needle, StringComparison.Ordinal), $"Failed asserting that the response text contains [{needle}].\n\n{Snippet(text)}");
        return this;
    }

    /// <summary>Asserts that the text of the body, without tags, does not contain <paramref name="value"/> (Laravel's <c>assertDontSeeText</c>).</summary>
    public TestResponse AssertDontSeeText(string value, bool escape = true)
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        var text = StripTags(Content);
        Check.That(!text.Contains(needle, StringComparison.Ordinal), $"Failed asserting that the response text does not contain [{needle}].\n\n{Snippet(text)}");
        return this;
    }

    /// <summary>Asserts that the text of the body contains the values in this order (Laravel's <c>assertSeeTextInOrder</c>).</summary>
    public TestResponse AssertSeeTextInOrder(IEnumerable<string> values, bool escape = true)
    {
        InOrder(StripTags(Content), values.Select(v => escape ? HtmlWriter.Encode(v) : v));
        return this;
    }

    private static void InOrder(string haystack, IEnumerable<string> values)
    {
        var position = 0;
        foreach (var value in values)
        {
            var found = haystack.IndexOf(value, position, StringComparison.Ordinal);
            Check.That(found >= 0, $"Failed asserting that [{value}] appears in the response after position {position}.\n\n{Snippet(haystack)}");
            position = found + value.Length;
        }
    }

    private static string StripTags(string html) => TagPattern().Replace(html, string.Empty);

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagPattern();

    // ---------------------------------------------------------------- cookies

    /// <summary>The cookies this response set.</summary>
    public IReadOnlyList<SetCookieHeaderValue> SetCookies
        => _cookies ??= HeaderValues("Set-Cookie").Select(static v => SetCookieHeaderValue.TryParse(v, out var c) ? c : null).OfType<SetCookieHeaderValue>().ToList();

    /// <summary>The value of a cookie this response set, decrypted unless <paramref name="decrypt"/> is false; null when it is missing or does not decrypt.</summary>
    public string? GetCookie(string name, bool decrypt = true)
    {
        var cookie = SetCookies.LastOrDefault(c => c.Name.Equals(name));
        if (cookie is null)
            return null;
        if (!decrypt)
            return cookie.Value.Value;
        return _app.Services.GetService<CookieProtector>() is { } protector && protector.TryDecrypt(name, cookie.Value.Value, out var value) ? value : null;
    }

    /// <summary>Asserts a cookie, and its decrypted value when given (Laravel's <c>assertCookie</c>).</summary>
    public TestResponse AssertCookie(string name, string? value = null, bool encrypted = true)
    {
        Check.That(SetCookies.Any(c => c.Name.Equals(name)), $"Cookie [{name}] not present on response.");
        if (value is not null)
        {
            var actual = GetCookie(name, encrypted);
            Check.That(actual == value, $"Cookie [{name}] was found, but value [{actual}] does not match [{value}].");
        }
        return this;
    }

    /// <summary>Asserts a cookie that is not encrypted (Laravel's <c>assertPlainCookie</c>).</summary>
    public TestResponse AssertPlainCookie(string name, string? value = null) => AssertCookie(name, value, encrypted: false);

    /// <summary>Asserts that a cookie was set and has expired: a deletion (Laravel's <c>assertCookieExpired</c>).</summary>
    public TestResponse AssertCookieExpired(string name)
    {
        var cookie = SetCookies.LastOrDefault(c => c.Name.Equals(name));
        Check.That(cookie is not null, $"Cookie [{name}] not present on response.");
        Check.That(Expired(cookie!), $"Cookie [{name}] is not expired, it expires at [{cookie!.Expires?.ToString("O") ?? "the end of the browser session"}].");
        return this;
    }

    /// <summary>Asserts that a cookie was set and has not expired (Laravel's <c>assertCookieNotExpired</c>).</summary>
    public TestResponse AssertCookieNotExpired(string name)
    {
        var cookie = SetCookies.LastOrDefault(c => c.Name.Equals(name));
        Check.That(cookie is not null, $"Cookie [{name}] not present on response.");
        Check.That(!Expired(cookie!), $"Cookie [{name}] is expired.");
        return this;
    }

    /// <summary>Asserts that the response set no such cookie (Laravel's <c>assertCookieMissing</c>).</summary>
    public TestResponse AssertCookieMissing(string name)
    {
        Check.That(!SetCookies.Any(c => c.Name.Equals(name)), $"Cookie [{name}] is present on response.");
        return this;
    }

    // On the test clock, as the cookie jar judges it: a cookie whose Expires the app computed after TravelTo is judged
    // against the travelled time. Max-Age wins over Expires, as in browsers (RFC 6265 5.3).
    private bool Expired(SetCookieHeaderValue cookie)
        => cookie.MaxAge is { } age ? age <= TimeSpan.Zero : cookie.Expires is { } expires && expires <= _app.Now;

    // ---------------------------------------------------------------- dump

    /// <summary>Writes the status, headers and body to <see cref="TestApplicationOptions.DumpWriter"/> (Laravel's <c>dump</c>).</summary>
    public TestResponse Dump()
    {
        var writer = _app.Options.DumpWriter ?? Console.Out;
        writer.WriteLine($"{Method} {Uri} -> {StatusCode}");
        foreach (var (name, value) in Headers)
            writer.WriteLine($"{name}: {value}");
        writer.WriteLine();
        writer.WriteLine(Content);
        return this;
    }

    /// <summary>Writes the headers (Laravel's <c>dumpHeaders</c>).</summary>
    public TestResponse DumpHeaders()
    {
        var writer = _app.Options.DumpWriter ?? Console.Out;
        foreach (var (name, value) in Headers)
            writer.WriteLine($"{name}: {value}");
        return this;
    }

    /// <summary>Writes the saved session (Laravel's <c>dumpSession</c>).</summary>
    public TestResponse DumpSession()
    {
        var writer = _app.Options.DumpWriter ?? Console.Out;
        foreach (var (key, value) in Session?.Data ?? new Dictionary<string, string>())
            writer.WriteLine($"{key} = {value}");
        return this;
    }

    // ---------------------------------------------------------------- messages

    private string StatusMessage(int expected) => $"Expected response status code [{expected}] but received {StatusCode}.{Details()}";

    /// <summary>What Laravel adds to a failed status assertion: the validation errors, or the body of a server error.</summary>
    private string Details()
    {
        if (StatusCode == 422 && TryJson() is JsonObject { } json && json["errors"] is JsonObject errors)
            return $"\n\nThe following errors occurred during the last request:\n\n{JsonPath.Show(errors)}";
        if (SessionErrors() is { Count: > 0 } sessionErrors)
            return $"\n\nThe following errors occurred during the last request:\n\n{string.Join("\n", sessionErrors.Select(static e => $"{e.Key}: {string.Join(" ", e.Value)}"))}";
        if (_exchange.Unhandled is { } unhandled)
            return $"\n\nThe application threw, and Kestrel answered with an empty 500:\n\n{Snippet(unhandled.ToString())}";
        if (StatusCode >= 500)
            return $"\n\n{Snippet(Content)}";
        return string.Empty;
    }

    private JsonNode? TryJson()
    {
        try
        {
            return Json();
        }
        catch (AssertionFailedException)
        {
            return null;
        }
    }

    internal static string Snippet(string text) => text.Length > 2000 ? text[..2000] + "…" : text;
}
