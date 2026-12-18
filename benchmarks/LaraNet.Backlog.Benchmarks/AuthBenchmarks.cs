using BenchmarkDotNet.Attributes;
using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;

namespace Backlog.M17;

/// <summary>
/// M17: hashing at Laravel's defaults (config/hashing.php): bcrypt cost 12, and Argon2id with 65536 KiB, 4 passes,
/// 1 thread. PHP's numbers for the same work come from scripts/bench/php-hash-bench.php (password_hash/password_verify).
/// </summary>
[MemoryDiagnoser]
public class HashingBenchmarks
{
    private const string Password = "correct horse battery staple";
    private readonly IHasher _bcrypt = new HashManager(new HashingOptions()).Driver("bcrypt");
    private readonly IHasher _argon2id = new HashManager(new HashingOptions()).Driver("argon2id");
    private string _bcryptHash = null!;
    private string _argonHash = null!;

    [GlobalSetup]
    public void Setup()
    {
        _bcryptHash = _bcrypt.Make(Password);
        _argonHash = _argon2id.Make(Password);
        if (!_bcrypt.Check(Password, _bcryptHash) || !_argon2id.Check(Password, _argonHash) || !_bcryptHash.StartsWith("$2y$12$", StringComparison.Ordinal))
            throw new InvalidOperationException("hash check failed");
    }

    [Benchmark] public string BcryptMake() => _bcrypt.Make(Password);
    [Benchmark] public bool BcryptCheck() => _bcrypt.Check(Password, _bcryptHash);
    [Benchmark] public string Argon2idMake() => _argon2id.Make(Password);
    [Benchmark] public bool Argon2idCheck() => _argon2id.Check(Password, _argonHash);
}

[Authenticatable, HasApiTokens]
public sealed partial class BenchUser
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? RememberToken { get; set; }
    public string? ApiToken { get; set; }

    public BenchUser Copy() => new() { Id = Id, Name = Name, Email = Email, Password = Password, RememberToken = RememberToken, ApiToken = ApiToken };
}

/// <summary>
/// M17: the per-request cost of authenticating an API request, through the whole kernel in process (no socket):
/// no authentication; the publishing app's hand-written bearer check (Publishing.Data's <c>AuthorTokenAuthenticator</c>, an
/// HMAC token, as <c>AuthorAuthenticationMiddleware</c> runs it); the token guard (<c>api</c>, a SHA-256-hashed
/// <c>api_token</c> over an in-memory provider, <c>Requires.Auth("api")</c>); and the Sanctum guard (a personal access
/// token in the in-memory store, <c>Requires.Auth("sanctum")</c>). Each route answers with the user's name.
/// </summary>
/// <remarks>
/// P5: every route, the reference ones included, calls a scoped controller, resolved from the request scope exactly
/// as a generated dispatcher does (<c>services.GetRequiredService&lt;TController&gt;()</c>; the generator registers
/// controllers as scoped). That is how the publishing app serves every route, the hand-written check's included. Until
/// P5 the routes were closures over singletons, so the request scope stayed empty, and the guards' one scoped
/// resolution (<c>Auth()</c> links the request's <c>current_password</c> verifier) also paid for the scope's
/// resolved-service table, 184 B that a controller route has already paid. Through Kestrel and the web group (P5
/// record), that link costs 24 B on a controller route and 208 B on a closure route with no scoped service.
/// Closure routes are real too (<c>router.Get(path, (sp, request) =&gt; ...)</c>), so the <c>*Closure</c> benchmarks
/// keep P4's shape: the hand-written check and both guards as closures over singletons. Each guard is compared with
/// the hand-written check on the same kind of route; the records report both pairs.
/// </remarks>
[MemoryDiagnoser]
public class GuardBenchmarks
{
    private Application _app = null!;
    private Dictionary<string, string> _handHeaders = null!, _tokenHeaders = null!, _sanctumHeaders = null!;
    private const string ApiToken = "ada-api-token-0123456789";

