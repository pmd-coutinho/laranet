using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Cache.Redis;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Logging;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

// M25 AOT proof: the request layer with no reflection. Laravel's default global middleware with TrustProxies and
// TrustHosts configured, CORS from options, a JSON body trimmed before it is bound to a source-generated type,
// cache.headers by name, the file and Redis session stores with typed values, Context in a queued job, and logging.
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

var temp = Directory.CreateTempSubdirectory("laranet-m25-aot-").FullName;
try
{
    // -- The global stack -------------------------------------------------------------------------------------------
    var cors = new CorsOptions { SupportsCredentials = true };
    cors.AllowedOrigins.Clear();
    cors.AllowedOrigins.Add("https://app.test");
    await using var app = Application.Configure()
        .WithServices(s =>
        {
            s.AddSingleton(new ApplicationEnvironment("production"));
            s.AddSingleton(cors);
            s.AddSingleton<Ledger>();
            s.AddQueue(q => q.AddSync());
        })
        .WithMiddleware(static m => m.TrustProxies(at: ["10.0.0.0/8"]).TrustHosts(at: ["^app\\.test$"], subdomains: false))
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/whoami", static (_, request) => ValueTask.FromResult(Response.Text($"{request.Ip()}|{request.Scheme()}|{request.Host()}")));
            router.Post("/api/signup", static async (_, request) =>
            {
                var form = await request.JsonAsync(ProofJson.Default.Signup);
                return Response.Text($"[{form!.Name}]|[{form.Password}]|{form.Nickname ?? "null"}");
            });
            router.Middleware("cache.headers:public;max_age=60;etag").Group(static g =>
                g.Get("/cached", static (_, _) => ValueTask.FromResult(Response.Text("hello"))));
            router.Get("/dispatch", static async (services, _) =>
            {
                Context.Add("trace", "abc");
                Context.AddHidden("token", "hidden");
                await services.GetRequiredService<IBus>().Dispatch(new ProbeJob());
                return Response.Text(Context.Has("from_job") ? "leaked" : "isolated");
            });
        }))
        .Build();

    async Task<(int Status, string Body, IHeaderDictionary Headers)> Send(string method, string url, string? peer = null,
        Dictionary<string, string>? headers = null, string? json = null)
    {
        var uri = new Uri(url);
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Host = new HostString(uri.Authority);
        context.Request.Path = uri.AbsolutePath;
        context.Request.QueryString = new QueryString(uri.Query);
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer ?? "203.0.113.5");
        foreach (var (name, value) in headers ?? [])
            context.Request.Headers[name] = value;
        if (json is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        context.Response.Body = new MemoryStream();
        var response = await app.Kernel.HandleAsync(new Request(context.Request), CancellationToken.None);
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()), context.Response.Headers);
    }

    var forged = new Dictionary<string, string> { ["X-Forwarded-For"] = "1.2.3.4", ["X-Forwarded-Proto"] = "https", ["X-Forwarded-Host"] = "app.test" };
    Check((await Send("GET", "http://app.test/whoami", "203.0.113.5", forged)).Body == "203.0.113.5|http|app.test", "untrusted proxy ignored");
    Check((await Send("GET", "http://app.test/whoami", "10.1.2.3", forged)).Body == "1.2.3.4|https|app.test", "trusted proxy read");
    Check((await Send("GET", "http://evil.test/whoami")).Status == 404, "TrustHosts");
    Check((await Send("GET", "http://app.test/whoami", "10.1.2.3", new() { ["X-Forwarded-Host"] = "evil.test" })).Status == 404, "TrustHosts after the proxy");
    Check((await Send("GET", "http://app.test/whoami%FF")).Status == 400, "ValidatePathEncoding");

    var signup = await Send("POST", "http://app.test/api/signup", json: """{"name":"  Ada  ","password":" secret ","nickname":""}""",
        headers: new() { ["Origin"] = "https://app.test" });
    Check(signup.Body == "[Ada]|[ secret ]|null", "TrimStrings and ConvertEmptyStringsToNull on JSON: " + signup.Body);
    Check(signup.Headers.AccessControlAllowOrigin == "https://app.test" && signup.Headers.AccessControlAllowCredentials == "true", "CORS allowed origin");
    var preflight = await Send("OPTIONS", "http://app.test/api/signup", headers: new() { ["Origin"] = "https://evil.test", ["Access-Control-Request-Method"] = "POST" });
    Check(preflight.Status == 204 && !preflight.Headers.ContainsKey("Access-Control-Allow-Origin"), "CORS refuses another origin");

    var cached = await Send("GET", "http://app.test/cached");
    Check(cached.Headers.ETag == "\"b5e9c1ad071b3e7fc779cfaa5e523818\"" && cached.Headers.CacheControl == "max-age=60, public", "cache.headers");
    Check((await Send("GET", "http://app.test/cached", headers: new() { ["If-None-Match"] = cached.Headers.ETag! })).Status == 304, "304");

    // -- Context into a queued job ------------------------------------------------------------------------------------
    Check((await Send("GET", "http://app.test/dispatch")).Body == "isolated", "job context stays in the job");
    var ledger = app.Services.GetRequiredService<Ledger>();
    Check(ledger.Seen == """{"trace":"abc"}|{"token":"hidden"}""", "job context: " + ledger.Seen);

    // -- Sessions -----------------------------------------------------------------------------------------------------
    var session = new SessionProbe();
    var files = new FileSessionStore(Path.Combine(temp, "sessions"), TimeSpan.FromHours(2));
    Check(await session.RoundTripAsync(files), "file session store");
    Check(await files.LoadAsync("../../etc/passwd", default) is null, "file store refuses a tampered ID");
    var redisConfiguration = Environment.GetEnvironmentVariable("LARANET_REDIS") ?? "127.0.0.1:6379";
    await using (var redis = await ConnectionMultiplexer.ConnectAsync(redisConfiguration))
    {
        var prefix = "laranet_m25_aot_" + Guid.NewGuid().ToString("N") + ":";
        Check(await session.RoundTripAsync(new RedisSessionStore(redis, prefix)), "Redis session store");
        foreach (var key in redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: prefix + "*"))
            await redis.GetDatabase().KeyDeleteAsync(key);
    }

    // -- Logging ------------------------------------------------------------------------------------------------------
    var logPath = Path.Combine(temp, "logs", "laravel.log");
    var services = new ServiceCollection();
    services.AddSingleton(new ConfigRepository(new Dictionary<string, object?>
    {
        ["logging"] = new Dictionary<string, object?>
        {
            ["default"] = "single",
            ["channels"] = new Dictionary<string, object?>
            {
                ["single"] = new Dictionary<string, object?> { ["driver"] = "single", ["path"] = logPath, ["replace_placeholders"] = true },
            },
        },
    }));
    services.AddLogChannels();
    await using (var provider = services.BuildServiceProvider())
    {
        using var scope = Context.BeginScope();
        Context.Add("request_id", "r-1");
        Context.AddHidden("secret", "never-logged");
        provider.GetRequiredService<ILogger<SessionProbe>>().LogWarning("Order {Id} late", 7);
        Log.WithContext(new Dictionary<string, object?> { ["user"] = 3 });
        Log.Info("Hello {name}", new Dictionary<string, object?> { ["name"] = "Ada" });
    }
    var lines = File.ReadAllLines(logPath);
    Check(lines.Length == 2 && lines[0].EndsWith("WARNING: Order 7 late {\"Id\":7} {\"request_id\":\"r-1\"}", StringComparison.Ordinal), "MEL line: " + string.Join(" / ", lines));
    Check(lines.Length == 2 && lines[1].EndsWith("INFO: Hello Ada {\"user\":3,\"name\":\"Ada\"} {\"request_id\":\"r-1\"}", StringComparison.Ordinal), "Log line: " + string.Join(" / ", lines));
    Check(!File.ReadAllText(logPath).Contains("never-logged", StringComparison.Ordinal), "hidden context never logged");
}
finally
{
    Directory.Delete(temp, recursive: true);
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("FAILED: " + string.Join("; ", failures));
    return 1;
}
Console.WriteLine("OK: default global middleware, CORS, TrimStrings on JSON, cache.headers, sessions (file, Redis), Context in a job, log channels");
return 0;

