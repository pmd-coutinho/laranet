using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Inertia;

/// <summary>
/// The Inertia v3 server adapter: Laravel's <c>Inertia</c> facade. <c>Render</c>
/// returns the page as JSON for an Inertia visit and as the root view for a first visit; the prop factories build
/// deferred, optional, merge, once, always and scroll props.
/// </summary>
/// <example><code>
/// [Get("/posts")]
/// public ValueTask&lt;Response&gt; Index(Request request) => Inertia.Render(request, new PostsIndexPage { ... });
/// </code></example>
public static partial class Inertia
{
    // ---------------------------------------------------------------- rendering

    /// <summary>Renders a typed page model (<see cref="InertiaPageAttribute"/>).</summary>
    public static ValueTask<Response> Render(Request request, IInertiaPage page, int statusCode = 200, IReadOnlyDictionary<string, object?>? viewData = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        var props = new InertiaProps();
        page.AddInertiaProps(props);
        return Render(request, page.InertiaComponent, props, statusCode, viewData);
    }

    /// <summary>
    /// Renders <paramref name="component"/> with <paramref name="props"/> and the shared props: JSON with
    /// <c>X-Inertia: true</c> for an Inertia visit, the root view otherwise (Laravel's <c>Inertia::render()</c>).
    /// </summary>
    public static async ValueTask<Response> Render(
        Request request,
        string component,
        InertiaProps? props = null,
        int statusCode = 200,
        IReadOnlyDictionary<string, object?>? viewData = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(component);
        var page = await BuildPageAsync(request, component, props ?? new InertiaProps()).ConfigureAwait(false);

        if (request.IsInertia())
        {
            return Response.Utf8(page.Utf8Json, "application/json", statusCode)
                .WithHeader(InertiaHeaders.Inertia, "true");
        }

        var state = InertiaRequestState.GetOrCreate(request);
        state.Page = page;
        var services = request.Services;
        if (services?.GetService<IInertiaSsrGateway>() is { } gateway)
            state.Ssr = await gateway.DispatchAsync(page, request, request.Aborted).ConfigureAwait(false);

        var rootView = state.RootView ?? Options(request).RootView
            ?? throw new InvalidOperationException(
                "Inertia needs a root view for first visits: set InertiaOptions.RootView (services.AddInertia(o => o.RootView = (request, model) => Views_App.Render(request, model))) or override HandleInertiaRequests.RootView.");
        var response = rootView(request, new InertiaRootModel(page, viewData ?? EmptyViewData));
        return statusCode == response.StatusCode ? response : response.WithStatus(statusCode);
    }

    /// <summary>
    /// Builds the page object for this request without writing a response: the one code path both the JSON
    /// response and the root view use.
    /// </summary>
    public static async ValueTask<InertiaPage> BuildPageAsync(Request request, string component, InertiaProps props)
    {
        var options = Options(request);
        var state = InertiaRequestState.Get(request);
        var session = request.IsWeb() ? request.Session() : null;
        var clearHistory = session?.Pull(InertiaSessionKeys.ClearHistory) is not null;
        var preserveFragment = session?.Pull(InertiaSessionKeys.PreserveFragment) is not null;

        var logger = request.Services?.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Inertia");
        var resolver = new PropsResolver(request, component, options, logger);
        var resolved = await resolver.ResolveAsync(state?.Shared ?? new InertiaProps(), props).ConfigureAwait(false);

        var url = state?.UrlResolver?.Invoke(request) ?? request.InertiaUrl();
        var version = state?.ResolveVersion() ?? string.Empty;
        var encrypt = state?.EncryptHistory ?? options.EncryptHistory;

        string? flash = null;
        if (session is not null && PullFlashed(session) is { Count: > 0 } pulled)
        {
            flash = pulled.ToJsonString();
            var pulledState = InertiaRequestState.GetOrCreate(request);
            pulledState.PulledFlashJson = MergeObjects(pulledState.PulledFlashJson, pulled).ToJsonString();
        }

        var page = new InertiaPage(
            component, resolved, url, version, resolver.Metadata, encrypt, clearHistory, preserveFragment,
            state?.PreserveBigIntegers ?? options.PreserveBigIntegers, flash, options.JsonOptions);
        if (Views.ViewRenderer.HasObservers)
        {
            var keys = new string[resolved.Items.Count];
            for (var i = 0; i < resolved.Items.Count; i++)
                keys[i] = resolved.Items[i].Key;
            Views.ViewRenderer.NotifyRendered(component, path: null, dataKeys: keys);
        }
        return page;
    }

