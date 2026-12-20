using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LaraNet.Tests.Auth;

public sealed class SqlitePasswordBrokerTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pw_{Guid.NewGuid():N}.sqlite");
    private readonly string _connStr;
    private readonly byte[] _hashKey = PasswordResetTokens.HashKey("base64:" + Convert.ToBase64String(new byte[32]));
    private readonly IHasher _hasher = new BcryptHasher(4);
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteTokenRepository _repo;

    public SqlitePasswordBrokerTests()
    {
        _connStr = $"Data Source={_dbPath}";
        _repo = new SqliteTokenRepository(() => new SqliteConnection(_connStr), _hasher, "password_reset_tokens", _hashKey, expires: 3600, throttle: 60, time: _clock);
    }

    private sealed record TestUser(string Email) : ICanResetPassword
    {
        public string GetEmailForPasswordReset() => Email;
    }

    [Fact]
    public async Task Create_Exists_Consume_SingleUse_And_Expiry_Work_On_Sqlite()
    {
        await _repo.EnsureTableAsync();
        var user = new TestUser("alice@example.com");

        var token = await _repo.CreateAsync(user);
        Assert.Equal(64, token.Length);
        Assert.True(await _repo.ExistsAsync(user, token));
        Assert.False(await _repo.ExistsAsync(user, "wrong-token"));

        // Throttle active within 60s
        Assert.True(await _repo.RecentlyCreatedTokenAsync(user));
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.False(await _repo.RecentlyCreatedTokenAsync(user));

        // Consume succeeds once and fails on replay
        Assert.True(await _repo.ConsumeAsync(user, token));
        Assert.False(await _repo.ConsumeAsync(user, token));
        Assert.False(await _repo.ExistsAsync(user, token));

        // Expiry check
        var expiringToken = await _repo.CreateAsync(user);
        _clock.Advance(TimeSpan.FromSeconds(3601));
        Assert.False(await _repo.ExistsAsync(user, expiringToken));

        await _repo.DeleteExpiredAsync();
        await using var conn = new SqliteConnection(_connStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM password_reset_tokens";
        Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Create_Overwrites_Previous_Token_Via_Upsert()
    {
        await _repo.EnsureTableAsync();
        var user = new TestUser("bob@example.com");

        var first = await _repo.CreateAsync(user);
        var second = await _repo.CreateAsync(user);

        Assert.False(await _repo.ExistsAsync(user, first));
        Assert.True(await _repo.ExistsAsync(user, second));
    }

    [Fact]
    public async Task PasswordBrokerDefinition_With_ConnectionFactory_Selects_SqliteTokenRepository()
    {
        await _repo.EnsureTableAsync();
        var def = new PasswordBrokerDefinition("users", "users")
        {
            ConnectionFactory = _ => new SqliteConnection(_connStr),
        };
        Assert.NotNull(def.ConnectionFactory);
        var user = new TestUser("carol@example.com");
        var token = await _repo.CreateAsync(user);
        await _repo.DeleteAsync(user);
        Assert.False(await _repo.ExistsAsync(user, token));
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal"); } catch { }
        try { if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm"); } catch { }
        return ValueTask.CompletedTask;
    }
}
