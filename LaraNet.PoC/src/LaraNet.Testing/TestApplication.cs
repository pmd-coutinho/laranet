using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using LaraNet.Testing.Auth;
using LaraNet.Testing.Http;
using LaraNet.Testing.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using MediaType = System.Net.Http.Headers.MediaTypeHeaderValue;

namespace LaraNet.Testing;

/// <summary>Options for <see cref="TestApplication.Create"/>.</summary>
public sealed class TestApplicationOptions
{
    /// <summary>
    /// The clock that replaces the application's <see cref="TimeProvider"/>, for <c>TravelTo</c> and <c>FreezeTime</c>.
    /// A new <see cref="TestClock"/> on the real time by default. Set <see cref="ReplaceTimeProvider"/> to false to keep
    /// the application's own.
    /// </summary>
    public TestClock Clock { get; set; } = new();

    /// <summary>True (the default) to register <see cref="Clock"/> as the application's <see cref="TimeProvider"/>.</summary>
    public bool ReplaceTimeProvider { get; set; } = true;

    /// <summary>
    /// How <c>ActingAs</c> signs a user in. Null (the default) chooses by the application: with
    /// <c>services.AddAuth(...)</c>, <see cref="GuardActingAsDriver"/> sets the user on M17's guard, as Laravel's
    /// <c>actingAs</c> does; without it, <see cref="SessionActingAsDriver"/> stores the user's ID in the session as M9's
    /// <c>request.Login</c> does.
    /// </summary>
    public IActingAsDriver? ActingAsDriver { get; set; }

    /// <summary>The user's ID for <c>ActingAs(user)</c> without an ID (Laravel's <c>getAuthIdentifier()</c>).</summary>
    public Func<object, string?>? UserId { get; set; }

    /// <summary>The <c>Host</c> header of every request (Laravel's test requests go to <c>localhost</c>).</summary>
    public string Host { get; set; } = "localhost";

    /// <summary>Where <c>Dump()</c> writes. Standard output by default.</summary>
    public TextWriter? DumpWriter { get; set; }
}

/// <summary>
/// A LaraNet application under test, Laravel's feature-test <c>TestCase</c>: <c>GetAsync</c>, <c>PostAsync</c>,
/// <c>PostJsonAsync</c> and the rest send requests through the application's real kernel and middleware, in process
/// and with no socket, and return a <see cref="TestResponse"/> to assert on.
/// </summary>
/// <remarks>
/// <para>Like Laravel's test case, the state methods (<c>WithHeader</c>, <c>ActingAs</c>, <c>WithoutMiddleware</c>,
/// <c>WithSession</c>) change this object and return it, and apply to every later request.</para>
/// <para>Cookies the application sets are kept and sent back, as a browser does, so the session carries over from one
/// request to the next (in Laravel the session store object carries it). They expire on the test clock, so travelling
/// past a session's lifetime ends it, as Laravel's array session driver does. Before a POST, PUT, PATCH or DELETE to a web
/// route, the client sends the session's CSRF token in <c>X-CSRF-TOKEN</c>, unless the request already has one:
/// Laravel skips its CSRF check while running tests, and this passes the real one instead. Call
/// <see cref="WithoutAutomaticCsrfToken"/> to test the 419.</para>
/// <para>One instance is one test's browser and application. Instances are independent, so tests that run in parallel
/// each create their own.</para>
/// </remarks>
public sealed partial class TestApplication : IAsyncDisposable
{
    internal const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    private readonly bool _ownsApplication;
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _cookieExpiry = new(StringComparer.Ordinal);
    private readonly HashSet<Type> _skippedMiddleware = [];
    private readonly TestClock? _clock;
    private bool _skipAllMiddleware;
    private bool _followRedirects;
    private bool _automaticCsrf = true;
    private Dictionary<string, string>? _pendingSession;
    private ActingAs? _actingAs;
    private bool _actingAsApplied;

    private TestApplication(Application application, bool ownsApplication, TestClock? clock, TestApplicationOptions options)
    {
        Application = application;
        _ownsApplication = ownsApplication;
        _clock = clock;
        Options = options;
        Sessions = new SessionAccess(application.Services, Cookies);
        LaraNet.Testing.Fakes.Seams.SwitchOn("TestApplication");
    }

