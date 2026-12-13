extern alias Sample;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoC.Data;
using Xunit;
using ApiRoutes = Sample::PoC.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::PoC.App.App.Providers.AppServiceProvider;
using CreateDraftRequest = Sample::PoC.App.App.Http.Requests.CreateDraftRequest;

namespace LaraNet.Tests;

public sealed class DraftFormTests
{
    private const string Path = "/api/v1/posts";
    private const string Valid = """{"title":"Test","slug":"post-42","body":"Content"}""";

    [Fact]
    public async Task GeneratedDraftEndpointRejectsBadInputBeforeResolvingStoreAndPreservesWriteContract()
    {
        var log = new ErrorLog();
        var store = new TestStore();
        var resolutions = 0;
        await using var app = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(null)))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(log);
                s.AddScoped<IPostStore>(_ =>
                {
                    Interlocked.Increment(ref resolutions);
                    return store;
                });
            })
            .WithRoutes(routes => routes.Load<ApiRoutes>())
            .Build();

        const int port = 18933;
        using var cts = new CancellationTokenSource();
        var server = app.RunAsync(port, cts.Token);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        try
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    Assert.Equal("OK", await client.GetStringAsync("/health"));
                    break;
                }
                catch (HttpRequestException) when (i < 40) { await Task.Delay(25); }
            }

            foreach (var body in new[] { "", "{", "null", """{"slug":12}""" })
            {
                using var bad = await client.PostAsync(Path, Json(body));
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                Assert.Equal(new ErrorResponse("Invalid JSON request payload."), await bad.Content.ReadFromJsonAsync<ErrorResponse>());
            }

            using var invalid = await client.PostAsync(Path, Json("""{"slug":"Bad slug","title":"  ","body":null}"""));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
            var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.Equal("A title is required.", errors.GetProperty("title")[0].GetString());
            Assert.Equal("Use lowercase letters, digits and single hyphens.", errors.GetProperty("slug")[0].GetString());
            Assert.Equal("A body is required.", errors.GetProperty("body")[0].GetString());

            foreach (var body in new[] { "{}", """{"slug":"a","title":"a\u0000","body":"b\u0000"}""" })
            {
                using var rejected = await client.PostAsync(Path, Json(body));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            }

            using var plain = await client.PostAsync(Path, new StringContent(Valid));
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, plain.StatusCode);

            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = Path;
            context.Request.ContentType = "application/json";
            context.Request.Body = new OversizedBody();
            var oversized = await app.Kernel.HandleAsync(new Request(context.Request), default);
            Assert.Equal(413, oversized.StatusCode);
            Assert.Equal(0, Volatile.Read(ref resolutions));
            Assert.Empty(log.Entries);

            using var created = await client.PostAsync(Path, Json(Valid));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var post = await created.Content.ReadFromJsonAsync<Post>();
            Assert.Equal("post-42", post!.Slug);
            using var duplicate = await client.PostAsync(Path, Json(Valid));
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Equal(new ErrorResponse("Post slug already exists."), await duplicate.Content.ReadFromJsonAsync<ErrorResponse>());
            Assert.Equal(2, Volatile.Read(ref resolutions));
            Assert.Empty(log.Entries);

            // A downstream JsonException is a server error, even on a JSON endpoint.
            using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = Json(Valid.Replace("post-42", "explode")) };
            request.Headers.Add("X-Correlation-Id", "draft-42");
            using var failed = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal(new ErrorResponse("Internal Server Error"), await failed.Content.ReadFromJsonAsync<ErrorResponse>());
            Assert.Equal("draft-42", failed.Headers.GetValues("X-Correlation-Id").Single());
            Assert.Contains("draft-42", Assert.Single(log.Entries));
        }
        finally
        {
            cts.Cancel();
            await server;
        }
    }

    [Fact]
    public async Task StandaloneKernelGeneratesAndLogsACorrelationIdOnUnexpectedFailure()
    {
        var log = new ErrorLog();
        await using var app = Application.Configure()
            .WithServices(s => s.AddSingleton<ILogger<HttpKernel>>(log))
            .WithRoutes(r => r.Map(router => router.Get("/boom", (_, _) => throw new InvalidOperationException())))
            .Build();

        var response = await app.Kernel.HandleAsync(Request.Create("GET", "/boom"), default);
        Assert.Equal(500, response.StatusCode);
        var id = response.GetHeader("X-Correlation-Id");
        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.Contains(id, Assert.Single(log.Entries));
    }

    [Theory]
    [InlineData("-first")]
    [InlineData("last-")]
    [InlineData("two--hyphens")]
    [InlineData("UPPER")]
    [InlineData("a/b")]
    [InlineData(" ")]
    public void SlugMustContainLowercaseWordsOrDigitsSeparatedBySingleHyphens(string slug)
    {
        var errors = new CreateDraftRequest(slug, "Title", "").Validate();
        Assert.Equal("slug", Assert.Single(errors!).Key);
    }

    [Fact]
    public void EnforcesColumnLimitsAndRejectsEmbeddedNulls()
    {
        var valid = new CreateDraftRequest(new string('s', 160), new string('t', 200), "");
        Assert.Null(valid.Validate());
        var unicode = string.Concat(Enumerable.Repeat("😀", 200));
        Assert.Null((valid with { Title = unicode }).Validate());
        Assert.Equal("title", Assert.Single((valid with { Title = unicode + "a" }).Validate()!).Key);
        Assert.Equal("title", Assert.Single((valid with { Title = valid.Title + "a" }).Validate()!).Key);
        Assert.Equal("slug", Assert.Single((valid with { Slug = valid.Slug + "a" }).Validate()!).Key);
        Assert.Equal("title", Assert.Single((valid with { Title = "a\0" }).Validate()!).Key);
        Assert.Equal("body", Assert.Single((valid with { Body = "\0" }).Validate()!).Key);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private sealed class OversizedBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new BadHttpRequestException("Request body too large", 413);
    }

    private sealed class TestStore : IPostStore
    {
        private readonly InMemoryPostStore _posts = new();

        public ValueTask<Post?> FindBySlugAsync(string slug, CancellationToken ct = default)
            => _posts.FindBySlugAsync(slug, ct);

        public Task<CreatePostResult> CreateDraftAsync(CreatePostRequest request, CancellationToken ct = default)
            => request.Slug == "explode"
                ? Task.FromException<CreatePostResult>(new JsonException("private details"))
                : _posts.CreateDraftAsync(request, ct);
    }

    private sealed class ErrorLog : ILogger<HttpKernel>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.Equal(LogLevel.Error, logLevel);
            Assert.NotNull(exception);
            Entries.Enqueue(formatter(state, exception));
        }
    }
}
