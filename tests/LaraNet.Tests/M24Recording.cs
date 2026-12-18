using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LaraNet.Tests;

/// <summary>
/// M24: what Laravel 12 does, recorded with PHP by <c>conformance/m24-laravel/run-laravel.sh</c> and committed, so these
/// tests need no PHP. <c>recorded/laranet.json</c> holds the payloads LaraNet makes, which the same run decrypts with
/// Laravel's Encrypter (its verdicts are in <c>laravel.json</c>).
/// </summary>
internal static class M24Recording
{
    private static readonly Lazy<JsonNode> Recorded = new(() => JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "recorded", "laravel.json")))!);

    public static JsonNode Laravel => Recorded.Value;

    public static JsonNode Section(string name) => Laravel[name]!;

    public static string Root() => RootFrom();

    // This file's own path, not the caller's: tests live in subfolders.
    private static string RootFrom([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "conformance", "m24-laravel"));
}

/// <summary>Small helpers for the M24 tests that render responses.</summary>
internal static class M24Http
{
    /// <summary>A GET request that expects JSON, on <paramref name="services"/>.</summary>
    public static LaraNet.Core.Http.Request JsonRequest(IServiceProvider services, string path = "/test")
    {
        var request = LaraNet.Core.Http.Request.Create("GET", path, headers: new() { ["Accept"] = "application/json" });
        request.Services = services;
        return request;
    }

    /// <summary>A GET request from a browser (HTML), on <paramref name="services"/>.</summary>
    public static LaraNet.Core.Http.Request HtmlRequest(IServiceProvider services, string path = "/test")
    {
        var request = LaraNet.Core.Http.Request.Create("GET", path, headers: new() { ["Accept"] = "text/html" });
        request.Services = services;
        return request;
    }

    /// <summary>The bytes <paramref name="response"/> writes, as UTF-8.</summary>
    public static async Task<string> BodyAsync(LaraNet.Core.Http.Response response)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }

    /// <summary>The headers <paramref name="response"/> writes.</summary>
    public static async Task<Microsoft.AspNetCore.Http.IHeaderDictionary> HeadersAsync(LaraNet.Core.Http.Response response)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return context.Response.Headers;
    }
}
