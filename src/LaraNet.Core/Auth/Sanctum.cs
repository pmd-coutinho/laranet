using System.Collections.Concurrent;
using System.Globalization;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Support;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Sanctum's <c>personal_access_tokens</c> row. <see cref="Token"/> is the SHA-256 of the plain token, never the token
/// itself; the plain token is shown once, in <see cref="NewAccessToken"/>.
/// </summary>
public sealed class PersonalAccessToken : IAccessToken
{
    public long Id { get; set; }

    /// <summary><c>tokenable_type</c>: which kind of user owns the token (see <see cref="SanctumOptions.TokenableType"/>).</summary>
    public string TokenableType { get; set; } = string.Empty;

    /// <summary><c>tokenable_id</c>: the owner's identifier.</summary>
    public string TokenableId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary><c>token</c>: 64 lowercase hex characters, the SHA-256 of the plain token.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary><c>abilities</c>: <c>["*"]</c> for every ability.</summary>
    public IReadOnlyList<string> Abilities { get; set; } = AllAbilities;

    // P5: one shared, read-only ["*"] for every token that does not set its own (a collection expression typed as
    // IReadOnlyList allocates a fresh list for each new row, including each one a store reads back).
    internal static readonly IReadOnlyList<string> AllAbilities = Array.AsReadOnly(new[] { "*" });

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary><c>can($ability)</c>: the token has the ability, or <c>*</c>.</summary>
    public bool Can(string ability)
    {
        // in_array('*', $abilities) || array_key_exists($ability, array_flip($abilities)), without LINQ.
        var abilities = Abilities;
        for (var i = 0; i < abilities.Count; i++)
        {
            var granted = abilities[i];
            if (string.Equals(granted, "*", StringComparison.Ordinal) || string.Equals(granted, ability, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary><c>cant($ability)</c>.</summary>
    public bool Cant(string ability) => !Can(ability);
}

/// <summary>Sanctum's <c>NewAccessToken</c>: the stored row and the plain token (<c>id|token</c>), shown once.</summary>
public sealed record NewAccessToken(PersonalAccessToken AccessToken, string PlainTextToken);

/// <summary>Where personal access tokens are kept. LaraNet.Data has the EF Core table; this package has an in-memory store.</summary>
public interface IPersonalAccessTokenStore
{
    /// <summary>Inserts a token row and returns it with its ID.</summary>
    ValueTask<PersonalAccessToken> CreateAsync(PersonalAccessToken token, CancellationToken ct = default);

    /// <summary><c>PersonalAccessToken::find($id)</c>.</summary>
    ValueTask<PersonalAccessToken?> FindAsync(long id, CancellationToken ct = default);

    /// <summary><c>where('token', $hash)-&gt;first()</c>.</summary>
    ValueTask<PersonalAccessToken?> FindByHashAsync(string hash, CancellationToken ct = default);

    /// <summary>Sets <c>last_used_at</c>.</summary>
    ValueTask UpdateLastUsedAtAsync(long id, DateTimeOffset at, CancellationToken ct = default);

    /// <summary><c>$user-&gt;tokens</c>.</summary>
    ValueTask<IReadOnlyList<PersonalAccessToken>> ForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default);

    /// <summary><c>$token-&gt;delete()</c>.</summary>
    ValueTask<bool> DeleteAsync(long id, CancellationToken ct = default);

    /// <summary><c>$user-&gt;tokens()-&gt;delete()</c>.</summary>
    ValueTask<int> DeleteForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default);

    /// <summary><c>sanctum:prune-expired</c>: deletes tokens that expired before <paramref name="before"/>.</summary>
    ValueTask<int> PruneExpiredAsync(DateTimeOffset before, CancellationToken ct = default);
}

/// <summary>Personal access tokens in memory: tests, demos and the AOT proof.</summary>
public sealed class InMemoryPersonalAccessTokenStore : IPersonalAccessTokenStore
{
    private readonly ConcurrentDictionary<long, PersonalAccessToken> _tokens = new();
    private long _nextId;

    public ValueTask<PersonalAccessToken> CreateAsync(PersonalAccessToken token, CancellationToken ct = default)
    {
        token.Id = Interlocked.Increment(ref _nextId);
        var stored = Copy(token);
        stored.Abilities = Freeze(token.Abilities); // P5: the stored row's abilities are read-only, so copies share them
        _tokens[token.Id] = stored;
        return ValueTask.FromResult(token);
    }

    public ValueTask<PersonalAccessToken?> FindAsync(long id, CancellationToken ct = default)
        => ValueTask.FromResult(_tokens.TryGetValue(id, out var token) ? Copy(token) : null);

    public ValueTask<PersonalAccessToken?> FindByHashAsync(string hash, CancellationToken ct = default)
    {
        foreach (var (_, token) in _tokens)
        {
            if (token.Token == hash)
                return ValueTask.FromResult<PersonalAccessToken?>(Copy(token));
        }
        return ValueTask.FromResult<PersonalAccessToken?>(null);
    }

    public ValueTask UpdateLastUsedAtAsync(long id, DateTimeOffset at, CancellationToken ct = default)
    {
        if (_tokens.TryGetValue(id, out var token))
            token.LastUsedAt = at;
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<PersonalAccessToken>> ForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default)
        => ValueTask.FromResult<IReadOnlyList<PersonalAccessToken>>(_tokens.Values
            .Where(t => t.TokenableType == tokenableType && t.TokenableId == tokenableId).OrderBy(t => t.Id).Select(Copy).ToList());

    public ValueTask<bool> DeleteAsync(long id, CancellationToken ct = default) => ValueTask.FromResult(_tokens.TryRemove(id, out _));

    public ValueTask<int> DeleteForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default)
    {
        var count = 0;
        foreach (var token in _tokens.Values.Where(t => t.TokenableType == tokenableType && t.TokenableId == tokenableId).ToList())
            count += _tokens.TryRemove(token.Id, out _) ? 1 : 0;
        return ValueTask.FromResult(count);
    }

    public ValueTask<int> PruneExpiredAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        var count = 0;
        foreach (var token in _tokens.Values.Where(t => t.ExpiresAt is { } expires && expires < before).ToList())
            count += _tokens.TryRemove(token.Id, out _) ? 1 : 0;
        return ValueTask.FromResult(count);
    }

