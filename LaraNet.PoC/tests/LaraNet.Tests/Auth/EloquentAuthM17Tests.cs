using System.Data.Common;
using System.Net;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using LaraNet.Data.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PoC.Data;
using Xunit;

namespace LaraNet.Tests.Auth;

[Authenticatable, HasApiTokens]
public sealed partial class M17DbUser
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? RememberToken { get; set; }
}

public sealed class M17DbContext(DbContextOptions<M17DbContext> options) : DbContext(options)
{
    public DbSet<M17DbUser> Users => Set<M17DbUser>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var user = model.Entity<M17DbUser>().ToTable("users");
        user.Property(u => u.Id).HasColumnName("id");
        user.Property(u => u.Name).HasColumnName("name");
        user.Property(u => u.Email).HasColumnName("email");
        user.Property(u => u.Password).HasColumnName("password");
        user.Property(u => u.RememberToken).HasColumnName("remember_token");
    }
}

/// <summary>
/// M17 on PostgreSQL: the EF Core user provider (Laravel's <c>eloquent</c> driver) with a generated
/// <c>[Authenticatable]</c> model, and Sanctum's <c>personal_access_tokens</c> table. The host takes a free port.
/// </summary>
public sealed class EloquentAuthM17Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _dataSource = null!;
    private static readonly HashManager Hasher = new(new HashingOptions { BcryptRounds = 5 });

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        _dataSource = NpgsqlDataSource.Create(_schema.ConnectionString);
        await using var command = _dataSource.CreateCommand("""
            CREATE TABLE users (id serial PRIMARY KEY, name text NOT NULL, email text NOT NULL UNIQUE, password text NOT NULL, remember_token varchar(100) NULL);
            INSERT INTO users (name, email, password) VALUES
              ('Ada', 'ada@example.com', '$2y$04$CZdZDAkSIYuzEtjrMqFb4eTvKgTs2kn44LViHAexUp666MgZC/g.W'),
              ('Grace', 'grace@example.com', '$2y$04$CZdZDAkSIYuzEtjrMqFb4eTvKgTs2kn44LViHAexUp666MgZC/g.W');
            """);
        await command.ExecuteNonQueryAsync();
        await new PostgresPersonalAccessTokenStore(_dataSource).EnsureTableAsync();
    }

    public async Task DisposeAsync()
    {
        await _dataSource.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private M17DbContext Context() => new(new DbContextOptionsBuilder<M17DbContext>().UseNpgsql(_dataSource).Options);

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    [Fact]
    public async Task EloquentProvider_FindsUsersWithGeneratedQueries_SavesTokens_AndRehashesOnLogin()
    {
        // The seeded hash is Laravel's Hash::make('password') at cost 4 (from a conformance/m17-laravel run).
        await using var db = Context();
        var provider = new EloquentUserProvider<M17DbContext, M17DbUser>(db, Hasher);
        Assert.Equal("Ada", (await provider.RetrieveByIdAsync("1"))!.Name);
        Assert.Null(await provider.RetrieveByIdAsync("x'; DROP TABLE users; --"));
        Assert.Null(await provider.RetrieveByIdAsync("99"));
        var grace = await provider.RetrieveByCredentialsAsync(Credentials.Of(("email", "grace@example.com"), ("password", "ignored")));
        Assert.Equal(2, grace!.Id);
        Assert.Null(await provider.RetrieveByCredentialsAsync(Credentials.Of(("password", "password"))));
        Assert.Null(await provider.RetrieveByCredentialsAsync(Credentials.Of(("email", "grace@example.com"), ("name", "Ada"))));
        await Assert.ThrowsAsync<ArgumentException>(async () => await provider.RetrieveByCredentialsAsync(Credentials.Of(("is_admin", "1"))));

        Assert.True(await provider.ValidateCredentialsAsync(grace, Credentials.Of(("password", "password"))));
        Assert.False(await provider.ValidateCredentialsAsync(grace, Credentials.Of(("password", "Password"))));

        await provider.UpdateRememberTokenAsync(grace, "remember-me-token");
        Assert.Equal("remember-me-token", await ScalarAsync("SELECT remember_token FROM users WHERE id = 2"));
        Assert.Equal(2, (await provider.RetrieveByTokenAsync("2", "remember-me-token"))!.Id);
        Assert.Null(await provider.RetrieveByTokenAsync("2", "remember-me-tokeN"));

        // rehash_on_login: cost 4 < the configured 5, so the hash is replaced and saved.
        await provider.RehashPasswordIfRequiredAsync(grace, Credentials.Of(("password", "password")));
        var rehashed = await ScalarAsync("SELECT password FROM users WHERE id = 2");
        Assert.StartsWith("$2y$05$", rehashed);
        Assert.True(Hasher.Check("password", rehashed!));
    }

    [Fact]
    public async Task SessionGuardAndSanctum_OverEfCoreAndThePersonalAccessTokensTable()
    {
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<DbDataSource>(_dataSource);
                s.AddDbContext<M17DbContext>(o => o.UseNpgsql(_dataSource));
                s.AddWeb();
                s.AddCache();
                s.AddHashing(o => o.BcryptRounds = 5);
                s.AddAuth(o => o.EloquentProvider<M17DbContext, M17DbUser>().SessionGuard("web").SanctumGuard());
                s.AddSanctum();
                s.AddPostgresPersonalAccessTokens();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Web().Group(web =>
                {
                    web.Get("/login", static (_, request) => ValueTask.FromResult(Response.Html("<input name=\"_token\" value=\"" + request.Session().Token + "\">"))).Name("login");
                    web.Post("/login", static async (_, request) =>
                    {
                        var form = (await FormBinding.ReadAsync(request)).Form!;
                        return await request.Auth().AttemptAsync(Credentials.Of(("email", form["email"].ToString()), ("password", form["password"].ToString())), remember: true)
                            ? Response.Text("in") : Response.Text("out", 422);
                    });
                    web.Get("/me", static (_, request) => ValueTask.FromResult(Response.Text("me:" + request.GetUser<M17DbUser>()!.Name)), Requires.Auth());
                });
                router.Get("/api/user", static (_, request) => ValueTask.FromResult(Response.Text(
                    $"api:{request.GetUser<M17DbUser>()!.Name}:{request.GetUser<M17DbUser>()!.TokenCan("read")}:{request.GetUser<M17DbUser>()!.TokenCan("write")}")), Requires.Auth("sanctum"));
            }))
            .Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/login");
        await browser.PostFormAsync("/login", [new("email", "ada@example.com"), new("password", "password")]);
        Assert.Equal("in", browser.LastBody);
        await browser.GetAsync("/me");
        Assert.Equal("me:Ada", browser.LastBody);
        Assert.Equal(60, (await ScalarAsync("SELECT remember_token FROM users WHERE id = 1"))!.Length);
        Assert.StartsWith("$2y$05$", await ScalarAsync("SELECT password FROM users WHERE id = 1")); // rehashed on login

        var tokens = app.Services.GetRequiredService<PersonalAccessTokens>();
        var created = await tokens.CreateTokenAsync("users", "1", "cli", ["read"]);
        var secret = created.PlainTextToken[(created.PlainTextToken.IndexOf('|') + 1)..];
        Assert.Equal(TokenGuard.Sha256(secret), await ScalarAsync($"SELECT token FROM personal_access_tokens WHERE id = {created.AccessToken.Id}"));
        Assert.Equal("[\"read\"]", await ScalarAsync($"SELECT abilities FROM personal_access_tokens WHERE id = {created.AccessToken.Id}"));
        Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM personal_access_tokens WHERE token LIKE '%{secret[..10]}%'"));

        var api = new Browser(client);
        await api.GetAsync("/api/user", m => m.Headers.TryAddWithoutValidation("Authorization", "Bearer " + created.PlainTextToken));
        Assert.Equal("api:Ada:True:False", api.LastBody);
        Assert.NotNull(await ScalarAsync($"SELECT last_used_at FROM personal_access_tokens WHERE id = {created.AccessToken.Id}"));
        Assert.Single(await tokens.TokensAsync("users", "1"));
        Assert.Equal(1, await tokens.Store.DeleteForTokenableAsync("users", "1"));
        using (var revoked = await api.GetAsync("/api/user", m => m.Headers.TryAddWithoutValidation("Authorization", "Bearer " + created.PlainTextToken)))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }
}
