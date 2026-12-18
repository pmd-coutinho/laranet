extern alias Sample;

using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppJsonContext = Sample::Publishing.App.App.Models.AppJsonContext;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using CreateDraftRequest = Sample::Publishing.App.App.Http.Requests.CreateDraftRequest;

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
            // M25: these tests pin the binder itself; TrimStrings and ConvertEmptyStringsToNull (on by default) are tested in M25's.
            .WithMiddleware(m => m.Remove<LaraNet.Core.Http.Middleware.TrimStrings>().Remove<LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull>())
            .WithRoutes(routes => routes.Load<ApiRoutes>())
            .Build();

        var port = TestPorts.Free();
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

            foreach (var body in new[] { "", "{", "null", """{"slug":12}""", """{"slug":!}""", Valid + "{}" })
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

            using var chunked = new HttpRequestMessage(HttpMethod.Post, Path)
            {
                Content = Json(Valid.Replace("post-42", "chunked"))
            };
            chunked.Headers.TransferEncodingChunked = true;
            using var streamed = await client.SendAsync(chunked);
            Assert.Equal(HttpStatusCode.Created, streamed.StatusCode);

            using var large = await client.PostAsync(Path, Json(Valid.Replace("post-42", "large")
                .Replace("Content", new string('x', 8192))));
            Assert.Equal(HttpStatusCode.Created, large.StatusCode);

            // A downstream JsonException is a server error, even on a JSON endpoint.
            using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = Json(Valid.Replace("post-42", "explode")) };
            request.Headers.Add("X-Correlation-Id", "draft-42");
            using var failed = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            // M24: Laravel's handler JSON, {"message": "Server Error"}, with the correlation ID.
            Assert.Equal("{\n    \"message\": \"Server Error\"\n}", await failed.Content.ReadAsStringAsync());
            Assert.Equal("draft-42", failed.Headers.GetValues("X-Correlation-Id").Single());
            Assert.Contains("draft-42", Assert.Single(log.Entries));
        }
        finally
        {
            cts.Cancel();
            await server;
        }
    }

    [Theory]
    [InlineData("APPLICATION/JSON")]
    [InlineData("application/json; charset=UTF-8")]
    [InlineData("application/json;charset=utf-8")]
    [InlineData("application/vnd.api+json")]
    [InlineData("application/problem+json; charset=\"utf-8\"")]
    [InlineData("application/jsonx")]
    [InlineData("text/plain")]
    public void MediaTypeCheckMatchesAspNetCore(string header)
    {
        var raw = new DefaultHttpContext().Request;
        raw.ContentType = header;
        raw.ContentLength = 1;
        var rejection = FormRequest.CheckContentType(new Request(raw));
        if (raw.HasJsonContentType())
            Assert.Null(rejection);
        else
            Assert.Equal(415, rejection?.StatusCode);
    }

    [Fact]
    public async Task BufferedFormRecognizesTruncationAndHonorsSerializerOptions()
    {
        var options = new JsonSerializerOptions(AppJsonContext.Default.Options)
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        var info = new AppJsonContext(options).CreateDraftRequest;
        var truncated = BufferedRequest("""{"nested":[{"prop":"unfinished""");
        Assert.Null(await FormRequest.ReadJsonAsync(truncated, info));

        var body = BufferedRequest("\uFEFF/*draft*/" + Valid[..^1] + ",}");
        Assert.Equal("post-42", (await FormRequest.ReadJsonAsync(body, info))!.Slug);

        var canceled = BufferedRequest(Valid, new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await FormRequest.ReadJsonAsync(canceled, info));
    }

    [Fact]
    public async Task RootConverterMayAcceptANonObjectBody()
    {
        var options = new JsonSerializerOptions(AppJsonContext.Default.Options);
        options.Converters.Add(new NumericDraftConverter());
        var form = await FormRequest.ReadJsonAsync(BufferedRequest("42"), new AppJsonContext(options).CreateDraftRequest);
        Assert.Equal("post-42", form!.Slug);
    }

    private sealed class NumericDraftConverter : JsonConverter<CreateDraftRequest>
    {
        public override CreateDraftRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new($"post-{reader.GetInt32()}", "Test", "");

        public override void Write(Utf8JsonWriter writer, CreateDraftRequest value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task CanceledPipeReadDoesNotBindAnAlreadyBufferedForm()
    {
        var input = new Pipe();
        var bytes = Encoding.UTF8.GetBytes(Valid);
        await PeekPrefixAsync(input, bytes);
        await input.Writer.WriteAsync(bytes.AsMemory(4));
        await input.Writer.CompleteAsync();
        input.Reader.CancelPendingRead();
        var request = PipeRequest(input.Reader, Encoding.UTF8.GetByteCount(Valid));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await FormRequest.ReadJsonAsync(request, AppJsonContext.Default.CreateDraftRequest));
        await input.Reader.CompleteAsync();
    }

    private static async Task PeekPrefixAsync(Pipe input, byte[] bytes)
    {
        await input.Writer.WriteAsync(bytes.AsMemory(0, 4));
        var peek = await input.Reader.ReadAsync();
        input.Reader.AdvanceTo(peek.Buffer.Start, peek.Buffer.End);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FragmentedFormKeepsTheAlreadyBufferedPrefix(bool peekFirst, bool completeBeforeBinding)
    {
        var input = new Pipe(new PipeOptions(pauseWriterThreshold: 9, resumeWriterThreshold: 5));
        var bytes = Encoding.UTF8.GetBytes(Valid);
        if (peekFirst)
        {
            await PeekPrefixAsync(input, bytes);
            input.Writer.GetMemory(8192); // Force another segment.
        }
        var remaining = bytes.AsMemory(peekFirst ? 4 : 0);
        var firstWrite = input.Writer.WriteAsync(completeBeforeBinding ? remaining : remaining[..9]);
        if (completeBeforeBinding)
            await input.Writer.CompleteAsync();

        var request = PipeRequest(input.Reader, bytes.Length);
        var pending = FormRequest.ReadJsonAsync(request, AppJsonContext.Default.CreateDraftRequest);
        await firstWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (!completeBeforeBinding)
        {
            Assert.False(pending.IsCompleted);
            await input.Writer.WriteAsync(remaining[9..]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await input.Writer.CompleteAsync();
        }
        var form = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new CreateDraftRequest("post-42", "Test", "Content"), form);
        await input.Reader.CompleteAsync();
    }

    private static Request BufferedRequest(string body, CancellationToken token = default)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return PipeRequest(PipeReader.Create(new System.Buffers.ReadOnlySequence<byte>(bytes)), bytes.Length, token);
    }

    private static Request PipeRequest(PipeReader reader, int length, CancellationToken token = default)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = reader.AsStream(leaveOpen: true);
        context.Features.Set<IRequestBodyPipeFeature>(new BodyFeature(reader));
        context.Request.ContentLength = length;
        return new Request(context.Request, token);
    }

    private sealed record BodyFeature(PipeReader Reader) : IRequestBodyPipeFeature;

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
