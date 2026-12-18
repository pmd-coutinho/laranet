using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Http.Client;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>A response a fake answers with: Laravel's <c>Http::response($body, $status, $headers)</c>.</summary>
public sealed class FakeResponse
{
    internal FakeResponse(byte[] body, int status, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        Body = body;
        Status = status;
        Headers = headers;
    }

    internal byte[] Body { get; }

    internal int Status { get; }

    internal IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    internal ClientResponse ToResponse(ClientRequest request)
        => new(Status, Body, Headers) { };
}

/// <summary>
/// Laravel's <c>ResponseSequence</c>: responses given out in turn, one per request. Empty, it throws
/// <see cref="InvalidOperationException"/> (PHP's <c>OutOfBoundsException</c>) unless <see cref="WhenEmpty"/> or
/// <see cref="DontFailWhenEmpty"/> says what to answer.
/// </summary>
public sealed class ResponseSequence
{
    private readonly Queue<object?> _responses = new();
    private readonly Lock _gate = new();
    private bool _failWhenEmpty = true;
    private object? _emptyResponse;

    internal ResponseSequence(IEnumerable<object?>? responses = null)
    {
        if (responses is not null)
        {
            foreach (var response in responses)
                _responses.Enqueue(response);
        }
    }

    /// <summary><c>push($body, $status, $headers)</c>.</summary>
    public ResponseSequence Push(object? body = null, int status = 200, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => PushResponse(Http.Response(body, status, headers));

    /// <summary><c>pushStatus($status, $headers)</c>.</summary>
    public ResponseSequence PushStatus(int status, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => PushResponse(Http.Response(string.Empty, status, headers));

    /// <summary><c>pushFile($path, $status, $headers)</c>.</summary>
    public ResponseSequence PushFile(string path, int status = 200, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => PushResponse(Http.Response(File.ReadAllBytes(path), status, headers));

    /// <summary><c>pushFailedConnection($message)</c>.</summary>
    public ResponseSequence PushFailedConnection(string? message = null) => PushResponse(Http.FailedConnection(message));

    /// <summary><c>pushResponse($response)</c>: any stub value.</summary>
    public ResponseSequence PushResponse(object? response)
    {
        lock (_gate)
            _responses.Enqueue(response);
        return this;
    }

    /// <summary><c>whenEmpty($response)</c>: the answer once the sequence is empty.</summary>
    public ResponseSequence WhenEmpty(object? response)
    {
        lock (_gate)
        {
            _failWhenEmpty = false;
            _emptyResponse = response;
        }
        return this;
    }

    /// <summary><c>dontFailWhenEmpty()</c>: an empty 200 once the sequence is empty.</summary>
    public ResponseSequence DontFailWhenEmpty() => WhenEmpty(Http.Response());

    /// <summary><c>isEmpty()</c>.</summary>
    public bool IsEmpty()
    {
        lock (_gate)
            return _responses.Count == 0;
    }

    internal object? Next(ClientRequest request)
    {
        object? next;
        lock (_gate)
        {
            if (_responses.Count == 0)
            {
                if (_failWhenEmpty)
                    throw new InvalidOperationException("A request was made, but the response sequence is empty.");
                next = _emptyResponse ?? Http.Response();
            }
            else
            {
                next = _responses.Dequeue();
            }
        }
        return next is Func<ClientRequest, object?> callback ? callback(request) : next;
    }
}

/// <summary>A stub value that fails the request with a <see cref="ConnectionException"/> (<c>Http::failedConnection()</c>).</summary>
public sealed class FailedConnectionStub
{
    internal FailedConnectionStub(string? message) => Message = message;

    internal string? Message { get; }
}

/// <summary>
/// Laravel's <c>Http::fake()</c> for an application's <see cref="HttpFactory"/>, and the stub helpers
/// (<c>Http::response</c>, <c>Http::sequence</c>, <c>Http::failedConnection</c>). Stub values are a
/// <see cref="FakeResponse"/>, a JSON value (a <see cref="JsonNode"/>, dictionary or list), a string body, an
/// <see cref="int"/> status (100-599; another number is a body), a callback
/// <c>Func&lt;ClientRequest, object?&gt;</c>, a <see cref="ResponseSequence"/> or a failed connection.
/// </summary>
public static class Http
{
    /// <summary><c>Http::fake()</c>: every request gets an empty 200 and is recorded.</summary>
    public static HttpFake Fake(TestApplication app)
        => Fake(app, (Func<ClientRequest, object?>)(static _ => Response()));

    /// <summary><c>Http::fake(['github.com/*' =&gt; ..., '*' =&gt; ...])</c>: URL patterns with <c>*</c> wildcards, tried in order.</summary>
    public static HttpFake Fake(TestApplication app, IEnumerable<KeyValuePair<string, object?>> stubs)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(stubs);
        return app.Track(() => Install(app.Services, fake => fake.Stub(stubs)));
    }

    /// <summary><c>Http::fake(fn (Request $request) =&gt; ...)</c>: a callback answers every request (null: no answer).</summary>
    public static HttpFake Fake(TestApplication app, Func<ClientRequest, object?> callback)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(callback);
        return app.Track(() => Install(app.Services, fake => fake.Stub(callback)));
    }

    /// <summary><see cref="Fake(TestApplication, IEnumerable{KeyValuePair{string, object}})"/> for an application's services.</summary>
    public static HttpFake Fake(IServiceProvider services, IEnumerable<KeyValuePair<string, object?>>? stubs = null)
        => Install(services, fake =>
        {
            if (stubs is null)
                fake.Stub(static _ => Response());
            else
                fake.Stub(stubs);
        });

    /// <summary><c>Http::response($body, $status, $headers)</c>: a JSON value becomes a JSON body with its content type.</summary>
    public static FakeResponse Response(object? body = null, int status = 200, IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        var list = headers is null ? new List<KeyValuePair<string, string>>() : [.. headers];
        byte[] bytes;
        switch (body)
        {
            case null:
                bytes = [];
                break;
            case string text:
                bytes = Encoding.UTF8.GetBytes(text);
                break;
            case byte[] raw:
                bytes = raw;
                break;
            default:
                // psr7Response: an array is json_encode'd with the application/json content type.
                var node = ClientDataBridge.ToJson(body);
                bytes = Encoding.UTF8.GetBytes(ClientDataBridge.Encode(node, body));
                list.RemoveAll(static h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase));
                list.Add(new("Content-Type", "application/json"));
                break;
        }
        return new FakeResponse(bytes, status, list);
    }

