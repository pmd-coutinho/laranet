using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Generated;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 review #9: with Laravel's default global stack (TrimStrings and ConvertEmptyStringsToNull on, as in every new
/// application) M6.2's strict binders see trimmed values, as Laravel's validators do. These outcomes changed from
/// M6.2's documented ones; the M6.2 tests opt out of the two middleware to pin the binders themselves, and this class
/// pins what an application now gets by default.
/// </summary>
public sealed class DefaultInputNormalizationM25Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(static s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M61Docs>();
            s.AddSingleton<M62Calls>();
        })
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/m62/kinds", GeneratedDispatchers.M62QueryController_Kinds);
            router.Post("/m62/forgetful", GeneratedDispatchers.M62FormsController_Forgetful);
            router.Get("/m25/query", static (_, request) => ValueTask.FromResult(Response.Text(request.Query("x") ?? "(null)")));
        }))
        .Build();

    private static Request Http(string method, string path, string query, string? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        if (body is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        return new Request(context.Request);
    }

    private static async Task<(int Status, string Body)> Send(Application app, Request request)
    {
        var response = await app.Kernel.HandleAsync(request, CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    // Str::trim strips spaces and NUL (PHP's trim set plus Unicode spaces), so each value below reaches the binder
    // as its plain form. Without the two middleware, M6.2 answers 422 to every one of them.
    [Theory]
    [InlineData("count=%201", 2, "1")]
    [InlineData("count=5%00", 2, "5")]
    [InlineData("big=5%00%00", 3, "5")]
    [InlineData("price=5%00", 4, "5")]
    [InlineData("ratio=5%00", 5, "5")]
    [InlineData("id=6f9619ff-8b86-d011-b42d-00cf4fc964ff%00", 6, "6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData("day=2026-12-14%00", 7, "2026-12-14")]
    [InlineData("at=2026-12-14T10:30:00Z%00", 8, "2026-12-14T10:30:00.0000000+00:00")]
    public async Task PaddedValuesAreTrimmedBeforeStrictBinding(string query, int field, string expected)
    {
        await using var app = BuildApp();
        var (status, body) = await Send(app, Http("GET", "/m62/kinds", "?" + query));
        Assert.Equal(200, status);
        Assert.Equal(expected, body.Split('|')[field]);
    }

    [Fact]
    public async Task AnEmptyQueryValueIsNull()
    {
        await using var app = BuildApp();
        Assert.Equal((200, "(null)"), await Send(app, Http("GET", "/m25/query", "?x=")));
        Assert.Equal((200, "(null)"), await Send(app, Http("GET", "/m25/query", "?x=%20%20")));
        Assert.Equal((200, "a"), await Send(app, Http("GET", "/m25/query", "?x=%20a%20")));
    }

    // M6.2 accepted {"title":""} for a required string (an empty string is not null). ConvertEmptyStringsToNull makes
    // it null first, so the framework's required check answers 422, as Laravel's 'required' rule does.
    [Fact]
    public async Task AnEmptyRequiredStringIsNowA422()
    {
        await using var app = BuildApp();
        Assert.Equal((422, """{"errors":{"title":["The title field is required."]}}"""),
            await Send(app, Http("POST", "/m62/forgetful", "", """{"title":""}""")));
        Assert.Equal((422, """{"errors":{"title":["The title field is required."]}}"""),
            await Send(app, Http("POST", "/m62/forgetful", "", """{"title":"   "}""")));
        Assert.Equal((200, "title=1:t note=- count=0"), await Send(app, Http("POST", "/m62/forgetful", "", """{"title":" t "}""")));
        Assert.Equal(0 + 1, app.Services.GetRequiredService<M62Calls>().Count);
    }
}
