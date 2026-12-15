using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Nodes;
using LaraNet.Core.Inertia;
using LaraNet.Core.Views;
using LaraNet.Testing.Inertia;
using LaraNet.Testing.Json;

namespace LaraNet.Testing;

public sealed partial class TestResponse
{
    // ---------------------------------------------------------------- views (M10)

    /// <summary>The view the request rendered (Laravel's <c>original</c>): the first one rendered with <c>request.View</c>.</summary>
    public Template? View => _views.Count > 0 ? _views[0] : null;

    private Template RequireView()
        => View ?? throw new AssertionFailedException("The response is not a view: nothing was rendered with request.View (a view's generated Render(request, model)).");

    /// <summary>Asserts the view's dotted name, <c>pages.posts.index</c> (Laravel's <c>assertViewIs</c>).</summary>
    public TestResponse AssertViewIs(string name)
    {
        var view = RequireView();
        Check.That(view.ViewName == name, $"Failed asserting that the view [{view.ViewName ?? view.GetType().Name}] is [{name}].");
        return this;
    }

    /// <summary>The view's model, typed (Laravel's <c>viewData</c> for a typed model).</summary>
    public TModel ViewModel<TModel>()
    {
        var view = RequireView();
        return view is ViewTemplate<TModel> typed
            ? typed.Model
            : throw new AssertionFailedException($"The view [{view.ViewName}] does not have a {typeof(TModel).Name} model.");
    }

    /// <summary>Asserts that the view's model passes <paramref name="predicate"/> (Laravel's <c>assertViewHas</c> with a closure).</summary>
    public TestResponse AssertViewHas<TModel>(Func<TModel, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var model = ViewModel<TModel>();
        Check.That(predicate(model), $"Failed asserting that the model of the view [{View!.ViewName}] passes the callback.");
        return this;
    }

    /// <summary>
    /// Asserts that the view's model has a member at the dot path <paramref name="key"/> (Laravel's
    /// <c>assertViewHas('key')</c>, where the keys are the model's public properties).
    /// </summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use AssertViewHas<TModel>(predicate) for trimmed or Native AOT tests.")]
    public TestResponse AssertViewHas(string key)
    {
        Check.That(TryViewData(key, out _), $"Failed asserting that the view [{RequireView().ViewName}] has [{key}].");
        return this;
    }

    /// <summary>Asserts that the view's model member at <paramref name="key"/> equals <paramref name="value"/> (Laravel's <c>assertViewHas('key', $value)</c>).</summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use AssertViewHas<TModel>(predicate) for trimmed or Native AOT tests.")]
    public TestResponse AssertViewHas(string key, object? value)
    {
        AssertViewHas(key);
        TryViewData(key, out var actual);
        Check.That(Equals(actual, value), $"Failed asserting that the view's [{key}] is [{value}]: it is [{actual}].");
        return this;
    }

    /// <summary>Asserts that the view's model member at <paramref name="key"/> passes <paramref name="predicate"/>.</summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use AssertViewHas<TModel>(predicate) for trimmed or Native AOT tests.")]
    public TestResponse AssertViewHas(string key, Func<object?, bool> predicate)
    {
        AssertViewHas(key);
        TryViewData(key, out var actual);
        Check.That(predicate(actual), $"Failed asserting that the view's [{key}] passes the callback: it is [{actual}].");
        return this;
    }

    /// <summary>Asserts every key and value (Laravel's <c>assertViewHasAll</c>).</summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use AssertViewHas<TModel>(predicate) for trimmed or Native AOT tests.")]
    public TestResponse AssertViewHasAll(IEnumerable<KeyValuePair<string, object?>> values)
    {
        foreach (var (key, value) in values)
            AssertViewHas(key, value);
        return this;
    }

