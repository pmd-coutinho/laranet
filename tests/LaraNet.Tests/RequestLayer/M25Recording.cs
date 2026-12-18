using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25: what Laravel 12 does, recorded with PHP by <c>conformance/m25-laravel/run-laravel.sh</c> and committed, so these
/// tests need no PHP.
/// </summary>
internal static class M25Recording
{
    private static readonly Lazy<JsonNode> Recorded = new(() => JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "recorded", "laravel.json")))!);

    public static JsonNode Laravel => Recorded.Value;

    public static JsonNode Section(string name) => Laravel[name]!;

    public static string Root() => RootFrom();

    // This file's own path, not the caller's.
    private static string RootFrom([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "conformance", "m25-laravel"));
}

/// <summary>Requests shaped as Kestrel's (a real <see cref="HttpRequest"/> behind them) for the M25 middleware tests.</summary>
internal static class M25Http
{
    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    public static Request Create(
        string method,
        string url,
        IEnumerable<KeyValuePair<string, string>>? headers = null,
        string? peer = null,
        string? body = null,
        string? contentType = null,
        IServiceProvider? services = null)
    {
        var uri = url.StartsWith("http", StringComparison.Ordinal) ? new Uri(url) : new Uri("http://localhost" + url);
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = uri.Scheme;
        context.Request.Host = new HostString(uri.Authority);
        context.Request.Path = PathString.FromUriComponent(uri.AbsolutePath);
        context.Request.QueryString = new QueryString(uri.Query);
        if (peer is not null)
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        foreach (var (name, value) in headers ?? [])
            context.Request.Headers[name] = value;
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }
        if (contentType is not null)
            context.Request.ContentType = contentType;
        var request = new Request(context.Request) { Services = services ?? NoServices };
        return request;
    }

    public static Dictionary<string, string> Headers(JsonNode? node)
        => node is JsonObject o ? o.ToDictionary(static p => p.Key, static p => p.Value!.GetValue<string>()) : [];

    /// <summary>Every header of <paramref name="response"/>, names lower-cased, repeated names joined with ", ".</summary>
    public static SortedDictionary<string, string> HeadersOf(Response response)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in response.EnumerateHeaders())
        {
            var key = name.ToLowerInvariant();
            result[key] = result.TryGetValue(key, out var existing) ? existing + ", " + value : value;
        }
        return result;
    }

    public static async Task<Response> Run(LaraNet.Core.Http.IMiddleware middleware, Request request, Func<Request, Response> handler)
        => await middleware.HandleAsync(request, r => ValueTask.FromResult(handler(r)));
}

[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonNode))]
internal sealed partial class M25JsonContext : JsonSerializerContext;
