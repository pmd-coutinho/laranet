using System.Collections.Concurrent;
using System.Runtime.Intrinsics;
using LaraNet.Core.Hashing;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>UserProvider</c> contract: how a guard finds and checks users. Users are <see cref="object"/> so a
/// provider can serve any type; derive from <see cref="UserProvider{TUser}"/> for a typed one. Credentials are the
/// keys and values Laravel passes to <c>Auth::attempt</c>: <c>["email"] = ..., ["password"] = ...</c>.
/// </summary>
public interface IUserProvider
{
    /// <summary><c>retrieveById</c>.</summary>
    ValueTask<object?> RetrieveByIdAsync(string identifier, CancellationToken ct = default);

    /// <summary><c>retrieveByToken</c>: the user with this identifier whose remember token equals <paramref name="token"/> (compared in fixed time).</summary>
    ValueTask<object?> RetrieveByTokenAsync(string identifier, string token, CancellationToken ct = default);

    /// <summary><c>updateRememberToken</c>: stores <paramref name="token"/> on the user and saves it.</summary>
    ValueTask UpdateRememberTokenAsync(object user, string token, CancellationToken ct = default);

    /// <summary><c>retrieveByCredentials</c>: matches every credential except those whose key contains <c>password</c>.</summary>
    ValueTask<object?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default);

    /// <summary><c>validateCredentials</c>: checks <c>credentials["password"]</c> against the user's hash.</summary>
    ValueTask<bool> ValidateCredentialsAsync(object user, IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default);

    /// <summary><c>rehashPasswordIfRequired</c>: rehashes and saves when the hash needs it, or always with <paramref name="force"/>.</summary>
    ValueTask RehashPasswordIfRequiredAsync(object user, IReadOnlyDictionary<string, string?> credentials, bool force = false, CancellationToken ct = default);

    /// <summary>The user's identifier as the session stores it (<c>getAuthIdentifier</c>).</summary>
    string GetAuthIdentifier(object user);

    /// <summary>The user's password hash (<c>getAuthPassword</c>), or null.</summary>
    string? GetAuthPassword(object user);

    /// <summary>The user's remember token (<c>getRememberToken</c>), or null.</summary>
    string? GetRememberToken(object user);

    /// <summary>Sets the remember token on the user object (<c>setRememberToken</c>) without saving it.</summary>
    void SetRememberToken(object user, string? token);

    /// <summary>
    /// Stores a new password hash on the user object (Laravel's <c>forceFill(['password' =&gt; $hash])</c>) without
    /// saving it. <see cref="UserProvider{TUser}"/> implements it; other providers throw.
    /// </summary>
    void SetAuthPassword(object user, string hash)
        => throw new NotSupportedException($"{GetType().Name} cannot change a password: derive it from UserProvider<TUser> or implement SetAuthPassword.");

    /// <summary>
    /// Saves the user (Eloquent's <c>save()</c>): after a password reset or an email verification.
    /// <see cref="UserProvider{TUser}"/> implements it; other providers throw.
    /// </summary>
    ValueTask SaveAsync(object user, CancellationToken ct = default)
        => throw new NotSupportedException($"{GetType().Name} cannot save users: derive it from UserProvider<TUser> or implement SaveAsync.");
}

/// <summary>
/// A typed <see cref="IUserProvider"/>. The user accessors default to the user's <see cref="IAuthenticatable"/>
/// implementation; override them for a type that does not implement it. <see cref="ValidateCredentialsAsync"/> checks
/// the password with the <see cref="IHasher"/>, as <c>EloquentUserProvider</c> does.
/// </summary>
public abstract class UserProvider<TUser>(IHasher hasher) : IUserProvider where TUser : class
{
    /// <summary>The hasher that checks and rehashes passwords.</summary>
    protected IHasher Hasher { get; } = hasher ?? throw new ArgumentNullException(nameof(hasher));