    /// <summary>
    /// Asserts that the view's model has no member at <paramref name="key"/> (Laravel's <c>assertViewMissing</c>, which
    /// is <c>Arr::has</c>): a member that exists fails even when its value is null. A path through a null member
    /// (<c>Author.Name</c> when <c>Author</c> is null) is missing, as in Laravel.
    /// </summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use AssertViewHas<TModel>(predicate) for trimmed or Native AOT tests.")]
    public TestResponse AssertViewMissing(string key)
    {
        Check.That(!TryViewData(key, out var value), $"Failed asserting that the view does not have [{key}]: it has it, with the value [{value ?? "null"}].");
        return this;
    }

    /// <summary>The view model member at a dot path (Laravel's <c>viewData('key')</c>), or null.</summary>
    [RequiresUnreferencedCode("Reads the view model's properties by name. Use ViewModel<TModel>() for trimmed or Native AOT tests.")]
    public object? ViewData(string key) => TryViewData(key, out var value) ? value : null;

    [RequiresUnreferencedCode("Reads the view model's properties by name.")]
    private bool TryViewData(string key, out object? value)
    {
        var view = RequireView();
        var property = view.GetType().GetProperty("Model", BindingFlags.Public | BindingFlags.Instance);
        value = property?.GetValue(view);
        foreach (var segment in key.Split('.'))
        {
            if (value is null)
                return false;
            var member = value.GetType().GetProperty(segment, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (member is null)
                return false;
            value = member.GetValue(value);
        }
        return true;
    }

    // ---------------------------------------------------------------- Inertia (M11)

    private JsonObject? _inertiaPage;

    /// <summary>
    /// The Inertia page object (inertia-laravel's <c>inertiaPage()</c>). For an <c>X-Inertia</c> visit it is the JSON
    /// body; for a first visit it is the page of the root view this response rendered, and the response body must
    /// carry it (the <c>@inertia</c> script element, or the SSR body).
    /// </summary>
    /// <remarks>
    /// inertia-laravel's <c>AssertableInertia::fromTestResponse</c> runs <c>$response-&gt;assertViewHas('page')</c> and
    /// checks the page's keys, and otherwise calls <c>PHPUnit::fail('Not a valid Inertia response.')</c>. An exception
    /// page is not that view, so it fails there. LaraNet also fails on any status outside 200–299: a page whose
    /// action or middleware failed after <c>Inertia.Render</c> must not pass. Read <see cref="InertiaPage(bool)"/>
    /// with <c>anyStatus: true</c> to inspect an Inertia page sent with an error status on purpose.
    /// </remarks>
    public JsonObject InertiaPage() => InertiaPage(anyStatus: false);

    /// <summary>The Inertia page object; <paramref name="anyStatus"/> allows a status outside 200–299.</summary>
    public JsonObject InertiaPage(bool anyStatus)
    {
        if (!anyStatus)
            Check.That(StatusCode is >= 200 and < 300, $"Not a valid Inertia response: the status is {StatusCode}, not 2xx.{Details()}");
        if (_inertiaPage is not null)
            return _inertiaPage;

        if (string.Equals(Header(InertiaHeaders.Inertia), "true", StringComparison.Ordinal))
        {
            JsonNode? json;
            try
            {
                json = Json();
            }
            catch (AssertionFailedException)
            {
                json = null;
            }
            return _inertiaPage = RequirePageShape(json as JsonObject, "the X-Inertia response body");
        }

        // A first visit: the root view must have been rendered to the end, and its page must be in the body.
        var root = _views.OfType<ViewTemplate<InertiaRootModel>>().LastOrDefault()
            ?? throw new AssertionFailedException($"Not a valid Inertia response: no X-Inertia header, and no Inertia root view was rendered (status {StatusCode}).{Details()}");
        var page = root.Model.Page;
        var markup = InertiaRequestState.Get(Request)?.Ssr?.Body ?? page.ToScriptJson();
        Check.That(Content.Contains(markup, StringComparison.Ordinal),
            $"Not a valid Inertia response: the root view [{root.ViewName}] was rendered, but the response body does not carry its page.{Details()}");
        return _inertiaPage = RequirePageShape(JsonNode.Parse(page.Utf8Json.Span) as JsonObject, "the root view's page");
    }

    private static JsonObject RequirePageShape(JsonObject? page, string where)
    {
        Check.That(page is not null, $"Not a valid Inertia response: {where} is not a JSON object.");
        foreach (var key in (ReadOnlySpan<string>)["component", "props", "url", "version"])
            Check.That(page!.ContainsKey(key), $"Not a valid Inertia response: {where} has no [{key}].");
        return page!;
    }

    /// <summary>The page's props, or the prop at a dot path (inertia-laravel's <c>inertiaProps()</c>).</summary>
    public JsonNode? InertiaProps(string? key = null)
    {
        var props = InertiaPage()["props"];
        return key is null ? props : JsonPath.Get(props, key);
    }

    /// <summary>
    /// Asserts an Inertia response and runs <paramref name="assert"/> on its page (inertia-laravel's
    /// <c>assertInertia</c>): <c>Component</c>, <c>Url</c>, <c>Version</c>, and the JSON assertions on the props.
    /// </summary>
    public TestResponse AssertInertia(Action<AssertableInertia>? assert = null)
    {
        var page = InertiaPage(anyStatus: false);
        var assertable = AssertableInertia.FromPage(page);
        assert?.Invoke(assertable);
        return this;
    }

    /// <summary>
    /// Asserts an Inertia page sent with <paramref name="status"/> on purpose, such as an Inertia error page with 404 or
    /// 419, and runs <paramref name="assert"/> on it. <see cref="AssertInertia(Action{AssertableInertia}?)"/> fails on any
    /// status outside 200–299.
    /// </summary>
    public TestResponse AssertInertia(int status, Action<AssertableInertia>? assert = null)
    {
        AssertStatus(status);
        var page = InertiaPage(anyStatus: true);
        assert?.Invoke(AssertableInertia.FromPage(page));
        return this;
    }

    /// <summary>
    /// A partial reload of this page asking only for <paramref name="props"/> (inertia-laravel's <c>reloadOnly</c>):
    /// an <c>X-Inertia</c> GET of the same URL with the page's component and version.
    /// </summary>
    public Task<TestResponse> ReloadOnlyAsync(params string[] props) => ReloadAsync(InertiaHeaders.PartialOnly, props);

    /// <summary>A partial reload of this page leaving out <paramref name="props"/> (inertia-laravel's <c>reloadExcept</c>).</summary>
    public Task<TestResponse> ReloadExceptAsync(params string[] props) => ReloadAsync(InertiaHeaders.PartialExcept, props);

    /// <summary>
    /// Loads the page's deferred props, all groups or only <paramref name="groups"/>, as the client does after the
    /// first render (inertia-laravel's <c>loadDeferredProps</c>).
    /// </summary>
    public Task<TestResponse> LoadDeferredPropsAsync(params string[] groups)
    {
        var deferred = InertiaPage()["deferredProps"] as JsonObject
            ?? throw new AssertionFailedException("The Inertia page has no deferred props.");
        var props = deferred.Where(g => groups.Length == 0 || groups.Contains(g.Key))
            .SelectMany(static g => g.Value is JsonArray names ? names.Select(static n => n!.ToString()) : [])
            .ToArray();
        return ReloadAsync(InertiaHeaders.PartialOnly, props);
    }

    private Task<TestResponse> ReloadAsync(string header, string[] props)
    {
        var page = InertiaPage();
        var url = page["url"]?.ToString() ?? Uri;
        return _app.GetAsync(url,
        [
            new(InertiaHeaders.Inertia, "true"),
            new(InertiaHeaders.Version, page["version"]?.ToString() ?? string.Empty),
            new(InertiaHeaders.PartialComponent, page["component"]?.ToString() ?? string.Empty),
            new(header, string.Join(",", props)),
            new("X-Requested-With", "XMLHttpRequest"),
        ]);
    }
}
