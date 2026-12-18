using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25: the default global stack (ValidatePathEncoding, TrustProxies, HandleCors, ValidatePostSize, TrimStrings,
/// ConvertEmptyStringsToNull) on a warm request costs no allocation, and TrimStrings and ConvertEmptyStringsToNull
/// allocate nothing when no value changes.
/// </summary>
public sealed class RequestLayerAllocationM25Tests(ITestOutputHelper output)
{
    private static readonly Response Ok = Response.Text("OK").Freeze();

    private static long Measure(Action action)
    {
        // Warm up first: tiered compilation and first-use caches (CI runs another runtime patch than this machine).
        for (var i = 0; i < 2_000; i++) action();
        const int count = 256;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / count;
    }

    private static Application App(bool defaults) => Application.Configure()
        .WithMiddleware(m =>
        {
            if (!defaults)
                m.UseOnly();
        })
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/plain", static (_, _) => ValueTask.FromResult(Ok));
            // A fresh response, as most actions return: HandleCors adds its header in place.
            router.Get("/api/plain", static (_, _) => ValueTask.FromResult(Response.Text("OK")));
        }))
        .Build();

    private static Request Kestrel(string path = "/plain")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("app.test");
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?page=2&q=caf%C3%A9");
        context.Request.Headers.Origin = "https://app.test";
        context.Request.Headers["X-Forwarded-For"] = "1.2.3.4";
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.5");
        return new Request(context.Request);
    }

#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public void TheDefaultGlobalStackAddsNoAllocationToAWarmRequest()
    {
        using var withDefaults = App(defaults: true);
        using var without = App(defaults: false);
        var request = Kestrel();
        long Dispatch(Application app) => Measure(() =>
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || !ReferenceEquals(result.Result, Ok))
                throw new InvalidOperationException("Expected the frozen response, synchronously.");
        });

        var bare = Dispatch(without);
        var full = Dispatch(withDefaults);
        output.WriteLine($"No global middleware {bare} B, Laravel's default stack {full} B");
        Assert.True(full <= bare, $"The default stack allocates {full - bare} B more per request.");
    }

#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public void TheDefaultGlobalStackAddsNoAllocationToAWarmApiRequestThatGetsCorsHeaders()
    {
        using var withDefaults = App(defaults: true);
        using var without = App(defaults: false);
        var request = Kestrel("/api/plain");
        long Dispatch(Application app, bool cors) => Measure(() =>
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || result.Result.StatusCode != 200 ||
                (result.Result.GetHeader("Access-Control-Allow-Origin") == "*") != cors)
                throw new InvalidOperationException("Expected a 200, synchronously, with CORS headers only from HandleCors.");
        });

        var bare = Dispatch(without, cors: false);
        var full = Dispatch(withDefaults, cors: true);
        output.WriteLine($"api/*: no global middleware {bare} B, Laravel's default stack (with CORS headers) {full} B");
        Assert.True(full <= bare, $"The default stack allocates {full - bare} B more per api/* request.");
    }

    [Fact]
    public async Task TrimStringsAndConvertEmptyStringsToNullAllocateNothingWhenNothingChanges()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/x";
        context.Request.QueryString = new QueryString("?name=Ada&tags%5B%5D=a&tags%5B%5D=b&password=p");
        var request = new Request(context.Request);
        await new TrimStrings().HandleAsync(request, r => new ConvertEmptyStringsToNull().HandleAsync(r, static _ => ValueTask.FromResult(Ok)));
        Assert.True(RequestInput.Active(request));

        // The parsed values come back as they are, without a copy.
        var raw = context.Request.Query["tags[]"];
        Assert.True(request.QueryValues("tags[]").Equals(raw));
        var name = context.Request.Query["name"].ToString();
        Assert.Same(name, request.Query("name"));
        var query = Measure(() =>
        {
            _ = request.Query("name");
            _ = request.QueryValues("tags[]");
            _ = request.Query("password");
        });
        output.WriteLine($"Query reads with TrimStrings and ConvertEmptyStringsToNull: {query} B");
        Assert.Equal(0, query);

        var form = new FormCollection(QueryHelpers.ParseQuery("a=1&b=two&list%5B%5D=x"));
        Assert.Same(form, RequestInput.Form(request, form));
        Assert.Equal(0, Measure(() => RequestInput.Form(request, form)));

        // A JSON body with nothing to change is not rewritten.
        var body = Encoding.UTF8.GetBytes("""{"name":"Ada","tags":["a","b"],"n":5,"nested":{"x":"y"}}""");
        Assert.Null(RequestInput.Rewrite(request, body, Request.DefaultJsonOptions));
        Assert.NotNull(RequestInput.Rewrite(request, Encoding.UTF8.GetBytes("""{"name":" Ada "}"""), Request.DefaultJsonOptions));
    }
}
