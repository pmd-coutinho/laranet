using LaraNet.Core.Web;
using LaraNet.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LaraNet.Tests.Sessions;

public sealed class SqliteSessionStoreTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"laranet_sess_{Guid.NewGuid():N}.sqlite");
    private readonly string _connStr;
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteSessionStore _store;

    public SqliteSessionStoreTests()
    {
        _connStr = $"Data Source={_dbPath}";
        _store = new SqliteSessionStore(() => new SqliteConnection(_connStr), "sessions", _clock, pruneOneIn: 0);
    }

    [Fact]
    public async Task Save_Load_Update_Destroy_And_Expiry_Work_On_Sqlite()
    {
        await _store.EnsureTableAsync();
        var nowUnix = _clock.GetUtcNow().ToUnixTimeSeconds();
        var id1 = Session.NewId();
        var id2 = Session.NewId();
        var state = new SessionState(id1, new Dictionary<string, string>(), [], [], nowUnix, nowUnix);
        state.Data["user"] = "alice";

        var saved = await _store.SaveAsync(state, _clock.GetUtcNow().AddMinutes(30), exists: false, CancellationToken.None);
        Assert.Equal(id1, saved);

        var loaded = await _store.LoadAsync(id1, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("alice", loaded!.Data["user"]);

        loaded.Data["user"] = "bob";
        Assert.Equal(id1, await _store.SaveAsync(loaded, _clock.GetUtcNow().AddMinutes(30), exists: true, CancellationToken.None));
        Assert.Equal("bob", (await _store.LoadAsync(id1, CancellationToken.None))!.Data["user"]);

        // Destroy revokes and update-only save does not re-insert
        await _store.DestroyAsync(id1, CancellationToken.None);
        Assert.Null(await _store.LoadAsync(id1, CancellationToken.None));
        Assert.Null(await _store.SaveAsync(loaded, _clock.GetUtcNow().AddMinutes(30), exists: true, CancellationToken.None));
        Assert.Null(await _store.LoadAsync(id1, CancellationToken.None));

        // Expiry & prune
        var exp = new SessionState(id2, new Dictionary<string, string>(), [], [], nowUnix, nowUnix);
        await _store.SaveAsync(exp, _clock.GetUtcNow().AddMinutes(5), exists: false, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await _store.LoadAsync(id2, CancellationToken.None));
        Assert.Equal(1, await _store.PruneAsync());
    }

    [Fact]
    public void FlashErrors_Clears_ErrorBag_When_Flashing_To_Default_Bag()
    {
        var session = new Session(null, _clock.GetUtcNow());
        session.FlashErrors(new() { ["code"] = ["Invalid code."] }, bag: "confirmTwoFactorAuthentication");
        Assert.Equal("confirmTwoFactorAuthentication", session.ErrorBag);

        session.FlashErrors(new() { ["email"] = ["Invalid email."] }, bag: "default");
        Assert.Null(session.ErrorBag);

        var state = session.ToState(_clock.GetUtcNow());
        Assert.False(state.Data.ContainsKey("_error_bag"));
        Assert.DoesNotContain("_error_bag", state.FlashOld);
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