    /// <summary>
    /// A visit to another site or a non-Inertia page (<c>Inertia::location()</c>): for an Inertia visit, 409 with
    /// <c>X-Inertia-Location</c>, which the client follows with a full page load; otherwise a plain redirect.
    /// </summary>
    public static Response Location(Request request, string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        if (request.IsInertia())
            return Response.Empty(409).WithHeader(InertiaHeaders.Location, url);
        return Redirect.IsLocalUrl(url) ? Response.Redirect(url) : Redirect.Away(url);
    }

    /// <summary>Back to the previous page (<c>Inertia::back()</c>).</summary>
    public static Response Back(Request request, string? fallback = null) => Redirect.Back(request, fallback);

    // ---------------------------------------------------------------- per-request switches

    /// <summary>Shares a prop with every page rendered for this request (<c>Inertia::share()</c>). Dots set nested values.</summary>
    public static void Share<T>(Request request, string key, T value) => InertiaRequestState.GetOrCreate(request).Shared.Add(key, value);

    /// <summary>Shares a closure, resolved only when included.</summary>
    public static void Share<T>(Request request, string key, Func<T> value) => InertiaRequestState.GetOrCreate(request).Shared.Add(key, value);

    /// <summary>
    /// Sends integers beyond ±(2^53 − 1) as <c>{"$bigint": "digits"}</c> in this response (Laravel's
    /// <c>Inertia::render(...)-&gt;preserveBigIntegers()</c>); overrides <see cref="InertiaOptions.PreserveBigIntegers"/>.
    /// </summary>
    public static void PreserveBigIntegers(Request request, bool preserve = true) => InertiaRequestState.GetOrCreate(request).PreserveBigIntegers = preserve;

    /// <summary>Encrypts this response's history state (<c>Inertia::encryptHistory()</c>).</summary>
    public static void EncryptHistory(Request request, bool encrypt = true) => InertiaRequestState.GetOrCreate(request).EncryptHistory = encrypt;

    /// <summary>
    /// Clears the client's encrypted history on the next page this session renders (<c>Inertia::clearHistory()</c>).
    /// Stored in the session, so it survives a redirect.
    /// </summary>
    public static void ClearHistory(Request request) => request.Session().Put(InertiaSessionKeys.ClearHistory, "true");

    /// <summary>Keeps the URL fragment of the original request after the redirect that follows (<c>-&gt;preserveFragment()</c>).</summary>
    public static void PreserveFragment(Request request) => request.Session().Put(InertiaSessionKeys.PreserveFragment, "true");

    /// <summary>Keeps the URL fragment after this redirect: <c>return Redirect.To(...).PreserveFragment(request)</c>.</summary>
    public static Response PreserveFragment(this Response response, Request request)
    {
        PreserveFragment(request);
        return response;
    }

    /// <summary>Renders this request's pages without SSR (<c>Inertia::disableSsr()</c>).</summary>
    public static void DisableSsr(Request request, bool disable = true) => InertiaRequestState.GetOrCreate(request).SsrDisabled = disable;

    // ---------------------------------------------------------------- flash data

