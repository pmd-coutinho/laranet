using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Hashing;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// Laravel's <c>tests/Auth/AuthDatabaseTokenRepositoryTest.php</c> (Laravel 12.77), test by test, against a real
/// <c>password_reset_tokens</c> table in a throwaway PostgreSQL schema where the PHP test mocks the connection; then
/// the token format, Laravel's own rows (a token Laravel hashed is accepted) and <c>CacheTokenRepository</c>.
/// </summary>
public sealed class TokenRepositoryM17Tests : IAsyncLifetime
{
    private static readonly HashManager Hasher = AuthTestApp.Hasher;
    private static readonly byte[] Key = PasswordResetTokens.HashKey("key");

    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));

    private sealed class User(string email) : ICanResetPassword
    {
        public string GetEmailForPasswordReset() => email;
    }

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _db = new NpgsqlDataSourceBuilder(_schema.ConnectionString).Build();
        await Repo().EnsureTableAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    // getRepo(): new DatabaseTokenRepository($connection, $hasher, 'table', 'key') with the default 3600 and 60.
    private DatabaseTokenRepository Repo(int expires = 3600, int throttle = 60) => new(_db, Hasher, "password_reset_tokens", Key, expires, throttle, _time);

    private async Task InsertAsync(string email, string hash, DateTime? createdAt)
    {
        await using var command = _db.CreateCommand("INSERT INTO password_reset_tokens (email, token, created_at) VALUES ($1, $2, $3)");
        command.Parameters.Add(new NpgsqlParameter { Value = email });
        command.Parameters.Add(new NpgsqlParameter { Value = hash });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)createdAt ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Timestamp });
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<(string Email, string Token, DateTime? CreatedAt)>> RowsAsync()
    {
        var rows = new List<(string, string, DateTime?)>();
        await using var command = _db.CreateCommand("SELECT email, token, created_at FROM password_reset_tokens ORDER BY email");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2)));
        return rows;
    }

    // timestamp(0) without time zone: Laravel writes UTC wall-clock time with no zone.
    private DateTime Now => DateTime.SpecifyKind(_time.GetUtcNow().UtcDateTime, DateTimeKind.Unspecified);

    [Fact]
    public async Task CreateInsertsNewRecordIntoTable()
    {
        await InsertAsync("email", "old-hash", Now.AddMinutes(-5));
        var token = await Repo().CreateAsync(new User("email"));

        Assert.True(token.Length > 1);
        var row = Assert.Single(await RowsAsync()); // the old row is deleted first
        Assert.Equal("email", row.Email);
        Assert.NotEqual(token, row.Token);
        Assert.True(Hasher.Check(token, row.Token));
        Assert.Equal(new DateTime(2026, 12, 16, 10, 0, 0), row.CreatedAt);
    }

    [Fact]
    public async Task ExistReturnsFalseIfNoRowFoundForUser()
        => Assert.False(await Repo().ExistsAsync(new User("email"), "token"));

    [Fact]
    public async Task ExistReturnsFalseIfRecordIsExpired()
    {
        await InsertAsync("email", Hasher.Make("token"), Now.AddSeconds(-300000));
        Assert.False(await Repo().ExistsAsync(new User("email"), "token"));
    }

    [Fact]
    public async Task ExistReturnsTrueIfValidRecordExists()
    {
        await InsertAsync("email", Hasher.Make("token"), Now.AddMinutes(-10));
        Assert.True(await Repo().ExistsAsync(new User("email"), "token"));
    }

    [Fact]
    public async Task ExistReturnsFalseIfInvalidToken()
    {
        await InsertAsync("email", Hasher.Make("token"), Now.AddMinutes(-10));
        Assert.False(await Repo().ExistsAsync(new User("email"), "wrong-token"));
    }

    [Fact]
    public async Task RecentlyCreatedReturnsFalseIfNoRowFoundForUser()
        => Assert.False(await Repo().RecentlyCreatedTokenAsync(new User("email")));

    [Fact]
    public async Task RecentlyCreatedReturnsTrueIfRecordIsRecentlyCreated()
    {
        await InsertAsync("email", "hashed-token", Now.AddSeconds(-59));
        Assert.True(await Repo().RecentlyCreatedTokenAsync(new User("email")));
    }

    [Fact]
    public async Task RecentlyCreatedReturnsFalseIfValidRecordExists()
    {
        await InsertAsync("email", "hashed-token", Now.AddSeconds(-61));
        Assert.False(await Repo().RecentlyCreatedTokenAsync(new User("email")));
    }

    [Fact]
    public async Task DeleteMethodDeletesByToken()
    {
        await InsertAsync("email", "hashed-token", Now);
        await InsertAsync("other", "hashed-token", Now);
        await Repo().DeleteAsync(new User("email"));
        Assert.Equal("other", Assert.Single(await RowsAsync()).Email);
    }

    [Fact]
    public async Task DeleteExpiredMethodDeletesExpiredTokens()
    {
        await InsertAsync("expired", "hashed-token", Now.AddSeconds(-3601));
        await InsertAsync("valid", "hashed-token", Now.AddSeconds(-3599));
        await Repo().DeleteExpiredAsync();
        Assert.Equal("valid", Assert.Single(await RowsAsync()).Email);
    }

    // Beyond the PHP test.

    [Fact]
    public async Task The_expiry_and_throttle_edges_are_Carbons_isPast_and_isFuture_and_a_zero_throttle_never_throttles()
    {
        await InsertAsync("email", Hasher.Make("token"), Now.AddSeconds(-3600));
        Assert.True(await Repo().ExistsAsync(new User("email"), "token")); // created + 3600 == now: not past
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await Repo().ExistsAsync(new User("email"), "token"));

        await Repo().DeleteAsync(new User("email"));
        await InsertAsync("email", "hash", Now.AddSeconds(-60));
        Assert.False(await Repo().RecentlyCreatedTokenAsync(new User("email"))); // created + 60 == now: not future
        await Repo().DeleteAsync(new User("email"));
        await InsertAsync("email", "hash", Now);
        Assert.False(await Repo(throttle: 0).RecentlyCreatedTokenAsync(new User("email")));
    }

    [Fact]
    public async Task A_row_without_created_at_is_expired_and_not_recent()
    {
        await InsertAsync("email", Hasher.Make("token"), null);
        Assert.False(await Repo().ExistsAsync(new User("email"), "token"));
        Assert.False(await Repo().RecentlyCreatedTokenAsync(new User("email")));
    }

    // createNewToken(): hash_hmac('sha256', Str::random(40), $this->hashKey), 64 lowercase hex digits.
    [Fact]
    public void Tokens_are_64_hex_digits_of_an_hmac_and_the_key_is_app_key_decoded()
    {
        var token = Repo().CreateNewToken();
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.NotEqual(token, Repo().CreateNewToken());
        Assert.Equal(Convert.FromBase64String(AuthTestApp.AppKeyValue[7..]), PasswordResetTokens.HashKey(AuthTestApp.AppKeyValue));
        Assert.Equal("plain-key"u8.ToArray(), PasswordResetTokens.HashKey("plain-key"));
    }

    [Fact]
    public void Table_names_are_checked()
    {
        Assert.Throws<ArgumentException>(() => new DatabaseTokenRepository(_db, Hasher, "tokens; drop table x", Key));
        Assert.Equal("auth.password_reset_tokens", new DatabaseTokenRepository(_db, Hasher, "auth.password_reset_tokens", Key).Table);
    }

    // CacheTokenRepository: [hash, 'Y-m-d H:i:s'] under hash('sha256', $email), for $expires seconds.
    [Fact]
    public async Task The_cache_repository_keeps_the_hash_and_time_under_the_sha256_of_the_email()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddCache();
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<CacheManager>().Store();
        var repository = new CacheTokenRepository(cache, Hasher, Key, expires: 3600, throttle: 60, time: _time);
        var user = new User("ada@example.com");

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ada@example.com"))), CacheTokenRepository.CacheKey(user));
        Assert.False(await repository.ExistsAsync(user, "x"));
        var token = await repository.CreateAsync(user);
        var record = await cache.GetAsync<string[]>(CacheTokenRepository.CacheKey(user));
        Assert.NotNull(record);
        Assert.True(Hasher.Check(token, record[0]));
        Assert.Equal("2026-12-16 10:00:00", record[1]);

        Assert.True(await repository.ExistsAsync(user, token));
        Assert.False(await repository.ExistsAsync(user, "wrong"));
        Assert.True(await repository.RecentlyCreatedTokenAsync(user));
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.False(await repository.RecentlyCreatedTokenAsync(user));
        await repository.DeleteAsync(user);
        Assert.False(await repository.ExistsAsync(user, token));

        var second = await repository.CreateAsync(user);
        _time.Advance(TimeSpan.FromSeconds(3601));
        Assert.False(await repository.ExistsAsync(user, second));
    }

    // ------------------------------------------------------------------ review m1, n1: concurrency

    private const int Racers = 8;

    // Review m1: a reset token is spent once, even by concurrent resets. Laravel checks it (exists), runs the callback,
    // then deletes it, so all of them pass; LaraNet spends it before the callback.
    [Fact]
    public async Task Concurrent_resets_with_one_token_reset_the_password_once()
    {
        var users = new M17AccountProvider(Hasher, new M17Account { Id = 1, Name = "Ada", Email = "ada@example.com", Password = Hasher.Make("old") });
        var broker = new PasswordBroker(Repo(), users, timeboxDuration: TimeSpan.Zero, time: _time);
        var token = await Repo().CreateAsync(users.Stored(1)!);
        var callbacks = 0;

        var statuses = await Task.WhenAll(Enumerable.Range(0, Racers).Select(i => Task.Run(async () => await broker.ResetAsync(
            Credentials.Of(("email", "ada@example.com"), ("password", "new-" + i), ("token", token)),
            async (_, _) =>
            {
                Interlocked.Increment(ref callbacks);
                await Task.Delay(100); // saving the password takes time; without the atomic spend every racer gets in
            }))));

        Assert.Equal(1, statuses.Count(static s => s == PasswordBroker.PasswordReset));
        Assert.Equal(Racers - 1, statuses.Count(static s => s == PasswordBroker.InvalidToken));
        Assert.Equal(1, callbacks);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Concurrent_consumes_of_one_token_let_exactly_one_win_in_the_database_and_the_cache()
    {
        var user = new User("ada@example.com");
        var token = await Repo().CreateAsync(user);
        var won = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Task.Run(async () => await Repo().ConsumeAsync(user, token))));
        Assert.Equal(1, won.Count(static w => w));
        Assert.False(await Repo().ExistsAsync(user, token));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddCache();
        await using var provider = services.BuildServiceProvider();
        var cache = new CacheTokenRepository(provider.GetRequiredService<CacheManager>().Store(), Hasher, Key, time: _time);
        var cached = await cache.CreateAsync(user);
        Assert.False(await cache.ConsumeAsync(user, "wrong"));
        won = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Task.Run(async () => await cache.ConsumeAsync(user, cached))));
        Assert.Equal(1, won.Count(static w => w));
        Assert.False(await cache.ExistsAsync(user, cached));
        // A new token for the same user is not blocked by the spent one.
        var next = await cache.CreateAsync(user);
        Assert.True(await cache.ConsumeAsync(user, next));
    }

    // A token that is wrong, expired, or replaced by a newer one is not consumed, and the row stays.
    [Fact]
    public async Task Consume_refuses_a_wrong_expired_or_replaced_token_and_keeps_the_row()
    {
        var user = new User("ada@example.com");
        var old = await Repo().CreateAsync(user);
        var current = await Repo().CreateAsync(user);
        Assert.False(await Repo().ConsumeAsync(user, old));
        Assert.False(await Repo().ConsumeAsync(user, "wrong"));
        Assert.Single(await RowsAsync());
        _time.Advance(TimeSpan.FromSeconds(3601));
        Assert.False(await Repo().ConsumeAsync(user, current));
        Assert.Single(await RowsAsync());
    }

    // Review n1: concurrent requests for one address each write a token; none fails on the primary key (Laravel's
    // delete-then-insert answers some of them with a duplicate key error). The last one written is the valid one.
    [Fact]
    public async Task Concurrent_creates_for_one_address_never_fail_on_the_primary_key()
    {
        var user = new User("ada@example.com");
        var tokens = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Task.Run(async () => await Repo().CreateAsync(user))));
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(1, tokens.Count(t => Hasher.Check(t, row.Token)));
    }
}
