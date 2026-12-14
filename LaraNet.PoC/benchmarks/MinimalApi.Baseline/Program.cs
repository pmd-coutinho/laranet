using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PoC.Data;

var port = 8081;
var connectionString = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING");
var maxPoolSize = int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var envPool)
    ? envPool
    : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
var enableWorker = string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "1", StringComparison.Ordinal) ||
    string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "true", StringComparison.OrdinalIgnoreCase);
var workerPollMs = int.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_POLL_MS"), out var envPollMs) && envPollMs > 0
    ? envPollMs
    : 250;
var migrate = false;

for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPort))
    {
        port = parsedPort;
        i++;
    }
    else if (args[i] == "--connection-string" && i + 1 < args.Length)
    {
        connectionString = args[i + 1];
        i++;
    }
    else if (args[i] == "--db-max-pool-size" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPool))
    {
        maxPoolSize = parsedPool;
        i++;
    }
    else if (args[i] == "--enable-worker")
    {
        enableWorker = true;
    }
    else if (args[i] == "--worker-poll-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPollMs) && parsedPollMs > 0)
    {
        workerPollMs = parsedPollMs;
        i++;
    }
    else if (args[i] == "--migrate")
    {
        migrate = true;
    }
}

if (migrate && !string.IsNullOrWhiteSpace(connectionString))
{
    await PostDatabaseInitializer.MigrateAndSeedAsync(connectionString);
}

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, PublishingJsonContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, BaselineJsonContext.Default);
});

builder.Services.AddScoped<IUserService, InMemoryUserService>();
builder.Services.AddSingleton(_ => new AuthorTokenAuthenticator(
    Environment.GetEnvironmentVariable("LARANET_AUTH_SIGNING_KEY")));

if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Services.AddPublishingData(connectionString, maxPoolSize);
    if (enableWorker)
    {
        builder.Services.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(workerPollMs)
        }));
        builder.Services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<PublicationNotificationWorker>());
    }
}
else
{
    builder.Services.AddInMemoryPublishingData();
}

var app = builder.Build();
var duplicateSlugError = new ErrorResponse("Post slug already exists.");
var invalidJson = Results.Json(new ErrorResponse("Invalid JSON request payload."), PublishingJsonContext.Default.ErrorResponse, statusCode: 400);
var unsupportedMedia = Results.Json(new ErrorResponse("Expected a JSON content type."), PublishingJsonContext.Default.ErrorResponse, statusCode: 415);
var internalError = Results.Json(new ErrorResponse("Internal Server Error"), PublishingJsonContext.Default.ErrorResponse, statusCode: 500);

// Scenario 1: Plaintext Baseline
app.MapGet("/health", () => Results.Text("OK", "text/plain; charset=utf-8"));

// Runtime GC / allocation diagnostics endpoint for benchmark harness
app.MapGet("/_diagnostics/gc", () =>
{
    var payload = $"{{\"totalAllocatedBytes\":{GC.GetTotalAllocatedBytes(precise: true)},\"gen0\":{GC.CollectionCount(0)},\"gen1\":{GC.CollectionCount(1)},\"gen2\":{GC.CollectionCount(2)},\"pauseTicks\":{GC.GetTotalPauseDuration().Ticks},\"heapBytes\":{GC.GetTotalMemory(false)},\"threadCount\":{ThreadPool.ThreadCount},\"pendingWorkItems\":{ThreadPool.PendingWorkItemCount}}}";
    return Results.Text(payload, "application/json; charset=utf-8");
});

// Database pool & SQL diagnostics endpoint for benchmark harness
app.MapGet("/_diagnostics/db", (HttpContext context, DbDiagnosticsTracker tracker) =>
{
    context.Response.Headers["X-Data-Mode"] = "minimal";
    return Results.Json(tracker.Snapshot(), PublishingJsonContext.Default.DbDiagnosticsSnapshot);
});

// Background notification worker & receiver diagnostics endpoint
app.MapGet("/_diagnostics/notifications", (IServiceProvider services, DeduplicatingNotificationReceiver receiver) =>
{
    var workerEnabled = services.GetServices<IHostedService>().Any(static s => s is PublicationNotificationWorker);
    return Results.Json(receiver.Snapshot(workerEnabled), PublishingJsonContext.Default.NotificationDiagnosticsSnapshot);
});

if (!string.IsNullOrWhiteSpace(connectionString))
    app.MapPublishingEndpoints();

// Scenario 2: Parameterized JSON Read
app.MapGet("/api/v1/users/{id:int}", (int id, IUserService users) =>
{
    var user = users.GetById(id);
    return Results.Json(user, BaselineJsonContext.Default.UserDto);
});

// M1: Persistent Post Lookup (200 hit / 404 miss)
app.MapGet("/api/v1/posts/{slug}", async (string slug, IPostStore posts, CancellationToken ct) =>
{
    var post = await posts.FindBySlugAsync(slug, ct);
    return post is null
        ? Results.Text("Not Found", "text/plain; charset=utf-8", statusCode: 404)
        : Results.Json(post, PublishingJsonContext.Default.Post);
});