    public abstract ValueTask<TUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default);

    public abstract ValueTask<TUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default);

    /// <summary>Saves a user whose remember token or password hash changed.</summary>
    protected abstract ValueTask SaveAsync(TUser user, CancellationToken ct);

    /// <summary>The fixed-time comparison of <c>retrieveByToken</c> over <see cref="RetrieveByIdAsync(string, CancellationToken)"/>.</summary>
    public virtual async ValueTask<TUser?> RetrieveByTokenAsync(string identifier, string token, CancellationToken ct = default)
    {
        var user = await RetrieveByIdAsync(identifier, ct).ConfigureAwait(false);
        if (user is null)
            return null;
        var remember = GetRememberToken(user);
        return !string.IsNullOrEmpty(remember) && FixedTime.AreEqual(remember, token) ? user : null;
    }

    public virtual async ValueTask UpdateRememberTokenAsync(TUser user, string token, CancellationToken ct = default)
    {
        SetRememberToken(user, token);
        await SaveAsync(user, ct).ConfigureAwait(false);
    }

    public virtual ValueTask<bool> ValidateCredentialsAsync(TUser user, IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        if (!credentials.TryGetValue("password", out var plain) || plain is null)
            return ValueTask.FromResult(false);
        var hashed = GetAuthPassword(user);
        return ValueTask.FromResult(hashed is not null && Hasher.Check(plain, hashed));
    }

    public virtual async ValueTask RehashPasswordIfRequiredAsync(TUser user, IReadOnlyDictionary<string, string?> credentials, bool force = false, CancellationToken ct = default)
    {
        if (!force && !Hasher.NeedsRehash(GetAuthPassword(user) ?? string.Empty))
            return;
        if (!credentials.TryGetValue("password", out var plain) || plain is null)
            return;
        SetAuthPassword(user, Hasher.Make(plain));
        await SaveAsync(user, ct).ConfigureAwait(false);
    }

    public virtual string GetAuthIdentifier(TUser user) => AsAuthenticatable(user).GetAuthIdentifier();

    public virtual string? GetAuthPassword(TUser user) => AsAuthenticatable(user).GetAuthPassword();

    public virtual void SetAuthPassword(TUser user, string hash) => AsAuthenticatable(user).SetAuthPassword(hash);

    public virtual string? GetRememberToken(TUser user) => AsAuthenticatable(user).GetRememberToken();

    public virtual void SetRememberToken(TUser user, string? token) => AsAuthenticatable(user).SetRememberToken(token);

    private static IAuthenticatable AsAuthenticatable(TUser user)
        => user as IAuthenticatable ?? throw new InvalidOperationException(
            $"{typeof(TUser).Name} does not implement IAuthenticatable. Mark it [Authenticatable] (a partial class), or override the user accessors of its provider.");

    private TUser Typed(object user)
        => user as TUser ?? throw new InvalidOperationException($"This provider serves {typeof(TUser).Name}, not {user.GetType().Name}.");

    // P5: a lookup that is already complete (an in-memory provider, a cache hit) is passed on without an async step.
    ValueTask<object?> IUserProvider.RetrieveByIdAsync(string identifier, CancellationToken ct) => AsObject(RetrieveByIdAsync(identifier, ct));

    ValueTask<object?> IUserProvider.RetrieveByTokenAsync(string identifier, string token, CancellationToken ct) => AsObject(RetrieveByTokenAsync(identifier, token, ct));

    ValueTask IUserProvider.UpdateRememberTokenAsync(object user, string token, CancellationToken ct) => UpdateRememberTokenAsync(Typed(user), token, ct);

    ValueTask<object?> IUserProvider.RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct)
        => AsObject(RetrieveByCredentialsAsync(credentials, ct));

    private static ValueTask<object?> AsObject(ValueTask<TUser?> pending)
        => pending.IsCompletedSuccessfully ? new ValueTask<object?>(pending.Result) : Awaited(pending);

    private static async ValueTask<object?> Awaited(ValueTask<TUser?> pending) => await pending.ConfigureAwait(false);

    ValueTask<bool> IUserProvider.ValidateCredentialsAsync(object user, IReadOnlyDictionary<string, string?> credentials, CancellationToken ct)
        => ValidateCredentialsAsync(Typed(user), credentials, ct);

    ValueTask IUserProvider.RehashPasswordIfRequiredAsync(object user, IReadOnlyDictionary<string, string?> credentials, bool force, CancellationToken ct)
        => RehashPasswordIfRequiredAsync(Typed(user), credentials, force, ct);

    string IUserProvider.GetAuthIdentifier(object user) => GetAuthIdentifier(Typed(user));

    string? IUserProvider.GetAuthPassword(object user) => GetAuthPassword(Typed(user));

    string? IUserProvider.GetRememberToken(object user) => GetRememberToken(Typed(user));

    void IUserProvider.SetRememberToken(object user, string? token) => SetRememberToken(Typed(user), token);

    void IUserProvider.SetAuthPassword(object user, string hash) => SetAuthPassword(Typed(user), hash);

    ValueTask IUserProvider.SaveAsync(object user, CancellationToken ct) => SaveAsync(Typed(user), ct);

    /// <summary>The credentials Laravel matches on: every key that does not contain <c>password</c>.</summary>
    protected static IEnumerable<KeyValuePair<string, string?>> LookupCredentials(IReadOnlyDictionary<string, string?> credentials)
        => credentials.Where(static pair => !pair.Key.Contains("password", StringComparison.Ordinal));
}