    [GlobalSetup]
    public void Setup()
    {
        // Outside a local environment Application.Build requires APP_KEY (M17); a fixed benchmark key.
        Environment.SetEnvironmentVariable("APP_KEY", "base64:" + Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()));
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var users = new InMemoryUserProvider<BenchUser>(hasher,
        [
            new BenchUser { Id = 1, Name = "Ada", Email = "ada@example.com", Password = hasher.Make("password"), ApiToken = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ApiToken))) },
        ], static u => u.Copy(), static (u, key) => key switch
        {
            "email" => u.Email,
            "api_token" => u.ApiToken,
            _ => throw new ArgumentException(key),
        });
        var authenticator = new AuthorTokenAuthenticator("bench-signing-key");
        _app = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton(authenticator);
                s.AddScoped<GuardController>(); // as the route generator registers controllers
                s.AddAuth(o =>
                {
                    // No session guard here (the guards under test read a bearer token), so the default guard is the
                    // token guard and Sanctum checks no stateful guard first.
                    o.Provider("users", _ => users).TokenGuard("api", hash: true).SanctumGuard();
                    o.DefaultGuard = "api";
                    o.Sanctum.Guards.Clear();
                });
                s.AddSanctum();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/api/none", static (sp, request) => sp.GetRequiredService<GuardController>().None(request));
                router.Get("/api/hand", static (sp, request) => sp.GetRequiredService<GuardController>().Hand(request));
                router.Get("/api/token", static (sp, request) => sp.GetRequiredService<GuardController>().Show(request), Requires.Auth("api"));
                router.Get("/api/sanctum", static (sp, request) => sp.GetRequiredService<GuardController>().Show(request), Requires.Auth("sanctum"));
                // P4's shape: closures over singletons, so the request scope holds only what the guard resolves.
                router.Get("/closure/hand", static (sp, request) =>
                {
                    var result = sp.GetRequiredService<AuthorTokenAuthenticator>().Authenticate(request.Header("Authorization"));
                    if (!result.IsAuthenticated)
                        return ValueTask.FromResult(request.Unauthenticated());
                    request.SetUser(result.Author!);
                    return ValueTask.FromResult(Response.Text(result.Author!.Name));
                });
                router.Get("/closure/token", static (_, request) => ValueTask.FromResult(Response.Text(request.GetUser<BenchUser>()!.Name)), Requires.Auth("api"));
                router.Get("/closure/sanctum", static (_, request) => ValueTask.FromResult(Response.Text(request.GetUser<BenchUser>()!.Name)), Requires.Auth("sanctum"));
            }))
            .Build();
        var tokens = _app.Services.GetRequiredService<PersonalAccessTokens>();
        var created = tokens.CreateTokenAsync("users", "1", "bench").AsTask().GetAwaiter().GetResult();
        _handHeaders = new() { ["Authorization"] = "Bearer " + authenticator.CreateToken(1) };
        _tokenHeaders = new() { ["Authorization"] = "Bearer " + ApiToken };
        _sanctumHeaders = new() { ["Authorization"] = "Bearer " + created.PlainTextToken };
        foreach (var (path, headers) in new[]
                 {
                     ("/api/hand", _handHeaders), ("/api/token", _tokenHeaders), ("/api/sanctum", _sanctumHeaders),
                     ("/closure/hand", _handHeaders), ("/closure/token", _tokenHeaders), ("/closure/sanctum", _sanctumHeaders),
                 })
        {
            var response = _app.Kernel.HandleAsync(Request.Create("GET", path, headers: headers), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (response.StatusCode != 200)
                throw new InvalidOperationException($"{path}: {response.StatusCode}");
        }
    }

    [Benchmark(Baseline = true)] public ValueTask<Response> NoAuth() => _app.Kernel.HandleAsync(Request.Create("GET", "/api/none"), CancellationToken.None);
    [Benchmark] public ValueTask<Response> HandWrittenBearer() => _app.Kernel.HandleAsync(Request.Create("GET", "/api/hand", headers: _handHeaders), CancellationToken.None);
    [Benchmark] public ValueTask<Response> TokenGuard() => _app.Kernel.HandleAsync(Request.Create("GET", "/api/token", headers: _tokenHeaders), CancellationToken.None);
    [Benchmark] public ValueTask<Response> SanctumGuard() => _app.Kernel.HandleAsync(Request.Create("GET", "/api/sanctum", headers: _sanctumHeaders), CancellationToken.None);
    [Benchmark] public ValueTask<Response> HandWrittenBearerClosure() => _app.Kernel.HandleAsync(Request.Create("GET", "/closure/hand", headers: _handHeaders), CancellationToken.None);
    [Benchmark] public ValueTask<Response> TokenGuardClosure() => _app.Kernel.HandleAsync(Request.Create("GET", "/closure/token", headers: _tokenHeaders), CancellationToken.None);
    [Benchmark] public ValueTask<Response> SanctumGuardClosure() => _app.Kernel.HandleAsync(Request.Create("GET", "/closure/sanctum", headers: _sanctumHeaders), CancellationToken.None);
}

/// <summary>The controller behind every <see cref="GuardBenchmarks"/> route (scoped, as generated dispatchers resolve controllers).</summary>
public sealed class GuardController(AuthorTokenAuthenticator authenticator)
{
    public ValueTask<Response> None(Request request) => ValueTask.FromResult(Response.Text("Ada"));

    public ValueTask<Response> Hand(Request request)
    {
        var result = authenticator.Authenticate(request.Header("Authorization"));
        if (!result.IsAuthenticated)
            return ValueTask.FromResult(request.Unauthenticated());
        request.SetUser(result.Author!);
        return ValueTask.FromResult(Response.Text(result.Author!.Name));
    }

    public ValueTask<Response> Show(Request request) => ValueTask.FromResult(Response.Text(request.GetUser<BenchUser>()!.Name));
}