    /// <summary><c>Http::sequence($responses)</c>: a sequence to use as a stub value.</summary>
    public static ResponseSequence Sequence(IEnumerable<object?>? responses = null) => new(responses);

    /// <summary><c>Http::failedConnection($message)</c>: a stub value that fails with a <see cref="ConnectionException"/>.</summary>
    public static FailedConnectionStub FailedConnection(string? message = null) => new(message);

    /// <summary><c>Http::failedRequest($body, $status, $headers)</c>: a <see cref="RequestException"/> for that response.</summary>
    public static RequestException FailedRequest(object? body = null, int status = 200, IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        var response = Response(body, status, headers);
        return new RequestException(new ClientResponse(response.Status, response.Body, response.Headers));
    }

    private static HttpFake Install(IServiceProvider services, Action<HttpFake> stub)
    {
        ArgumentNullException.ThrowIfNull(services);
        var factory = services.GetService<HttpFactory>()
            ?? throw new InvalidOperationException("Http.Fake needs the application's HTTP client: call services.AddHttp().");
        lock (FakeSlots.Gate)
        {
            // Laravel: fake() again adds its stubs after the earlier ones and forgets what was recorded.
            if (factory.Fake is HttpFake { IsLive: true } live)
            {
                live.Reset();
                stub(live);
                return live;
            }
        }
        var fake = new HttpFake(factory);
        stub(fake);
        return fake;
    }
}

/// <summary>JSON helpers shared with the core client.</summary>
internal static class ClientDataBridge
{
    public static JsonNode? ToJson(object? value) => ClientData.ToJson(value);

    // json_encode with PHP's default flags; an empty PHP array is [].
    public static string Encode(JsonNode? node, object? original)
        => node is null || node is JsonObject { Count: 0 } && original is not JsonNode
            ? "[]"
            : LaraNet.Core.Http.Response.EncodePhpJson(node, LaraNet.Core.Http.JsonEncodingOptions.Default);
}

/// <summary>
/// Laravel's faked HTTP factory: answers requests from stubs, records every request with its response, and asserts
/// with Laravel's messages. Dispose it, or its <see cref="TestApplication"/>, to restore real requests.
/// </summary>
public sealed class HttpFake : IHttpFakeSeam, IDisposable, IOwnedFake
{
    private readonly HttpFactory _factory;
    private readonly IHttpFakeSeam? _previous;
    private readonly Lock _gate = new();
    private readonly List<Func<ClientRequest, object?>> _stubs = [];
    private readonly List<(ClientRequest Request, ClientResponse? Response)> _recorded = [];
    private readonly List<ResponseSequence> _sequences = [];
    private bool _preventStray;
    private string[] _allowedStray = [];
    private bool _disposed;

    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Http";

