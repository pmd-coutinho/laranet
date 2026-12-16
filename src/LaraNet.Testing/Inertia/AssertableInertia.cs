// Ported from inertia-laravel (inertiajs/inertia-laravel), MIT License, Copyright (c) Jonathan Reinink: Testing\AssertableInertia.
// See THIRD-PARTY-NOTICES.md.
using System.Text.Json.Nodes;
using LaraNet.Testing.Json;

namespace LaraNet.Testing.Inertia;

/// <summary>
/// inertia-laravel's <c>AssertableInertia</c>: the fluent JSON assertions run on the page's props, plus the page's
/// <see cref="Component"/>, <see cref="Url"/> and <see cref="Version"/>. As in inertia-laravel, the top level does not
/// require every prop to be checked; nested scopes (<c>Has("post", post =&gt; ...)</c>) do, unless they call <c>Etc()</c>.
/// </summary>
public sealed class AssertableInertia : AssertableJsonBase<AssertableInertia>
{
    private readonly JsonObject? _page;

    private AssertableInertia(JsonNode? props, string? path, JsonObject? page) : base(props, path) => _page = page;

    internal static AssertableInertia FromPage(JsonObject page) => new(page["props"], null, page);

    /// <summary>The whole page object (component, props, url, version and the rest).</summary>
    public JsonObject Page => _page ?? throw new InvalidOperationException("Component, Url and Version are checked on the page, not inside a nested scope.");

    /// <summary>Asserts the page's component (inertia-laravel's <c>component</c>).</summary>
    public AssertableInertia Component(string name)
    {
        var actual = Page["component"]?.ToString();
        Check.That(actual == name, $"Unexpected Inertia page component. Expected [{name}], got [{actual}].");
        return this;
    }

    /// <summary>Asserts the page's URL (inertia-laravel's <c>url</c>).</summary>
    public AssertableInertia Url(string url)
    {
        var actual = Page["url"]?.ToString();
        Check.That(actual == url, $"Unexpected Inertia page url. Expected [{url}], got [{actual}].");
        return this;
    }

    /// <summary>Asserts the page's asset version (inertia-laravel's <c>version</c>).</summary>
    public AssertableInertia Version(string version)
    {
        var actual = Page["version"]?.ToString();
        Check.That(actual == version, $"Unexpected Inertia asset version. Expected [{version}], got [{actual}].");
        return this;
    }

    /// <summary>
    /// Asserts a flashed value on the page (<c>page.flash</c>, Inertia v2.1+). A LaraNet addition: inertia-laravel tests
    /// flash data through the session.
    /// </summary>
    public AssertableInertia WhereFlash(string key, JsonNode? expected)
    {
        var actual = JsonPath.Get(Page["flash"], key);
        Check.That(JsonPath.Has(Page["flash"], key), $"The Inertia page has no flashed [{key}].");
        Check.That(JsonCompare.Equal(expected, actual), $"Flashed [{key}] is {JsonPath.Show(actual)}, not {JsonPath.Show(expected)}.");
        return this;
    }

    /// <summary>Asserts the page's deferred props of a group (<c>page.deferredProps</c>). A LaraNet addition.</summary>
    public AssertableInertia HasDeferred(string prop, string group = "default")
    {
        var names = (Page["deferredProps"] as JsonObject)?[group] as JsonArray;
        Check.That(names?.Any(n => n?.ToString() == prop) == true, $"The Inertia page does not defer [{prop}] in the group [{group}].");
        return this;
    }

    private protected override AssertableInertia CreateScope(JsonNode? node, string path) => new(node, path, null);
}