/// <summary>
/// A user provider over users kept in memory: tests, demos and the AOT proof. Each retrieval returns a copy made by
/// <c>copy</c> (for a record, <c>u =&gt; u with { }</c>), so state a request puts on its user (the current access token)
/// never reaches another request. Remember tokens and rehashed passwords are written back to the stored user.
/// Credentials match a user when every lookup credential equals the value <c>credentialValue</c> returns for its key.
/// </summary>
public sealed class InMemoryUserProvider<TUser> : UserProvider<TUser> where TUser : class, IAuthenticatable
{
    private readonly ConcurrentDictionary<string, TUser> _users = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    // The stored users in the dictionary's order, rebuilt on Add: a credential lookup scans it without allocating an
    // enumerator. The array is never changed once published.
    private TUser[] _snapshot = [];
    private readonly Func<TUser, TUser> _copy;
    private readonly Func<TUser, string, string?> _credentialValue;

    public InMemoryUserProvider(IHasher hasher, IEnumerable<TUser> users, Func<TUser, TUser> copy, Func<TUser, string, string?> credentialValue)
        : base(hasher)
    {
        ArgumentNullException.ThrowIfNull(users);
        _copy = copy ?? throw new ArgumentNullException(nameof(copy));
        _credentialValue = credentialValue ?? throw new ArgumentNullException(nameof(credentialValue));
        foreach (var user in users)
            Add(user);
    }

    /// <summary>Adds or replaces a user.</summary>
    public void Add(TUser user)
    {
        lock (_gate)
        {
            _users[user.GetAuthIdentifier()] = user;
            Volatile.Write(ref _snapshot, _users.Values.ToArray());
        }
    }

    /// <summary>The stored user (not a copy), for tests that inspect remember tokens and hashes.</summary>
    public TUser? Stored(string identifier) => _users.TryGetValue(identifier, out var user) ? user : null;

    public override ValueTask<TUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        => ValueTask.FromResult(_users.TryGetValue(identifier, out var user) ? _copy(user) : null);

    public override ValueTask<TUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        if (credentials is SingleCredentialDictionary single)
        {
            if (single.Key.Contains("password", StringComparison.Ordinal))
                return ValueTask.FromResult<TUser?>(null);
            foreach (var stored in Volatile.Read(ref _snapshot))
            {
                if (string.Equals(_credentialValue(stored, single.Key), single.Value, StringComparison.Ordinal))
                    return ValueTask.FromResult<TUser?>(_copy(stored));
            }
            return ValueTask.FromResult<TUser?>(null);
        }