    /// <summary>
    /// Builds the application from <paramref name="builder"/> for a test: registers the <see cref="TestClock"/> as its
    /// <see cref="TimeProvider"/> (unless <see cref="TestApplicationOptions.ReplaceTimeProvider"/> is false), then calls
    /// <c>Build()</c>. The application is disposed with this object.
    /// </summary>
    public static TestApplication Create(ApplicationBuilder builder, Action<TestApplicationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new TestApplicationOptions();
        configure?.Invoke(options);
        var clock = options.ReplaceTimeProvider ? options.Clock : null;
        if (clock is not null)
            builder.WithServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        LaraNet.Testing.Fakes.Seams.SwitchOn("TestApplication");
        return new TestApplication(builder.Build(), ownsApplication: true, clock, options);
    }

    /// <summary>
    /// Tests an application that is already built. Time travel works only if the application's
    /// <see cref="TimeProvider"/> is a <see cref="TestClock"/>. The application is not disposed with this object.
    /// </summary>
    public static TestApplication For(Application application, Action<TestApplicationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        var options = new TestApplicationOptions();
        configure?.Invoke(options);
        return new TestApplication(application, ownsApplication: false, application.Services.GetService<TimeProvider>() as TestClock, options);
    }

    /// <summary>The application under test.</summary>
    public Application Application { get; }

    /// <summary>The application's services (Laravel's <c>$this-&gt;app</c>).</summary>
    public IServiceProvider Services => Application.Services;

    /// <summary>The options this test application was created with.</summary>
    public TestApplicationOptions Options { get; }

    /// <summary>The cookies the next request sends: the ones the application set, and the ones added with <c>WithCookie</c>.</summary>
    public IDictionary<string, string> Cookies => _cookies;

    internal SessionAccess Sessions { get; }

    /// <summary>The application's clock, for time travel. Throws when the application does not use a <see cref="TestClock"/>.</summary>
    public TestClock Clock => _clock ?? throw new InvalidOperationException(
        "This application does not use a TestClock: build it with TestApplication.Create(builder), or register a TestClock as its TimeProvider.");

    /// <summary>The user <c>ActingAs</c> set, while the application keeps them signed in.</summary>
    public ActingAs? ActingAsUser => _actingAs;

    // ---------------------------------------------------------------- state: headers, cookies, session

