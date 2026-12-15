using System.Buffers.Text;
using System.Security.Cryptography;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace LaraNet.Testing.Http;

/// <summary>
/// Reads and writes the session a test's cookies carry, through the application's own <see cref="ISessionStore"/> and
/// cookie key: <c>WithSession</c>, <c>ActingAs</c> and the automatic CSRF token write it before a request, and
/// <c>AssertSessionHas</c> reads what the response saved.
/// </summary>
internal sealed class SessionAccess(IServiceProvider services, IDictionary<string, string> cookies)
{
    private readonly WebOptions? _options = services.GetService<WebOptions>();
    private readonly CookieProtector? _protector = services.GetService<CookieProtector>();

    /// <summary>True when the application has sessions (<c>services.AddWeb()</c>).</summary>
    public bool Available => _options is not null && _protector is not null && services.GetService<ISessionStore>() is not null;

    public string CookieName => _options?.SessionCookieName ?? "laranet_session";

    private DateTimeOffset Now => (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    /// <summary>The session the cookies carry now, or null.</summary>
    public Task<SessionState?> CurrentAsync(CancellationToken ct)
        => cookies.TryGetValue(CookieName, out var cookie) ? LoadAsync(cookie, ct) : Task.FromResult<SessionState?>(null);

    /// <summary>The session behind an encrypted session cookie value, or null.</summary>
    public async Task<SessionState?> LoadAsync(string? encryptedCookie, CancellationToken ct)
    {
        if (!Available || !_protector!.TryDecrypt(CookieName, encryptedCookie, out var reference))
            return null;
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        return await store.LoadAsync(reference, ct).ConfigureAwait(false);
    }

    /// <summary>The current session, or a new one saved in the store and set in the cookies.</summary>
    public async Task<(SessionState State, bool Created)> EnsureAsync(CancellationToken ct)
    {
        if (await CurrentAsync(ct).ConfigureAwait(false) is { } current)
            return (current, false);
        var now = Now.ToUnixTimeMilliseconds();
        var state = new SessionState(NewId(), new Dictionary<string, string>(StringComparer.Ordinal) { [Session.TokenKey] = NewId() }, [], [], now, now);
        await SaveAsync(state, exists: false, ct).ConfigureAwait(false);
        return (state, true);
    }

    /// <summary>Changes the current session (or a new one) and saves it.</summary>
    public async Task UpdateAsync(Action<SessionState> change, CancellationToken ct)
    {
        var (state, created) = await EnsureAsync(ct).ConfigureAwait(false);
        var copy = state with { Data = new Dictionary<string, string>(state.Data, StringComparer.Ordinal), LastActivity = Now.ToUnixTimeMilliseconds() };
        change(copy);
        await SaveAsync(copy, exists: true, ct).ConfigureAwait(false);
        _ = created;
    }

    private async Task SaveAsync(SessionState state, bool exists, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var value = await store.SaveAsync(state, Now + _options!.IdleTimeout, exists, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The session store refused to save the test session.");
        cookies[CookieName] = _protector!.Encrypt(CookieName, value);
    }

    /// <summary>The session a response saved: the one its session cookie names, read from the store right after the response.</summary>
    public async Task<SessionState?> SnapshotAsync(IReadOnlyList<KeyValuePair<string, string>> responseHeaders, CancellationToken ct)
    {
        if (!Available)
            return null;
        foreach (var (name, value) in responseHeaders)
        {
            if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) &&
                SetCookieHeaderValue.TryParse(value, out var cookie) && cookie.Name.Equals(CookieName) && cookie.Value.Length > 0)
                return await LoadAsync(cookie.Value.Value, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>A session ID in the framework's format: 256 random bits, base64url.</summary>
    private static string NewId()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }
}