        var hasLookup = false;
        foreach (var pair in credentials)
        {
            if (!pair.Key.Contains("password", StringComparison.Ordinal))
            {
                hasLookup = true;
                break;
            }
        }
        if (!hasLookup)
            return ValueTask.FromResult<TUser?>(null);

        foreach (var user in Volatile.Read(ref _snapshot))
        {
            var all = true;
            foreach (var (key, value) in credentials)
            {
                if (key.Contains("password", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(_credentialValue(user, key), value, StringComparison.Ordinal))
                {
                    all = false;
                    break;
                }
            }
            if (all)
                return ValueTask.FromResult<TUser?>(_copy(user));
        }
        return ValueTask.FromResult<TUser?>(null);
    }

    protected override ValueTask SaveAsync(TUser user, CancellationToken ct)
    {
        if (_users.TryGetValue(user.GetAuthIdentifier(), out var stored))
        {
            stored.SetRememberToken(user.GetRememberToken());
            if (user.GetAuthPassword() is { } hash)
                stored.SetAuthPassword(hash);
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Fixed-time string comparison (PHP's <c>hash_equals</c>) over the UTF-8 bytes.</summary>
public static class FixedTime
{
    /// <summary>True when both strings are equal; the time taken does not depend on where they differ.</summary>
    public static bool AreEqual(string? known, string? user)
    {
        if (known is null || user is null)
            return false;
        var maxA = System.Text.Encoding.UTF8.GetMaxByteCount(known.Length);
        var maxB = System.Text.Encoding.UTF8.GetMaxByteCount(user.Length);
        if (maxA <= 256 && maxB <= 256)
        {
            Span<byte> a = stackalloc byte[256];
            Span<byte> b = stackalloc byte[256];
            var lenA = System.Text.Encoding.UTF8.GetBytes(known, a);
            var lenB = System.Text.Encoding.UTF8.GetBytes(user, b);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a[..lenA], b[..lenB]);
        }
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(known),
            System.Text.Encoding.UTF8.GetBytes(user));
    }

    /// <summary>
    /// True when both spans hold the same bytes. Like <c>CryptographicOperations.FixedTimeEquals</c>, the time taken
    /// depends only on the lengths, never on the contents: every byte is XORed and ORed into an accumulator, with no
    /// early exit, and the result is read once at the end. It does so 16 bytes at a time (<c>Vector128</c>, which
    /// arm64 and x64 accelerate and every other platform emulates without branches) where the framework method, built
    /// without optimisation, takes ~3.5 ns a byte (P5: ~118 ns for Sanctum's 32 bytes on the Linux machine).
    /// The framework method turns optimisation off so that the JIT cannot add an early exit. Here, the loops count only
    /// to the length, and the accumulator is reduced once with OR and a single compare, so the JIT has no branch on
    /// the data to optimise. The P5 review read the optimised x64 code (load, <c>vpxor</c>, <c>vpor</c>, then
    /// <c>sete</c>) and the arm64 code. Any change here needs that check again.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static bool AreEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            return false;
        ref var l = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(left);
        ref var r = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(right);
        var length = (nuint)left.Length;
        nuint i = 0;
        var differences = Vector128<byte>.Zero;
        for (; i + 16 <= length; i += 16)
        {
            differences |= Vector128.LoadUnsafe(ref l, i)
                           ^ Vector128.LoadUnsafe(ref r, i);
        }
        var tail = 0u;
        for (; i < length; i++)
            tail |= (uint)(System.Runtime.CompilerServices.Unsafe.Add(ref l, i) ^ System.Runtime.CompilerServices.Unsafe.Add(ref r, i));
        var words = Vector128.AsUInt64(differences);
        return (words.GetElement(0) | words.GetElement(1) | tail) == 0;
    }
}