    /// <summary>
    /// Flashes a value for the next page's <c>flash</c> field (<c>Inertia::flash()</c>). The client raises
    /// <c>inertia:flash</c> with it and keeps it out of the history state.
    /// </summary>
    public static void Flash<T>(Request request, string key, T value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var session = request.Session();
        var flashed = GetFlashed(session) ?? new JsonObject();
        var options = Options(request).JsonOptions;
        flashed[key] = value is null ? null : JsonSerializer.SerializeToNode(value, options.GetTypeInfo(typeof(T) == typeof(object) ? value.GetType() : typeof(T)));
        session.Flash(InertiaSessionKeys.FlashData, flashed.ToJsonString());
    }

    /// <summary>Flashes a value and returns the response: <c>return Redirect.Back(request).InertiaFlash(request, "toast", "Saved.")</c>.</summary>
    public static Response InertiaFlash<T>(this Response response, Request request, string key, T value)
    {
        Flash(request, key, value);
        return response;
    }

    /// <summary>The flash data waiting for the next page, as JSON, or null.</summary>
    public static JsonObject? GetFlashed(Request request) => request.IsWeb() ? GetFlashed(request.Session()) : null;

    internal static JsonObject? GetFlashed(Session session)
        => session.Get(InertiaSessionKeys.FlashData) is { } json ? JsonNode.Parse(json) as JsonObject : null;

    private static JsonObject? PullFlashed(Session session)
    {
        var flashed = GetFlashed(session);
        if (flashed is not null)
            session.Remove(InertiaSessionKeys.FlashData);
        return flashed;
    }

    internal static JsonObject MergeObjects(string? first, JsonObject? second)
    {
        var merged = first is null ? new JsonObject() : JsonNode.Parse(first) as JsonObject ?? new JsonObject();
        if (second is not null)
        {
            foreach (var (key, value) in second)
                merged[key] = value?.DeepClone();
        }
        return merged;
    }

    // ---------------------------------------------------------------- prop factories

    /// <summary>A closure, resolved only when the prop is included (Laravel's <c>fn () =&gt; ...</c>).</summary>
    public static InertiaProp<T> Lazy<T>(Func<T> callback) => new(InertiaPropKind.Lazy, Wrap(callback));

    public static InertiaProp<T> Lazy<T>(Func<Task<T>> callback) => new(InertiaPropKind.Lazy, Wrap(callback));

    public static InertiaProp<T> Lazy<T>(Func<CancellationToken, Task<T>> callback) => new(InertiaPropKind.Lazy, Wrap(callback));

    /// <summary>Included on every response, even when a partial reload leaves it out (<c>Inertia::always()</c>).</summary>
    public static InertiaProp<T> Always<T>(T value) => new(InertiaPropKind.Always, value);

    public static InertiaProp<T> Always<T>(Func<T> callback) => new(InertiaPropKind.Always, Wrap(callback));

    public static InertiaProp<T> Always<T>(Func<Task<T>> callback) => new(InertiaPropKind.Always, Wrap(callback));

    /// <summary>Sent only when a partial reload asks for it (<c>Inertia::optional()</c>).</summary>
    public static OptionalProp<T> Optional<T>(Func<T> callback) => new(Wrap(callback));

    public static OptionalProp<T> Optional<T>(Func<Task<T>> callback) => new(Wrap(callback));

    public static OptionalProp<T> Optional<T>(Func<CancellationToken, Task<T>> callback) => new(Wrap(callback));

    /// <summary>
    /// Loaded by the client in a follow-up request, one per <paramref name="group"/> (<c>Inertia::defer()</c>). With
    /// <paramref name="rescue"/>, a failure leaves the prop out and lists it in <c>rescuedProps</c> instead of failing the page.
    /// </summary>
    public static DeferProp<T> Defer<T>(Func<T> callback, string group = "default", bool rescue = false) => new(Wrap(callback), group, rescue);

    public static DeferProp<T> Defer<T>(Func<Task<T>> callback, string group = "default", bool rescue = false) => new(Wrap(callback), group, rescue);

