using System.Diagnostics;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.Extensions.DependencyInjection;

var config = ManualConfig.Create(DefaultConfig.Instance)
    .AddJob(Job.ShortRun);

BenchmarkSwitcher.FromAssembly(typeof(RadixRouterBenchmarks).Assembly).Run(args, config);

[MemoryDiagnoser]
public class RadixRouterBenchmarks
{
    private RadixRouter _router = null!;

    [GlobalSetup]
    public void Setup()
    {
        _router = new RadixRouter();
        RouteHandler noop = static (_, _) => ValueTask.FromResult(Response.Empty(200));

        _router.Get("/health", noop);
        _router.Get("/api/v1/users", noop);
        _router.Get("/api/v1/users/me", noop);
        _router.Get("/api/v1/users/{id:int}", noop);
        _router.Get("/api/v1/users/{id:int}/posts/{postId:long}", noop);
        _router.Get("/api/v1/orders/{orderId:guid}", noop);
        _router.Post("/api/v1/users", noop);
        _router.Put("/api/v1/users/{id:int}", noop);
        _router.Delete("/api/v1/users/{id:int}", noop);

        for (var i = 0; i < 40; i++)
        {
            _router.Get($"/api/v1/resource{i}/items/{{id:int}}", noop);
        }
    }

    [Benchmark]
    public bool Match_StaticHealth()
    {
        return _router.Match("GET", "/health").IsMatch;
    }

    [Benchmark]
    public int Match_ParameterizedInt()
    {
        var match = _router.Match("GET", "/api/v1/users/42");
        return match.Values.GetInt("id");
    }

    [Benchmark]
    public long Match_MultiParam()
    {
        var match = _router.Match("GET", "/api/v1/users/42/posts/9876543210");
        return match.Values.GetInt("id") + match.Values.GetLong("postId");
    }

    [Benchmark]
    public bool Match_Miss404()
    {
        return _router.Match("GET", "/api/v1/does-not-exist").IsMatch;
    }
}

[MemoryDiagnoser]
public class HttpKernelBenchmarks
{
    private Application _app = null!;
    private Request _healthRequest = null!;
    private Request _userReadRequest = null!;
    private static readonly Response CachedOk = Response.Text("OK").Freeze();

    [GlobalSetup]
    public void Setup()
    {
        _app = Application.Configure()
            .WithServices(s =>
            {
                s.AddScoped<IBenchUserService, BenchUserService>();
                s.AddScoped<BenchTimingMiddleware>();
                s.AddScoped<BenchCorrelationMiddleware>();
                s.AddScoped<BenchAuthMiddleware>();
            })
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/health", static (_, _) => ValueTask.FromResult(CachedOk));

                r.Prefix("api/v1").Group(api =>
                {
                    api.Get("users/{id:int}", static (sp, req) =>
                    {
                        var id = req.RouteValues.GetInt("id");
                        var svc = sp.GetRequiredService<IBenchUserService>();
                        return ValueTask.FromResult(Response.Json(svc.GetById(id), BenchJsonContext.Default.BenchUserDto));
                    });

                    api.Middleware<BenchTimingMiddleware>()
                       .Middleware<BenchCorrelationMiddleware>()
                       .Middleware<BenchAuthMiddleware>()
                       .Group(secured =>
                       {
                           secured.Post("users", static async (sp, req) =>
                           {
                               var payload = await req.JsonAsync(BenchJsonContext.Default.BenchCreateUser, req.Aborted).ConfigureAwait(false);
                               var svc = sp.GetRequiredService<IBenchUserService>();
                               return Response.Json(svc.Create(payload!), BenchJsonContext.Default.BenchUserDto, 201);
                           });
                       });
                });
            }))
            .Build();

        _healthRequest = Request.Create("GET", "/health");
        _userReadRequest = Request.Create("GET", "/api/v1/users/42");
    }

    [Benchmark]
    public ValueTask<Response> Scenario1_Health_KernelOnly()
        => _app.Kernel.HandleAsync(_healthRequest, CancellationToken.None);

    [Benchmark]
    public ValueTask<Response> Scenario2_UserRead_KernelOnly()
        => _app.Kernel.HandleAsync(_userReadRequest, CancellationToken.None);

    [Benchmark]
    public ValueTask<Response> Scenario3_ComplexPipeline_3Middlewares()
    {
        var req = Request.Create(
            "POST",
            "/api/v1/users",
            body: "{\"name\":\"Alice\",\"email\":\"alice@laranet.dev\",\"role\":\"admin\"}");
        return _app.Kernel.HandleAsync(req, CancellationToken.None);
    }
}

public sealed record BenchUserDto(int Id, string Name, string Email, string Role);
public sealed record BenchCreateUser(string Name, string Email, string? Role = null);

public interface IBenchUserService
{
    BenchUserDto GetById(int id);
    BenchUserDto Create(BenchCreateUser req);
}

public sealed class BenchUserService : IBenchUserService
{
    private static int _id = 1000;
    public BenchUserDto GetById(int id) => new(id, "User 42", "user42@laranet.dev", "member");
    public BenchUserDto Create(BenchCreateUser req) => new(Interlocked.Increment(ref _id), req.Name, req.Email, req.Role ?? "member");
}

public sealed class BenchTimingMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var start = Stopwatch.GetTimestamp();
        var res = await next(request).ConfigureAwait(false);
        var us = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        return res.WithHeader("X-Response-Time-Us", us.ToString());
    }
}

public sealed class BenchCorrelationMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var cid = request.Header("X-Correlation-Id") ?? "req-default";
        var res = await next(request).ConfigureAwait(false);
        return res.WithHeader("X-Correlation-Id", cid);
    }
}

public sealed class BenchAuthMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var res = await next(request).ConfigureAwait(false);
        return res.WithHeader("X-Auth-Checked", "true");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BenchUserDto))]
[JsonSerializable(typeof(BenchCreateUser))]
internal sealed partial class BenchJsonContext : JsonSerializerContext;