    internal bool IsLive => !_disposed;

    internal HttpFake(HttpFactory factory)
    {
        _factory = factory;
        Seams.SwitchOn("Http.Fake");
        lock (FakeSlots.Gate)
        {
            _previous = factory.Fake;
            factory.Fake = this;
        }
    }

    // ------------------------------------------------------------------ stubbing

    /// <summary><c>Http::fake([...])</c> again: adds URL stubs after the existing ones.</summary>
    public HttpFake Stub(IEnumerable<KeyValuePair<string, object?>> stubs)
    {
        ArgumentNullException.ThrowIfNull(stubs);
        foreach (var (pattern, value) in stubs)
            StubUrl(pattern, value);
        return this;
    }

    /// <summary><c>Http::fake(fn ($request) =&gt; ...)</c> again: adds a callback stub after the existing ones.</summary>
    public HttpFake Stub(Func<ClientRequest, object?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
            _stubs.Add(callback);
        return this;
    }

    /// <summary><c>Http::stubUrl($url, $callback)</c>.</summary>
    public HttpFake StubUrl(string pattern, object? value)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (value is ResponseSequence sequence)
            Track(sequence);
        var full = pattern.StartsWith('*') ? pattern : "*" + pattern;
        return Stub(request =>
        {
            if (!Wildcard.Matches(full, request.Url))
                return null;
            return value switch
            {
                int status when status is >= 100 and < 600 => Http.Response(status: status),
                int number => Http.Response(number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                string text => Http.Response(text),
                Func<ClientRequest, object?> callback => callback(request),
                ResponseSequence next => next.Next(request),
                _ => value,
            };
        });
    }

    /// <summary><c>Http::sequence()</c> registered for <see cref="AssertSequencesAreEmpty"/>.</summary>
    public ResponseSequence Sequence(IEnumerable<object?>? responses = null) => Track(Http.Sequence(responses));

    /// <summary><c>Http::fakeSequence($url)</c>: a sequence answering requests that match <paramref name="pattern"/>.</summary>
    public ResponseSequence FakeSequence(string pattern = "*")
    {
        var sequence = Sequence();
        StubUrl(pattern, sequence);
        return sequence;
    }

    /// <summary><c>preventStrayRequests()</c>: a request no stub answers throws <see cref="StrayRequestException"/>.</summary>
    public HttpFake PreventStrayRequests(bool prevent = true)
    {
        lock (_gate)
            _preventStray = prevent;
        return this;
    }

    /// <summary><c>preventingStrayRequests()</c>.</summary>
    public bool PreventingStrayRequests()
    {
        lock (_gate)
            return _preventStray;
    }

    /// <summary><c>allowStrayRequests($only)</c>: allows every stray request, or only those whose URL matches a pattern.</summary>
    public HttpFake AllowStrayRequests(IEnumerable<string>? only = null)
    {
        lock (_gate)
        {
            if (only is null)
            {
                _preventStray = false;
                _allowedStray = [];
            }
            else
            {
                _allowedStray = [.. only];
            }
        }
        return this;
    }

    private ResponseSequence Track(ResponseSequence sequence)
    {
        lock (_gate)
            _sequences.Add(sequence);
        return sequence;
    }

    internal void Reset()
    {
        lock (_gate)
            _recorded.Clear();
    }

    async ValueTask<ClientResponse?> IHttpFakeSeam.StubAsync(ClientRequest request, CancellationToken ct)
    {
        Func<ClientRequest, object?>[] stubs;
        lock (_gate)
            stubs = [.. _stubs];
        // Laravel maps every stub callback over the request and takes the first answer: every stub runs, so a later
        // sequence advances (or throws when empty) even when an earlier stub answers, and a failed connection throws
        // where its stub stands.
        object? answer = null;
        foreach (var stub in stubs)
        {
            var value = stub(request);
            while (value is Func<ClientRequest, object?> next)
                value = next(request);
            switch (value)
            {
                case FailedConnectionStub failed:
                    throw new ConnectionException(failed.Message
                        ?? $"cURL error 6: Could not resolve host: {new Uri(request.Url).Host} (see https://curl.haxx.se/libcurl/c/libcurl-errors.html) for {request.Url}.");
                case Exception error:
                    throw error;
            }
            answer ??= value;
        }
        switch (answer)
        {
            case null:
                break;
            case FakeResponse response:
                return response.ToResponse(request);
            case ClientResponse built:
                return built;
            case Task<ClientResponse> pending:
                return await pending.ConfigureAwait(false);
            default:
                return Http.Response(answer).ToResponse(request);
        }

        bool prevent;
        string[] allowed;
        lock (_gate)
        {
            prevent = _preventStray;
            allowed = _allowedStray;
        }
        if (prevent && !allowed.Any(pattern => Wildcard.Matches(pattern, request.Url)))
            throw new StrayRequestException(request.Url);
        return null;
    }