    // A copy shares the stored row's abilities: they are a read-only list (Freeze), so a caller can replace them on
    // its copy but never change the stored ones.
    private static PersonalAccessToken Copy(PersonalAccessToken t) => new()
    {
        Id = t.Id, TokenableType = t.TokenableType, TokenableId = t.TokenableId, Name = t.Name, Token = t.Token,
        Abilities = t.Abilities, LastUsedAt = t.LastUsedAt, ExpiresAt = t.ExpiresAt, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt,
    };

    private static IReadOnlyList<string> Freeze(IReadOnlyList<string> abilities)
        => ReferenceEquals(abilities, PersonalAccessToken.AllAbilities) ? abilities : Array.AsReadOnly(abilities.ToArray());
}

/// <summary>
/// Sanctum's <c>HasApiTokens</c> operations: <c>createToken</c>, <c>tokens</c> and <c>findToken</c>. Inject it
/// (registered by <c>services.AddSanctum()</c>). Tokens are 40 random letters and digits plus a CRC32 checksum, with
/// <see cref="SanctumOptions.TokenPrefix"/> in front; only their SHA-256 is stored.
/// </summary>
public sealed class PersonalAccessTokens(IPersonalAccessTokenStore store, AuthOptions options, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The store.</summary>
    public IPersonalAccessTokenStore Store => store;

    /// <summary>
    /// <c>$user-&gt;createToken($name, $abilities, $expiresAt)</c>: the plain token is
    /// <c>&lt;id&gt;|&lt;prefix&gt;&lt;40 characters&gt;&lt;crc32b&gt;</c>.
    /// </summary>
    public async ValueTask<NewAccessToken> CreateTokenAsync(string tokenableType, string tokenableId, string name,
        IEnumerable<string>? abilities = null, DateTimeOffset? expiresAt = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tokenableType);
        ArgumentException.ThrowIfNullOrEmpty(tokenableId);
        ArgumentNullException.ThrowIfNull(name);
        var plain = GenerateTokenString();
        var now = _time.GetUtcNow();
        var token = await store.CreateAsync(new PersonalAccessToken
        {
            TokenableType = tokenableType,
            TokenableId = tokenableId,
            Name = name,
            Token = TokenGuard.Sha256(plain),
            Abilities = abilities?.ToArray() ?? PersonalAccessToken.AllAbilities,
            ExpiresAt = expiresAt,
            CreatedAt = now,
            UpdatedAt = now,
        }, ct).ConfigureAwait(false);
        return new NewAccessToken(token, token.Id.ToString(CultureInfo.InvariantCulture) + "|" + plain);
    }

    /// <summary><c>createToken</c> for a user of the provider <paramref name="provider"/> (its <c>tokenable_type</c>).</summary>
    public ValueTask<NewAccessToken> CreateTokenAsync(object user, IUserProvider userProvider, string name,
        IEnumerable<string>? abilities = null, DateTimeOffset? expiresAt = null, string provider = "users", CancellationToken ct = default)
        => CreateTokenAsync(TokenableType(provider), userProvider.GetAuthIdentifier(user), name, abilities, expiresAt, ct);

    /// <summary><c>$user-&gt;tokens</c>.</summary>
    public ValueTask<IReadOnlyList<PersonalAccessToken>> TokensAsync(string tokenableType, string tokenableId, CancellationToken ct = default)
        => store.ForTokenableAsync(tokenableType, tokenableId, ct);

    /// <summary>The <c>tokenable_type</c> written for users of <paramref name="provider"/>.</summary>
    public string TokenableType(string provider = "users") => options.Sanctum.TokenableType ?? provider;

    /// <summary><c>generateTokenString()</c>: prefix, 40 random letters and digits, and their CRC32 (<c>hash('crc32b')</c>).</summary>
    public string GenerateTokenString()
    {
        var entropy = Str.Random(40);
        return options.Sanctum.TokenPrefix + entropy + Crc32.HashHex(entropy);
    }

    /// <summary>
    /// <c>PersonalAccessToken::findToken($token)</c>: <c>id|secret</c> looks the row up by ID and compares the hash in
    /// fixed time; a token without <c>|</c> is looked up by its hash.
    /// </summary>
    public ValueTask<PersonalAccessToken?> FindTokenAsync(string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        return FindTokenAsync(token, 0, token.Length, ct);
    }

    /// <summary><see cref="FindTokenAsync(string, CancellationToken)"/> for the token <c>text.AsSpan(start, length)</c>, read in place.</summary>
    internal ValueTask<PersonalAccessToken?> FindTokenAsync(string text, int start, int length, CancellationToken ct)
    {
        var token = text.AsSpan(start, length);
        var bar = token.IndexOf('|');
        if (bar < 0)
            return store.FindByHashAsync(TokenGuard.Sha256(token), ct);
        if (!long.TryParse(token[..bar], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return default;
        // P5: a store that answers at once (in memory, a cache) needs no async step here.
        var pending = store.FindAsync(id, ct);
        if (pending.IsCompletedSuccessfully)
        {
            var instance = pending.Result;
            return new ValueTask<PersonalAccessToken?>(
                instance is not null && MatchesSecret(instance.Token, token[(bar + 1)..]) ? instance : null);
        }
        return AwaitFind(pending, text, start + bar + 1, length - bar - 1);
    }

    private static async ValueTask<PersonalAccessToken?> AwaitFind(ValueTask<PersonalAccessToken?> pending, string text, int secretStart, int secretLength)
    {
        var instance = await pending.ConfigureAwait(false);
        if (instance is null)
            return null;
        return MatchesSecret(instance.Token, text.AsSpan(secretStart, secretLength)) ? instance : null;
    }

    // The stored hash against the SHA-256 of the secret, in fixed time (hash_equals). Not inline in the async method:
    // a stackalloc cannot cross an await.
    // P5: the digest is written as its 64 lowercase hex digits on the stack and compared with the stored text as
    // UTF-16, in fixed time (FixedTime.AreEqual: no early exit, vectorised). That is hash_equals over the text: a
    // stored value that is not exactly those 64 characters (upper case, another length, a non-hex or non-ASCII
    // character) never matches, as hex digits are ASCII. Only the stored hash's length is branched on, as hash_equals
    // does; never the presented token.
    // A null stored hash (a custom store's row without one) never matches, as hash_equals(null, ...) fails in PHP.
    [System.Runtime.CompilerServices.SkipLocalsInit]
    internal static bool MatchesSecret(string? storedHash, ReadOnlySpan<char> secret)
    {
        if (storedHash is null)
            return false;
        Span<byte> digest = stackalloc byte[32];
        TokenGuard.WriteSha256(secret, digest);
        Span<char> hex = stackalloc char[64];
        Convert.TryToHexStringLower(digest, hex, out _);
        return storedHash.Length == hex.Length
               && FixedTime.AreEqual(
                   System.Runtime.InteropServices.MemoryMarshal.AsBytes(storedHash.AsSpan()),
                   System.Runtime.InteropServices.MemoryMarshal.AsBytes((ReadOnlySpan<char>)hex));
    }
}

/// <summary>Sanctum's <c>Guard</c>: the session for a first-party SPA, then a Bearer personal access token.</summary>
internal static class SanctumGuard
{
    internal const string TokenItemKey = "LaraNet.Auth.AccessToken";

    public static async ValueTask<object?> AuthenticateAsync(AuthManager auth, GuardDefinition definition, Request request, IUserProvider? provider)
    {
        foreach (var name in auth.Options.Sanctum.Guards)
        {
            if (await auth.Guard(name).UserAsync().ConfigureAwait(false) is { } sessionUser)
            {
                (sessionUser as IHasApiTokens)?.WithAccessToken(TransientToken.Instance);
                request.SetItem(TokenItemKey, TransientToken.Instance);
                return sessionUser;
            }
        }

        // The token is read in place in the Authorization header: the plain token is never copied into a string.
        if (provider is null || !BasicCredentials.TryFindBearerToken(request, out var header, out var start, out var length)
            || !IsValidBearerToken(header.AsSpan(start, length)))
            return null;
        var tokens = request.Services.GetService<PersonalAccessTokens>()
                     ?? throw new InvalidOperationException("The sanctum guard needs services.AddSanctum().");
        var accessToken = await tokens.FindTokenAsync(header, start, length, request.Aborted).ConfigureAwait(false);
        var time = request.Services.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = time.GetUtcNow();
        if (accessToken is null || !IsValidAccessToken(accessToken, auth.Options.Sanctum, now)
            || accessToken.TokenableType != tokens.TokenableType(definition.Provider ?? "users"))
            return null;

        var user = await provider.RetrieveByIdAsync(accessToken.TokenableId, request.Aborted).ConfigureAwait(false);
        if (user is null)
            return null;
        (user as IHasApiTokens)?.WithAccessToken(accessToken);
        request.SetItem(TokenItemKey, accessToken);
        auth.Dispatch(accessToken, static t => new TokenAuthenticated(t));
        if (auth.Options.Sanctum.TrackLastUsedAt)
            await tokens.Store.UpdateLastUsedAtAsync(accessToken.Id, now, request.Aborted).ConfigureAwait(false);
        return user;
    }

    // Guard::isValidBearerToken for integer keys: "id|secret" needs digits before the bar and a non-empty secret.
    private static bool IsValidBearerToken(ReadOnlySpan<char> token)
    {
        var bar = token.IndexOf('|');
        if (bar < 0)
            return token.Length > 0;
        if (bar == 0 || bar == token.Length - 1)
            return false;
        foreach (var c in token[..bar])
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        return true;
    }

    private static bool IsValidAccessToken(PersonalAccessToken token, SanctumOptions options, DateTimeOffset now)
        => (options.Expiration is not { } minutes || token.CreatedAt > now.AddMinutes(-minutes))
           && (token.ExpiresAt is not { } expires || expires > now);
}

/// <summary>Dedicated Sanctum guard instance: avoids closure allocation of <see cref="RequestGuard"/>.</summary>
internal sealed class SanctumRequestGuard(GuardDefinition definition, IUserProvider? provider, AuthManager auth) : IGuard
{
    private object? _user;
    private bool _resolved;

    public string Name => definition.Name;
    public IUserProvider? Provider => provider;
    public bool HasUser => _user is not null;

    public async ValueTask<object?> UserAsync()
    {
        if (_user is not null || _resolved)
            return _user;
        _resolved = true;
        _user = await SanctumGuard.AuthenticateAsync(auth, definition, auth.Request, provider).ConfigureAwait(false);
        if (_user is not null)
            auth.OnUser(this, _user);
        return _user;
    }

    public async ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials)
        => await SanctumGuard.AuthenticateAsync(auth, definition, auth.Request, provider).ConfigureAwait(false) is not null;

    public void SetUser(object user)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _resolved = true;
        auth.OnUser(this, user);
    }

    public void ForgetUser()
    {
        _user = null;
        auth.OnUser(this, null);
    }
}

public static class AccessTokenRequestExtensions
{
    /// <summary>
    /// <c>$request-&gt;user()-&gt;currentAccessToken()</c>: the token that authenticated this request through Sanctum
    /// (a <see cref="TransientToken"/> for a session), or null.
    /// </summary>
    public static IAccessToken? CurrentAccessToken(this Request request) => request.GetItem<IAccessToken>(SanctumGuard.TokenItemKey);

    /// <summary><c>$request-&gt;user()-&gt;tokenCan($ability)</c>: false without a token.</summary>
    public static bool TokenCan(this Request request, string ability) => request.CurrentAccessToken()?.Can(ability) == true;

    /// <summary><c>tokenCant($ability)</c>.</summary>
    public static bool TokenCant(this Request request, string ability) => !request.TokenCan(ability);
}

/// <summary>CRC-32 (IEEE 802.3), PHP's <c>hash('crc32b', ...)</c>.</summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    /// <summary>The CRC-32 of the UTF-8 bytes of <paramref name="value"/>, as 8 lowercase hex digits.</summary>
    public static string HashHex(string value)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(value))
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return (crc ^ 0xFFFFFFFFu).ToString("x8", CultureInfo.InvariantCulture);
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }
}