// Use the same JSON metadata, rules and error shapes as the LaraNet draft endpoint.
// Resolve the scoped store only after input has passed validation.
app.MapPost("/api/v1/posts", async (HttpContext context, CancellationToken ct) =>
{
    try
    {
        if (!context.Request.HasJsonContentType())
            return context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
                ? invalidJson
                : unsupportedMedia;

        CreatePostRequest? payload;
        try
        {
            payload = await JsonSerializer.DeserializeAsync(context.Request.Body, PublishingJsonContext.Default.CreatePostRequest, ct);
        }
        catch (JsonException)
        {
            return invalidJson;
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            return Results.Json(new ErrorResponse("Unable to read request body."), PublishingJsonContext.Default.ErrorResponse, statusCode: ex.StatusCode);
        }

        if (payload is null)
            return invalidJson;
        if (payload.Validate() is { Count: > 0 } errors)
            return Results.Json(new FormErrors(errors), BaselineJsonContext.Default.FormErrors, statusCode: 422);

        var posts = context.RequestServices.GetRequiredService<IPostStore>();
        var result = await posts.CreateDraftAsync(payload, ct);
        return result.IsConflict
            ? Results.Json(duplicateSlugError, PublishingJsonContext.Default.ErrorResponse, statusCode: 409)
            : Results.Json(result.Post!, PublishingJsonContext.Default.Post, statusCode: 201);
    }
    catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
    {
        var correlationId = context.Request.Headers["X-Correlation-Id"].ToString();
        if (string.IsNullOrEmpty(correlationId) || correlationId.Length > 128 ||
            correlationId.AsSpan().ContainsAnyExceptInRange('!', '~'))
            correlationId = context.TraceIdentifier;
        Console.Error.WriteLine($"Unhandled request failure {correlationId} {error}");
        context.Response.Headers["X-Correlation-Id"] = correlationId;
        return internalError;
    }
});

// Scenario 3: Complex Pipeline (3 chained filters/middlewares) + Scoped DI + JSON Body + 201 Created
app.MapPost("/api/v1/users", (CreateUserRequest payload, IUserService users) =>
{
    var created = users.Create(payload);
    return Results.Json(created, BaselineJsonContext.Default.UserDto, statusCode: 201);
})
.AddEndpointFilter(async (ctx, next) =>
{
    // Middleware 1: Request Timing
    var start = Stopwatch.GetTimestamp();
    var result = await next(ctx);
    var elapsedUs = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    ctx.HttpContext.Response.Headers["X-Response-Time-Us"] = elapsedUs.ToString();
    return result;
})
.AddEndpointFilter(async (ctx, next) =>
{
    // Middleware 2: Correlation ID
    var correlationId = ctx.HttpContext.Request.Headers.TryGetValue("X-Correlation-Id", out var val)
        ? val.ToString()
        : "req-default";
    ctx.HttpContext.Items["CorrelationId"] = correlationId;
    var result = await next(ctx);
    ctx.HttpContext.Response.Headers["X-Correlation-Id"] = correlationId;
    return result;
})
.AddEndpointFilter(async (ctx, next) =>
{
    // Middleware 3: Auth check
    var apiKey = ctx.HttpContext.Request.Headers.TryGetValue("X-Api-Key", out var val)
        ? val.ToString()
        : null;
    if (string.Equals(apiKey, "invalid", StringComparison.Ordinal))
        return Results.Text("Invalid API key.", "text/plain; charset=utf-8", statusCode: 401);

    ctx.HttpContext.Items["AuthUser"] = apiKey ?? "benchmark-user";
    var result = await next(ctx);
    ctx.HttpContext.Response.Headers["X-Auth-Checked"] = "true";
    return result;
});

Console.WriteLine($"Minimal API Baseline running on http://localhost:{port}");
await app.RunAsync();

public sealed record UserDto(int Id, string Name, string Email, string Role);
public sealed record FormErrors(Dictionary<string, string[]> Errors);
public sealed record CreateUserRequest(string Name, string Email, string? Role = null);

public interface IUserService
{
    UserDto GetById(int id);
    UserDto Create(CreateUserRequest request);
}

public sealed class InMemoryUserService : IUserService
{
    private static int _nextId = 1000;

    public UserDto GetById(int id)
        => new(id, $"User {id}", $"user{id}@laranet.dev", "member");

    public UserDto Create(CreateUserRequest request)
    {
        var id = Interlocked.Increment(ref _nextId);
        return new UserDto(id, request.Name, request.Email, request.Role ?? "member");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserDto))]
[JsonSerializable(typeof(FormErrors))]
[JsonSerializable(typeof(CreateUserRequest))]
internal sealed partial class BaselineJsonContext : JsonSerializerContext;