    void IHttpFakeSeam.Record(ClientRequest request, ClientResponse? response)
    {
        lock (_gate)
            _recorded.Add((request, response));
    }

    // ------------------------------------------------------------------ assertions

    /// <summary><c>recorded($callback)</c>: the recorded requests and responses that pass <paramref name="callback"/>.</summary>
    public IReadOnlyList<(ClientRequest Request, ClientResponse? Response)> Recorded(Func<ClientRequest, ClientResponse?, bool>? callback = null)
    {
        (ClientRequest, ClientResponse?)[] all;
        lock (_gate)
            all = [.. _recorded];
        return callback is null ? all : [.. all.Where(pair => callback(pair.Item1, pair.Item2))];
    }

    /// <summary><c>assertSent($callback)</c>.</summary>
    public void AssertSent(Func<ClientRequest, ClientResponse?, bool> callback)
        => Check.That(Recorded(callback).Count > 0, "An expected request was not recorded.");

    /// <inheritdoc cref="AssertSent(Func{ClientRequest, ClientResponse, bool})"/>
    public void AssertSent(Func<ClientRequest, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AssertSent((request, _) => callback(request));
    }

    /// <summary><c>assertNotSent($callback)</c>.</summary>
    public void AssertNotSent(Func<ClientRequest, ClientResponse?, bool> callback)
        => Check.That(Recorded(callback).Count == 0, "Unexpected request was recorded.");

    /// <inheritdoc cref="AssertNotSent(Func{ClientRequest, ClientResponse, bool})"/>
    public void AssertNotSent(Func<ClientRequest, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        AssertNotSent((request, _) => callback(request));
    }

    /// <summary><c>assertNothingSent()</c>.</summary>
    public void AssertNothingSent() => Check.That(Recorded().Count == 0, "Requests were recorded.");

    /// <summary><c>assertSentCount($count)</c>: PHPUnit's <c>assertCount</c> message.</summary>
    public void AssertSentCount(int count)
    {
        var actual = Recorded().Count;
        Check.That(actual == count, $"Failed asserting that actual size {actual} matches expected size {count}.");
    }

    /// <summary><c>assertSentInOrder([...])</c>: URLs or callbacks, one per recorded request, in order.</summary>
    public void AssertSentInOrder(IReadOnlyList<object> expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        AssertSentCount(expected.Count);
        var recorded = Recorded();
        for (var i = 0; i < expected.Count; i++)
        {
            var (request, response) = recorded[i];
            var passed = expected[i] switch
            {
                string url => request.Url == url,
                Func<ClientRequest, ClientResponse?, bool> both => both(request, response),
                Func<ClientRequest, bool> one => one(request),
                _ => throw new ArgumentException("AssertSentInOrder takes URLs and callbacks.", nameof(expected)),
            };
            Check.That(passed, $"An expected request (#{i + 1}) was not recorded.");
        }
    }

    /// <summary><c>assertSequencesAreEmpty()</c>.</summary>
    public void AssertSequencesAreEmpty()
    {
        ResponseSequence[] sequences;
        lock (_gate)
            sequences = [.. _sequences];
        foreach (var sequence in sequences)
            Check.That(sequence.IsEmpty(), "Not all response sequences are empty.");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (FakeSlots.Gate)
        {
            if (ReferenceEquals(_factory.Fake, this))
                _factory.Fake = LivePrevious();
        }
    }

    private IHttpFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is HttpFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }
}

/// <summary>Laravel's <c>Str::is</c>: <c>*</c> matches any run of characters but a newline; case-sensitive.</summary>
internal static class Wildcard
{
    public static bool Matches(string pattern, string value)
    {
        if (pattern == value)
            return true;
        return Match(pattern.AsSpan(), value.AsSpan());
    }

    private static bool Match(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value)
    {
        int p = 0, v = 0, star = -1, mark = 0;
        while (v < value.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = v;
            }
            else if (p < pattern.Length && pattern[p] == value[v])
            {
                p++;
                v++;
            }
            else if (star >= 0 && value[mark] != '\n')
            {
                p = star + 1;
                v = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