public sealed record Signup(string? Name, string? Password, string? Nickname);

public sealed record Cart(string[] Items, int Count);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Signup))]
[JsonSerializable(typeof(Cart))]
public sealed partial class ProofJson : JsonSerializerContext;

public sealed class Ledger
{
    public string? Seen { get; set; }
}

public sealed class ProbeJob : Job, IShouldQueue
{
    public void Handle(Ledger ledger)
    {
        ledger.Seen = LineFormatter.Json(Context.All()) + "|" + LineFormatter.Json(Context.AllHidden());
        Context.Add("from_job", true);
    }
}

public sealed class SessionProbe
{
    public async Task<bool> RoundTripAsync(ISessionStore store)
    {
        var state = new SessionState(NewId(), new Dictionary<string, string>
        {
            ["cart"] = System.Text.Json.JsonSerializer.Serialize(new Cart(["book"], 1), ProofJson.Default.Cart),
        }, ["cart"], [], 0, 0);
        if (await store.SaveAsync(state, DateTimeOffset.UtcNow.AddHours(1), exists: false, default) != state.Id)
            return false;
        var loaded = await store.LoadAsync(state.Id, default);
        var cart = loaded is null ? null : System.Text.Json.JsonSerializer.Deserialize(loaded.Data["cart"], ProofJson.Default.Cart);
        await store.DestroyAsync(state.Id, default);
        return cart is { Count: 1 } && cart.Items[0] == "book" && await store.LoadAsync(state.Id, default) is null;
    }

    private static string NewId()
    {
        Span<byte> bytes = stackalloc byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }
}
