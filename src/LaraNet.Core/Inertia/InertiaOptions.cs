using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;

namespace LaraNet.Core.Inertia;

/// <summary>
/// Inertia settings: Laravel's <c>config/inertia.php</c> plus the root view. Configure with
/// <c>services.AddInertia(o =&gt; ...)</c>; per-request choices (version, shared props, root view) belong to the
/// application's <see cref="HandleInertiaRequests"/> subclass, as in Laravel.
/// </summary>
public sealed class InertiaOptions
{
    private JsonSerializerOptions? _json;

    /// <summary>
    /// Renders the root view for a first visit: an M10 view with <c>@inertiaHead</c> and <c>@inertia</c>, for
    /// example <c>(request, model) =&gt; Views_App.Render(request, model)</c>. Required unless the middleware
    /// overrides <see cref="HandleInertiaRequests.RootView"/>.
    /// </summary>
    public Func<Request, InertiaRootModel, Response>? RootView { get; set; }

    /// <summary>
    /// The JSON metadata of the application's prop types, normally its source-generated
    /// <c>JsonSerializerContext</c>. Props are serialized with web defaults (camelCase) through this resolver, so
    /// every prop type must be registered in it; strings, numbers, booleans and string dictionaries are built in.
    /// </summary>
    public IJsonTypeInfoResolver? JsonTypeInfoResolver { get; set; }

    /// <summary>Encrypt every page's history state (<c>inertia.history.encrypt</c>). Default false.</summary>
    public bool EncryptHistory { get; set; }

    /// <summary>List the shared props' top-level keys in <c>sharedProps</c> (<c>inertia.expose_shared_prop_keys</c>). Default true.</summary>
    public bool ExposeSharedPropKeys { get; set; } = true;

    /// <summary>Wrap integers beyond JavaScript's safe range as <c>{"$bigint": "..."}</c> (<c>inertia.preserve_big_integers</c>).</summary>
    public bool PreserveBigIntegers { get; set; }

    /// <summary>Remember Inertia visits as the previous URL for <c>Redirect.Back</c> (<c>inertia.store_previous_url</c>). Default false.</summary>
    public bool StorePreviousUrl { get; set; }

    /// <summary>Server-side rendering (<c>inertia.ssr</c>).</summary>
    public InertiaSsrOptions Ssr { get; } = new();

    /// <summary>The clock for once-prop expiry. Defaults to the system clock.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>The serializer options props are written with: web defaults, the application's resolver and the built-in types.</summary>
    public JsonSerializerOptions JsonOptions => _json ??= CreateJsonOptions();

    private JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = JsonTypeInfoResolver is { } app
                ? System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(app, InertiaJsonContext.Default)
                : InertiaJsonContext.Default,
            // Escapes <, >, &, ', + and non-ASCII as \uXXXX, so the JSON cannot close a <script> element.
            Encoder = JavaScriptEncoder.Default,
        };
        options.MakeReadOnly();
        return options;
    }
}

/// <summary>Server-side rendering settings (Laravel's <c>inertia.ssr</c>).</summary>
public sealed class InertiaSsrOptions
{
    /// <summary>Render first visits on the Node SSR server. Default true, as in Laravel; it also needs the bundle (below).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The SSR server (<c>inertia.ssr.url</c>). The adapter posts to <c>{Url}/render</c>.</summary>
    public string Url { get; set; } = "http://127.0.0.1:13714";

    /// <summary>
    /// While Vite runs hot (<c>public/hot</c>), the Vite dev server's <c>/__inertia_ssr</c> renders instead; this
    /// overrides its URL (<c>inertia.ssr.hot_url</c>).
    /// </summary>
    public string? HotUrl { get; set; }

    /// <summary>How long to wait for a render before falling back to client rendering. Default 5 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Skip SSR when the built bundle is missing (<c>inertia.ssr.ensure_bundle_exists</c>), so an app without an SSR
    /// build never waits on a server that is not there. Default true.
    /// </summary>
    public bool EnsureBundleExists { get; set; } = true;

    /// <summary>
    /// The SSR bundle. When null, the adapter looks for Laravel's defaults under the current directory:
    /// <c>bootstrap/ssr/ssr.mjs</c>, <c>bootstrap/ssr/ssr.js</c> and <c>bootstrap/ssr/app.js</c>.
    /// </summary>
    public string? BundlePath { get; set; }

    /// <summary>Throw when a render fails instead of falling back (<c>inertia.ssr.throw_on_error</c>), for end-to-end tests.</summary>
    public bool ThrowOnError { get; set; }

    /// <summary>
    /// The largest SSR answer read, in bytes (default 8 MiB). A larger answer is logged and the page renders on the
    /// client. Laravel has no limit; this bounds the memory a misbehaving SSR process can cost per first visit.
    /// </summary>
    public long MaxResponseBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>Paths rendered without SSR (<c>Inertia::withoutSsr()</c>). A trailing <c>*</c> matches a prefix.</summary>
    public IList<string> Except { get; } = new List<string>();
}

/// <summary>The JSON metadata the adapter needs for its own values.</summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string[]>>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonNode))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(InertiaTranslations))]
internal sealed partial class InertiaJsonContext : JsonSerializerContext;
