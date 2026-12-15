using System.Net.Http.Headers;
using System.Text.Json;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Inertia;

/// <summary>The markup the SSR server rendered: elements for <c>&lt;head&gt;</c> and the body that replaces the root element.</summary>
public sealed record InertiaSsrResponse(string Head, string Body);

/// <summary>Renders a page on the Node SSR server. Replace it to render another way (Laravel's <c>Gateway</c>).</summary>
public interface IInertiaSsrGateway
{
    /// <summary>The rendered page, or null to render on the client (SSR off, no bundle, or a failed render).</summary>
    ValueTask<InertiaSsrResponse?> DispatchAsync(InertiaPage page, Request request, CancellationToken cancellationToken);

    /// <summary>True when the SSR server answers <c>GET /health</c> with a success status.</summary>
    ValueTask<bool> IsHealthyAsync(CancellationToken cancellationToken);
}

/// <summary>Thrown for a failed render when <see cref="InertiaSsrOptions.ThrowOnError"/> is set.</summary>
public sealed class InertiaSsrException(string message, string type, string? component, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary><c>connection</c>, <c>render</c>, <c>browser-api</c> or <c>component-resolution</c>.</summary>
    public string Type { get; } = type;

    public string? Component { get; } = component;
}

/// <summary>
/// The Laravel adapter's <c>HttpGateway</c>: posts the page object to <c>{Url}/render</c> (or, while Vite runs hot,
/// to the dev server's <c>/__inertia_ssr</c>) and reads <c>{"head": [...], "body": "..."}</c>. A failure or a
/// timeout is logged and the page renders on the client, unless <see cref="InertiaSsrOptions.ThrowOnError"/> is set.
/// </summary>
public sealed class HttpInertiaSsrGateway(
    InertiaOptions options,
    HttpClient client,
    Vite? vite = null,
    ILogger<HttpInertiaSsrGateway>? logger = null) : IInertiaSsrGateway
{
    public async ValueTask<InertiaSsrResponse?> DispatchAsync(InertiaPage page, Request request, CancellationToken cancellationToken)
    {
        var ssr = options.Ssr;
        if (!IsEnabled(request))
            return null;

        var hot = vite?.DevServerUrl;
        if (hot is null && ssr.EnsureBundleExists && !BundleExists())
            return null;

        var url = hot is not null
            ? (ssr.HotUrl ?? hot).TrimEnd('/') + "/__inertia_ssr"
            : ssr.Url.TrimEnd('/') + "/render";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ssr.Timeout);
        try
        {
            using var content = new ByteArrayContent(page.Utf8Json.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (await ReadLimitedAsync(response.Content, ssr.MaxResponseBytes, timeout.Token).ConfigureAwait(false) is not { } body)
            {
                Fail(page, $"The SSR answer is larger than {ssr.MaxResponseBytes} bytes (InertiaSsrOptions.MaxResponseBytes).", "connection");
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                Fail(page, ReadError(body) ?? $"The SSR server answered {(int)response.StatusCode}.", ReadErrorType(body) ?? "render");
                return null;
            }
            if (body.Length == 0)
                return null;
            using var json = JsonDocument.Parse(body);
            // Laravel: `if (! $data = $response->json()) return null;` (null, false, [] and {} render on the client).
            if (json.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.False
                || json.RootElement.ValueKind == JsonValueKind.Object && !json.RootElement.EnumerateObject().Any())
                return null;
            if (Parse(json.RootElement) is not { } rendered)
            {
                Fail(page, "The SSR answer is not {\"head\": [string, ...], \"body\": string}.", "connection");
                return null;
            }
            return rendered;
        }
        catch (InertiaSsrException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or OperationCanceledException
                                          or InvalidOperationException or IOException
                                      && !cancellationToken.IsCancellationRequested)
        {
            Fail(page, error.Message, "connection", error);
            return null;
        }
    }

    // {"head": [string, ...], "body": string}, both optional; anything else is malformed.
    private static InertiaSsrResponse? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var head = string.Empty;
        if (root.TryGetProperty("head", out var headElement) && headElement.ValueKind != JsonValueKind.Null)
        {
            if (headElement.ValueKind != JsonValueKind.Array)
                return null;
            var parts = new List<string>();
            foreach (var item in headElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return null;
                parts.Add(item.GetString()!);
            }
            head = string.Join("\n", parts);
        }
        var body = string.Empty;
        if (root.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind != JsonValueKind.Null)
        {
            if (bodyElement.ValueKind != JsonValueKind.String)
                return null;
            body = bodyElement.GetString()!;
        }
        return new InertiaSsrResponse(head, body);
    }

    // The body, or null when it is larger than the limit (a runaway SSR process must not cost unbounded memory).
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
            return null;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public async ValueTask<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Ssr.Timeout);
        try
        {
            using var response = await client.GetAsync(options.Ssr.Url.TrimEnd('/') + "/health", timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool IsEnabled(Request request)
    {
        var state = InertiaRequestState.Get(request);
        var enabled = state?.SsrDisabled is { } disabled ? !disabled : options.Ssr.Enabled;
        if (!enabled)
            return false;
        // Laravel's $request->is($pattern) (Str::is): paths without the leading slash, * matching anything, anywhere.
        var path = request.Path.Trim('/');
        foreach (var raw in options.Ssr.Except.Concat(state?.WithoutSsr ?? []))
        {
            var pattern = raw.Trim('/');
            if (pattern == path || (pattern.Contains('*') && System.Text.RegularExpressions.Regex.IsMatch(path,
                    "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline)))
                return false;
        }
        return true;
    }

    private bool BundleExists()
    {
        if (options.Ssr.BundlePath is { } bundle)
            return File.Exists(bundle);
        var root = Directory.GetCurrentDirectory();
        return File.Exists(Path.Combine(root, "bootstrap", "ssr", "ssr.mjs"))
            || File.Exists(Path.Combine(root, "bootstrap", "ssr", "ssr.js"))
            || File.Exists(Path.Combine(root, "bootstrap", "ssr", "app.js"));
    }

    private void Fail(InertiaPage page, string message, string type, Exception? error = null)
    {
        if (logger is not null)
            logger.LogWarning(error, "Inertia SSR failed for {Component} ({Type}): {Message}. Rendering on the client.", page.Component, type, message);
        else
            Console.Error.WriteLine($"Inertia SSR failed for {page.Component} ({type}): {message}. Rendering on the client.");
        if (options.Ssr.ThrowOnError)
            throw new InertiaSsrException(message, type, page.Component, error);
    }

    private static string? ReadError(byte[] body) => ReadString(body, "error");

    private static string? ReadErrorType(byte[] body) => ReadString(body, "type");

    private static string? ReadString(byte[] body, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The model of the root view: the page object (<c>$page</c> in Laravel's <c>app.blade.php</c>) and the extra view
/// data (<c>withViewData</c>). <c>@inertia</c> and <c>@inertiaHead</c> read the page from the request, so a root view
/// only needs this model to show page values, such as <c>{{ Model.Page.Component }}</c>.
/// </summary>
public sealed record InertiaRootModel(InertiaPage Page, IReadOnlyDictionary<string, object?> ViewData)
{
    /// <summary>A view data value, or null.</summary>
    public object? this[string key] => ViewData.TryGetValue(key, out var value) ? value : null;
}