    public static DeferProp<T> Defer<T>(Func<CancellationToken, Task<T>> callback, string group = "default", bool rescue = false) => new(Wrap(callback), group, rescue);

    /// <summary>Appended to the client's value on partial reloads (<c>Inertia::merge()</c>).</summary>
    public static InertiaProp<T> Merge<T>(T value) => new(InertiaPropKind.Merge, value) { MergeEnabled = true };

    public static InertiaProp<T> Merge<T>(Func<T> callback) => new(InertiaPropKind.Merge, Wrap(callback)) { MergeEnabled = true };

    public static InertiaProp<T> Merge<T>(Func<Task<T>> callback) => new(InertiaPropKind.Merge, Wrap(callback)) { MergeEnabled = true };

    /// <summary>Deep-merged into the client's value on partial reloads (<c>Inertia::deepMerge()</c>).</summary>
    public static InertiaProp<T> DeepMerge<T>(T value) => Merge(value).DeepMerge();

    public static InertiaProp<T> DeepMerge<T>(Func<T> callback) => Merge(callback).DeepMerge();

    public static InertiaProp<T> DeepMerge<T>(Func<Task<T>> callback) => Merge(callback).DeepMerge();

    /// <summary>Resolved once; the client remembers it across pages until it expires (<c>Inertia::once()</c>).</summary>
    public static InertiaProp<T> Once<T>(Func<T> callback) => new(InertiaPropKind.Once, Wrap(callback)) { OnceEnabled = true };

    public static InertiaProp<T> Once<T>(Func<Task<T>> callback) => new(InertiaPropKind.Once, Wrap(callback)) { OnceEnabled = true };

    /// <summary>
    /// An infinite-scroll page (<c>Inertia::scroll()</c>): merged into the client's list at <paramref name="wrapper"/>,
    /// with <c>scrollProps</c> metadata from the value (<see cref="IInertiaScrollable"/>, such as <see cref="ScrollPage{T}"/>)
    /// or from <paramref name="metadata"/>.
    /// </summary>
    public static InertiaProp<T> Scroll<T>(T value, string wrapper = "data", Func<T, ScrollMetadata>? metadata = null)
        => new(InertiaPropKind.Scroll, value) { MergeEnabled = true, ScrollWrapper = wrapper, ScrollMetadataCallback = metadata };

    public static InertiaProp<T> Scroll<T>(Func<T> callback, string wrapper = "data", Func<T, ScrollMetadata>? metadata = null)
        => new(InertiaPropKind.Scroll, Wrap(callback)) { MergeEnabled = true, ScrollWrapper = wrapper, ScrollMetadataCallback = metadata };

    public static InertiaProp<T> Scroll<T>(Func<Task<T>> callback, string wrapper = "data", Func<T, ScrollMetadata>? metadata = null)
        => new(InertiaPropKind.Scroll, Wrap(callback)) { MergeEnabled = true, ScrollWrapper = wrapper, ScrollMetadataCallback = metadata };

    // ---------------------------------------------------------------- helpers

    private static readonly IReadOnlyDictionary<string, object?> EmptyViewData = new Dictionary<string, object?>();

    internal static InertiaOptions Options(Request request)
        => request.Services?.GetService<InertiaOptions>()
            ?? throw new InvalidOperationException("Inertia is not configured: call services.AddInertia(...).");

    private static Func<CancellationToken, ValueTask<T>> Wrap<T>(Func<T> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return _ => ValueTask.FromResult(callback());
    }

    private static Func<CancellationToken, ValueTask<T>> Wrap<T>(Func<Task<T>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return _ => new ValueTask<T>(callback());
    }

    private static Func<CancellationToken, ValueTask<T>> Wrap<T>(Func<CancellationToken, Task<T>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ct => new ValueTask<T>(callback(ct));
    }
}