    /// <summary>Adds headers to every later request (Laravel's <c>withHeaders</c>).</summary>
    public TestApplication WithHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        foreach (var (name, value) in headers)
            _headers[name] = value;
        return this;
    }

    /// <summary>Adds a header to every later request (Laravel's <c>withHeader</c>).</summary>
    public TestApplication WithHeader(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _headers[name] = value;
        return this;
    }

    /// <summary>Removes a header added with <see cref="WithHeader"/> (Laravel's <c>withoutHeader</c>).</summary>
    public TestApplication WithoutHeader(string name)
    {
        _headers.Remove(name);
        return this;
    }

    /// <summary>
    /// Sends <c>Referer: {url}</c> with every later request, the page a form was on (Laravel's <c>from</c>), so
    /// <c>Redirect.Back</c> goes there. A path is made absolute on <see cref="TestApplicationOptions.Host"/>.
    /// </summary>
    public TestApplication From(string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        return WithHeader("Referer", Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"
            ? url
            : $"http://{Options.Host}{(url.StartsWith('/') ? url : "/" + url)}");
    }

    /// <summary>
    /// Makes later requests Inertia visits, as the Inertia client sends them: <c>X-Inertia: true</c>,
    /// <c>X-Requested-With: XMLHttpRequest</c> and, when given, <c>X-Inertia-Version</c>. A LaraNet addition: Laravel's
    /// tests set these headers by hand.
    /// </summary>
    public TestApplication WithInertia(string? version = null)
    {
        WithHeader("X-Inertia", "true").WithHeader("X-Requested-With", "XMLHttpRequest");
        return version is null ? WithoutHeader("X-Inertia-Version") : WithHeader("X-Inertia-Version", version);
    }

    /// <summary>Stops sending the Inertia visit headers.</summary>
    public TestApplication WithoutInertia()
        => WithoutHeader("X-Inertia").WithoutHeader("X-Requested-With").WithoutHeader("X-Inertia-Version");

    /// <summary>Sends <c>Authorization: Bearer {token}</c> (Laravel's <c>withToken</c>).</summary>
    public TestApplication WithToken(string token, string type = "Bearer") => WithHeader("Authorization", $"{type} {token}");

    /// <summary>Stops sending the <c>Authorization</c> header (Laravel's <c>withoutToken</c>).</summary>
    public TestApplication WithoutToken() => WithoutHeader("Authorization");

    /// <summary>Sends HTTP Basic credentials (Laravel's <c>withBasicAuth</c>).</summary>
    public TestApplication WithBasicAuth(string username, string password)
        => WithToken(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")), "Basic");

    /// <summary>
    /// Sends a cookie, encrypted for <paramref name="name"/> as the application's own cookies are (Laravel's
    /// <c>withCookie</c>). Without <c>services.AddWeb()</c> there is no cookie key, so the value is sent as it is.
    /// </summary>
    public TestApplication WithCookie(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _cookies[name] = Services.GetService<CookieProtector>() is { } protector ? protector.Encrypt(name, value) : value;
        _cookieExpiry.Remove(name);
        return this;
    }

    /// <summary>Sends cookies, each encrypted (Laravel's <c>withCookies</c>).</summary>
    public TestApplication WithCookies(IEnumerable<KeyValuePair<string, string>> cookies)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        foreach (var (name, value) in cookies)
            WithCookie(name, value);
        return this;
    }

    /// <summary>Sends a cookie as it is, not encrypted (Laravel's <c>withUnencryptedCookie</c>).</summary>
    public TestApplication WithUnencryptedCookie(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _cookies[name] = value;
        _cookieExpiry.Remove(name);
        return this;
    }

    /// <summary>Forgets every cookie, so the next request starts a new session, as a new browser would.</summary>
    public TestApplication WithoutCookies()
    {
        _cookies.Clear();
        _cookieExpiry.Clear();
        return this;
    }

    /// <summary>
    /// Puts values in the session before the next request (Laravel's <c>withSession</c>): the session the cookies
    /// carry, or a new one.
    /// </summary>
    public TestApplication WithSession(IEnumerable<KeyValuePair<string, string>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _pendingSession ??= new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
            _pendingSession[key] = value;
        return this;
    }

    /// <summary>Stops sending the session's CSRF token automatically, to test the 419.</summary>
    public TestApplication WithoutAutomaticCsrfToken()
    {
        _automaticCsrf = false;
        return this;
    }

    /// <summary>Sends the session's CSRF token automatically again (the default).</summary>
    public TestApplication WithAutomaticCsrfToken()
    {
        _automaticCsrf = true;
        return this;
    }

    // ---------------------------------------------------------------- state: authentication

    /// <summary>
    /// Runs later requests as <paramref name="user"/> on <paramref name="guard"/> (Laravel's <c>actingAs($user, $guard)</c>;
    /// null is the default guard). With <c>services.AddAuth(...)</c> the user is set on the guard
    /// (<see cref="GuardActingAsDriver"/>) and an undefined guard throws, as <c>Auth::guard</c> does. Without it, the
    /// user signs in through M9's session login (<see cref="SessionActingAsDriver"/>), where <paramref name="id"/> is
    /// what the application's <c>ISessionUserProvider</c> looks the user up by; leave it out when
    /// <see cref="TestApplicationOptions.UserId"/> can tell.
    /// </summary>
    public TestApplication ActingAs(object user, string? guard = null, string? id = null) => ActingAs(user, guard, id, null);

    internal TestApplication ActingAs(object user, string? guard, string? id, LaraNet.Core.Auth.IAccessToken? token)
    {
        ArgumentNullException.ThrowIfNull(user);
        var actingAs = new ActingAs(user, id ?? Options.UserId?.Invoke(user), guard, token);
        if (ActingAsDriver is GuardActingAsDriver)
            GuardActingAsDriver.RaiseAuthenticated(this, actingAs);
        else if (token is not null)
            throw new InvalidOperationException("Sanctum.ActingAs needs services.AddAuth(...) with a sanctum guard, or TestApplicationOptions.ActingAsDriver set to a GuardActingAsDriver.");
        _actingAs = actingAs;
        _actingAsApplied = false;
        return this;
    }

    /// <summary>Laravel's <c>be</c>, the same as <see cref="ActingAs(object, string?, string?)"/>.</summary>
    public TestApplication Be(object user, string? guard = null, string? id = null) => ActingAs(user, guard, id);

    /// <summary>The <c>ActingAs</c> driver: the one in the options, else the one for this application (see <see cref="TestApplicationOptions.ActingAsDriver"/>).</summary>
    internal IActingAsDriver ActingAsDriver => _actingAsDriver ??= Options.ActingAsDriver
        ?? (Services.GetService<LaraNet.Core.Auth.AuthOptions>() is not null ? new GuardActingAsDriver() : new SessionActingAsDriver());

    private IActingAsDriver? _actingAsDriver;

    // ---------------------------------------------------------------- state: middleware

    /// <summary>
    /// Skips every middleware for later requests (Laravel's <c>withoutMiddleware()</c>): global, group, route and
    /// attribute middleware, including the web group's session and CSRF middleware.
    /// </summary>
    public TestApplication WithoutMiddleware()
    {
        _skipAllMiddleware = true;
        return this;
    }

    /// <summary>
    /// Skips the given middleware types for later requests (Laravel's <c>withoutMiddleware([...])</c>). Middleware added
    /// with a hand-written factory has no type the client can see; skip it with <see cref="WithoutMiddleware()"/>.
    /// </summary>
    public TestApplication WithoutMiddleware(params Type[] middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        foreach (var type in middleware)
        {
            if (!typeof(IMiddleware).IsAssignableFrom(type))
                throw new ArgumentException($"{type.Name} is not an IMiddleware.", nameof(middleware));
            _skippedMiddleware.Add(type);
        }
        return this;
    }

    /// <summary>Skips <typeparamref name="TMiddleware"/> for later requests.</summary>
    public TestApplication WithoutMiddleware<TMiddleware>() where TMiddleware : IMiddleware => WithoutMiddleware(typeof(TMiddleware));

    /// <summary>Runs all middleware again (Laravel's <c>withMiddleware()</c>).</summary>
    public TestApplication WithMiddleware()
    {
        _skipAllMiddleware = false;
        _skippedMiddleware.Clear();
        return this;
    }

    /// <summary>Runs the given middleware types again.</summary>
    public TestApplication WithMiddleware(params Type[] middleware)
    {
        foreach (var type in middleware)
            _skippedMiddleware.Remove(type);
        return this;
    }

    // ---------------------------------------------------------------- state: redirects

    /// <summary>
    /// Follows the redirects of the next request, up to ten, and returns the last response (Laravel's
    /// <c>followingRedirects()</c>). 301, 302 and 303 are followed with GET; 307 and 308 repeat the method and body.
    /// </summary>
    public TestApplication FollowingRedirects()
    {
        _followRedirects = true;
        return this;
    }

    // ---------------------------------------------------------------- time

    /// <summary>Freezes time at <paramref name="moment"/> (Laravel's <c>travelTo</c>).</summary>
    public TestApplication TravelTo(DateTimeOffset moment)
    {
        Clock.TravelTo(moment);
        return this;
    }

    /// <summary>Freezes time at <paramref name="moment"/> while <paramref name="callback"/> runs, then travels back.</summary>
    public async Task TravelTo(DateTimeOffset moment, Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var previous = Clock.Frozen;
        Clock.TravelTo(moment);
        try
        {
            await callback().ConfigureAwait(false);
        }
        finally
        {
            Clock.Restore(previous);
        }
    }

    /// <summary>Laravel's <c>travel(5)</c>: follow it with the unit, <c>Travel(5).Days()</c>.</summary>
    public TravelAmount Travel(int value) => new(Clock, value);

    /// <summary>Moves time by <paramref name="by"/> and freezes it there.</summary>
    public TestApplication Travel(TimeSpan by)
    {
        Clock.Travel(by);
        return this;
    }

    /// <summary>Returns to the real time (Laravel's <c>travelBack</c>).</summary>
    public TestApplication TravelBack()
    {
        Clock.TravelBack();
        return this;
    }

    /// <summary>Freezes time now (Laravel's <c>freezeTime</c>), and returns the frozen moment.</summary>
    public DateTimeOffset FreezeTime() => Clock.FreezeTime();

    /// <summary>Freezes time at the start of the current second (Laravel's <c>freezeSecond</c>).</summary>
    public DateTimeOffset FreezeSecond() => Clock.FreezeSecond();

    // ---------------------------------------------------------------- requests

    /// <summary>A GET request (Laravel's <c>get</c>).</summary>
    public Task<TestResponse> GetAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("GET", uri, null, headers, ct);

    /// <summary>A GET request that asks for JSON (Laravel's <c>getJson</c>).</summary>
    public Task<TestResponse> GetJsonAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("GET", uri, null, headers, ct);

    /// <summary>A HEAD request.</summary>
    public Task<TestResponse> HeadAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("HEAD", uri, null, headers, ct);

    /// <summary>A POST of form fields, <c>application/x-www-form-urlencoded</c> (Laravel's <c>post</c>).</summary>
    public Task<TestResponse> PostAsync(string uri, IEnumerable<KeyValuePair<string, string>>? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("POST", uri, Form(data), headers, ct);

    /// <summary>A PUT of form fields (Laravel's <c>put</c>).</summary>
    public Task<TestResponse> PutAsync(string uri, IEnumerable<KeyValuePair<string, string>>? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("PUT", uri, Form(data), headers, ct);

    /// <summary>A PATCH of form fields (Laravel's <c>patch</c>).</summary>
    public Task<TestResponse> PatchAsync(string uri, IEnumerable<KeyValuePair<string, string>>? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("PATCH", uri, Form(data), headers, ct);

    /// <summary>A DELETE, with form fields when given (Laravel's <c>delete</c>).</summary>
    public Task<TestResponse> DeleteAsync(string uri, IEnumerable<KeyValuePair<string, string>>? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("DELETE", uri, data is null ? null : Form(data), headers, ct);

    /// <summary>An OPTIONS request (Laravel's <c>options</c>).</summary>
    public Task<TestResponse> OptionsAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("OPTIONS", uri, null, headers, ct);

    /// <summary>
    /// A POST of form fields and files, <c>multipart/form-data</c> (Laravel's <c>post</c> with an <c>UploadedFile</c> in
    /// the data). A separate name, so a collection expression for the fields is never ambiguous.
    /// </summary>
    public Task<TestResponse> PostMultipartAsync(string uri, IEnumerable<KeyValuePair<string, string>>? data, IEnumerable<TestFile> files, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("POST", uri, Multipart(data, files), headers, ct);

    /// <summary>A POST of JSON, with <c>Accept: application/json</c> (Laravel's <c>postJson</c>).</summary>
    public Task<TestResponse> PostJsonAsync(string uri, JsonNode? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("POST", uri, data, headers, ct);

    /// <summary>A PUT of JSON (Laravel's <c>putJson</c>).</summary>
    public Task<TestResponse> PutJsonAsync(string uri, JsonNode? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("PUT", uri, data, headers, ct);

    /// <summary>A PATCH of JSON (Laravel's <c>patchJson</c>).</summary>
    public Task<TestResponse> PatchJsonAsync(string uri, JsonNode? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("PATCH", uri, data, headers, ct);

    /// <summary>A DELETE with JSON (Laravel's <c>deleteJson</c>).</summary>
    public Task<TestResponse> DeleteJsonAsync(string uri, JsonNode? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("DELETE", uri, data, headers, ct);

    /// <summary>An OPTIONS request that asks for JSON (Laravel's <c>optionsJson</c>).</summary>
    public Task<TestResponse> OptionsJsonAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => JsonAsync("OPTIONS", uri, null, headers, ct);

    /// <summary>A POST of a typed body serialized with source-generated metadata (AOT-safe).</summary>
    public Task<TestResponse> PostJsonAsync<T>(string uri, T data, JsonTypeInfo<T> typeInfo, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("POST", uri, JsonBody(JsonSerializer.SerializeToUtf8Bytes(data, typeInfo)), JsonHeaders(headers), ct);

    /// <summary>A POST of any object as JSON, serialized by reflection (Laravel's <c>postJson($uri, [...])</c>).</summary>
    [RequiresUnreferencedCode("Reflection-based JSON. Pass a JsonNode or a JsonTypeInfo for trimmed or Native AOT test apps.")]
    [RequiresDynamicCode("Reflection-based JSON. Pass a JsonNode or a JsonTypeInfo for trimmed or Native AOT test apps.")]
    public Task<TestResponse> PostJsonAsync(string uri, object data, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
        => CallAsync("POST", uri, JsonBody(JsonSerializer.SerializeToUtf8Bytes(data, data.GetType(), JsonOptions)), JsonHeaders(headers), ct);

    /// <summary>A request with a JSON body and <c>Accept: application/json</c> (Laravel's <c>json</c>).</summary>
    public Task<TestResponse> JsonAsync(string method, string uri, JsonNode? data = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
    {
        var content = data is null && method is "GET" or "HEAD" or "OPTIONS"
            ? null
            : JsonBody(Encoding.UTF8.GetBytes(data?.ToJsonString() ?? "{}"));
        return CallAsync(method, uri, content, JsonHeaders(headers), ct);
    }

    /// <summary>Sends any request message, for bodies the helpers do not build. Its headers and content are sent as they are.</summary>
    public async Task<TestResponse> SendAsync(HttpRequestMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in message.Headers)
            headers.Add(new(name, string.Join(name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ", values)));
        var uri = message.RequestUri is null ? "/" : message.RequestUri.IsAbsoluteUri ? message.RequestUri.PathAndQuery : message.RequestUri.OriginalString;
        return await CallAsync(message.Method.Method, uri, message.Content, headers, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request (Laravel's <c>call</c>). <paramref name="content"/> is sent with its own headers
    /// (<c>Content-Type</c>); <paramref name="headers"/> are added after the ones from <c>WithHeader</c>.
    /// </summary>
    public async Task<TestResponse> CallAsync(string method, string uri, HttpContent? content = null, IEnumerable<KeyValuePair<string, string>>? headers = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(uri);
        var body = content is null ? [] : await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var contentHeaders = new List<KeyValuePair<string, string>>();
        if (content is not null)
        {
            foreach (var (name, values) in content.Headers)
            {
                if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    contentHeaders.Add(new(name, string.Join(", ", values)));
            }
        }

        var follow = _followRedirects;
        _followRedirects = false;
        var response = await SendOnceAsync(method.ToUpperInvariant(), uri, body, contentHeaders, headers, ct).ConfigureAwait(false);
        if (!follow)
            return response;
        // Laravel follows without a limit, so a redirect loop never ends there; LaraNet stops after MaxRedirects hops
        // and fails with the chain, rather than return the last redirect as if it were the answer.
        var chain = new List<string> { response.Uri };
        while (response.IsRedirect && response.Location is { } location)
        {
            if (chain.Count > MaxRedirects)
                throw new AssertionFailedException($"Stopped following redirects after {MaxRedirects} hops: {string.Join(" → ", chain)} → {location}");
            response = response.StatusCode is 307 or 308
                ? await SendOnceAsync(method.ToUpperInvariant(), location, body, contentHeaders, headers, ct).ConfigureAwait(false)
                : await SendOnceAsync("GET", location, [], [], headers, ct).ConfigureAwait(false);
            chain.Add(response.Uri);
        }
        return response;
    }

    /// <summary>The last request this client sent, as it went to the transport (for the parity tests).</summary>
    internal InProcessTransport.Outgoing? LastSent { get; private set; }

    /// <summary>How many redirects <see cref="FollowingRedirects"/> follows before it fails.</summary>
    public const int MaxRedirects = 10;

    private async Task<TestResponse> SendOnceAsync(
        string method,
        string uri,
        byte[] body,
        IReadOnlyList<KeyValuePair<string, string>> contentHeaders,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders,
        CancellationToken ct)
    {
        var target = Target(uri);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Host"] = Options.Host,
            ["Accept"] = BrowserAccept,
            ["User-Agent"] = "LaraNet.Testing",
        };
        foreach (var (name, value) in _headers)
            headers[name] = value;
        if (extraHeaders is not null)
        {
            foreach (var (name, value) in extraHeaders)
            {
                if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    MergeCookieHeader(value);
                else
                    headers[name] = value;
            }
        }
        foreach (var (name, value) in contentHeaders)
            headers[name] = value;

        ExpireCookies();
        await ApplySessionStateAsync(ct).ConfigureAwait(false);
        if (_automaticCsrf && NeedsCsrfToken(method, target, headers, body) && Sessions.Available)
        {
            var (state, _) = await Sessions.EnsureAsync(ct).ConfigureAwait(false);
            headers["X-CSRF-TOKEN"] = state.Data[Session.TokenKey];
        }

        var sentCookies = new Dictionary<string, string>(_cookies, StringComparer.Ordinal);
        if (sentCookies.Count > 0)
            headers["Cookie"] = string.Join("; ", sentCookies.Select(static c => $"{c.Key}={c.Value}"));

        var views = new List<Template>();
        var outgoing = new InProcessTransport.Outgoing(method, target, headers.ToList(), body);
        LastSent = outgoing;
        var actingAs = _actingAs;
        var exchange = await InProcessTransport.SendAsync(Application.Kernel, outgoing, request =>
        {
            if (_skipAllMiddleware || _skippedMiddleware.Count > 0)
            {
                var all = _skipAllMiddleware;
                var skipped = _skippedMiddleware.ToHashSet();
                request.SetItem(TestingHooks.MiddlewareFilterKey, new Func<Type?, bool>(type => all || (type is not null && skipped.Contains(type))));
            }
            request.SetItem(TestingHooks.ViewRecorderKey, new Action<Template>(views.Add));
            if (actingAs is not null)
                ActingAsDriver.Prepare(request, actingAs);
        }, ct).ConfigureAwait(false);

        ApplySetCookies(exchange.Headers);
        CheckActingAs(exchange.Request, actingAs);
        // The session the response saved; when it saved none (an API route), the test's session, the one the cookie jar
        // carries, as Laravel's session assertions read the test's $this->app['session.store'].
        var session = await Sessions.SnapshotAsync(exchange.Headers, ct).ConfigureAwait(false)
            ?? await Sessions.CurrentAsync(ct).ConfigureAwait(false);
        return new TestResponse(this, method, target, exchange, views, session);
    }

    /// <summary>Applies <c>WithSession</c> values and an <c>ActingAs</c> user to the session before a request.</summary>
    private async Task ApplySessionStateAsync(CancellationToken ct)
    {
        if (_pendingSession is { } values)
        {
            _pendingSession = null;
            if (!Sessions.Available)
                throw new InvalidOperationException("WithSession needs a web application: call services.AddWeb().");
            await Sessions.UpdateAsync(state =>
            {
                foreach (var (key, value) in values)
                    state.Data[key] = value;
            }, ct).ConfigureAwait(false);
        }

        if (_actingAs is { } actingAs && !_actingAsApplied)
        {
            await ActingAsDriver.SignInAsync(this, actingAs, ct).ConfigureAwait(false);
            _actingAsApplied = true;
        }
    }

    /// <summary>
    /// After a response: when the application signed the <c>ActingAs</c> user out (or another user in), stops acting as
    /// them, as Laravel's guard forgets its user on logout.
    /// </summary>
    private void CheckActingAs(Request request, ActingAs? sent)
    {
        if (sent is not null && ReferenceEquals(sent, _actingAs) && !ActingAsDriver.IsStillSignedIn(request, sent))
            _actingAs = null;
    }

    private bool NeedsCsrfToken(string method, string target, Dictionary<string, string> headers, byte[] body)
    {
        if (method is "GET" or "HEAD" or "OPTIONS" or "TRACE")
            return false;
        if (headers.ContainsKey("X-CSRF-TOKEN") || headers.ContainsKey("X-XSRF-TOKEN"))
            return false;
        var path = InProcessTransport.DecodePath(InProcessTransport.SplitTarget(target).Path);
        var router = Application.Router;
        if (!(router.Match(method, path) is { IsMatch: true } match && match.Endpoint!.IsWeb) &&
            !(method == "POST" && (router.Match("PUT", path).Endpoint?.IsWeb == true || router.Match("PATCH", path).Endpoint?.IsWeb == true || router.Match("DELETE", path).Endpoint?.IsWeb == true)))
            return false;
        // A form that carries its own _token keeps it.
        if (headers.TryGetValue("Content-Type", out var type) && type.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            var form = Encoding.UTF8.GetString(body);
            if (form.Split('&').Any(static pair => pair.StartsWith("_token=", StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    private void ApplySetCookies(IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) || !SetCookieHeaderValue.TryParse(value, out var cookie))
                continue;
            var cookieName = cookie.Name.Value!;
            // As a browser: Max-Age wins over Expires, and both count on the test clock, so time travel expires cookies.
            var now = Now;
            DateTimeOffset? expiresAt = cookie.MaxAge is { } maxAge ? now + maxAge : cookie.Expires;
            if (cookie.Value.Length == 0 || expiresAt <= now)
            {
                _cookies.Remove(cookieName);
                _cookieExpiry.Remove(cookieName);
                continue;
            }
            _cookies[cookieName] = cookie.Value.Value!;
            if (expiresAt is { } at)
                _cookieExpiry[cookieName] = at;
            else
                _cookieExpiry.Remove(cookieName);
        }
    }

    /// <summary>The test clock's time, or the machine's when the application has no test clock.</summary>
    internal DateTimeOffset Now => (_clock ?? TimeProvider.System).GetUtcNow();

    /// <summary>Drops the cookies whose Max-Age or Expires has passed on the test clock, before a request.</summary>
    private void ExpireCookies()
    {
        if (_cookieExpiry.Count == 0)
            return;
        var now = Now;
        foreach (var (name, at) in _cookieExpiry.ToList())
        {
            if (at <= now)
            {
                _cookies.Remove(name);
                _cookieExpiry.Remove(name);
            }
        }
    }

    private void MergeCookieHeader(string header)
    {
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
                _cookies[part[..eq]] = part[(eq + 1)..];
        }
    }

    /// <summary>
    /// The request target a browser or <see cref="HttpClient"/> sends for <paramref name="uri"/> (review N1), through
    /// <see cref="Uri"/> as <c>HttpClient</c> does: the <c>#fragment</c> is dropped, spaces, non-ASCII text and the
    /// characters <c>" &lt; &gt; \ ^ ` { | }</c> are percent-encoded, and dot segments are removed. Laravel's test client
    /// also ignores the fragment, and gives the app the same decoded path and query. A target that is still one Kestrel
    /// refuses, such as one over 8 KB, makes the request throw.
    /// </summary>
    internal static string Target(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
            return absolute.PathAndQuery;
        var relative = uri.StartsWith('/') ? uri : "/" + uri;
        // Appended to an origin, never resolved against one, so "//x" stays a path and is not read as a host.
        return Uri.TryCreate("http://localhost" + relative, UriKind.Absolute, out var resolved) ? resolved.PathAndQuery : relative;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static FormUrlEncodedContent Form(IEnumerable<KeyValuePair<string, string>>? data)
        => new(data ?? []);

    private static MultipartFormDataContent Multipart(IEnumerable<KeyValuePair<string, string>>? data, IEnumerable<TestFile> files)
    {
        var content = new MultipartFormDataContent();
        foreach (var (name, value) in data ?? [])
            content.Add(new StringContent(value, Encoding.UTF8), name);
        foreach (var file in files)
        {
            var part = new ByteArrayContent(file.Content);
            part.Headers.ContentType = MediaType.Parse(file.ContentType);
            content.Add(part, file.Field, file.Name);
        }
        return content;
    }

    private static ByteArrayContent JsonBody(byte[] json)
    {
        var content = new ByteArrayContent(json);
        content.Headers.ContentType = new MediaType("application/json");
        return content;
    }

    private static List<KeyValuePair<string, string>> JsonHeaders(IEnumerable<KeyValuePair<string, string>>? headers)
    {
        var list = new List<KeyValuePair<string, string>> { new("Accept", "application/json") };
        if (headers is not null)
            list.AddRange(headers);
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        DisposeFakes();
        if (_ownsApplication)
            await Application.DisposeAsync().ConfigureAwait(false);
    }
}
