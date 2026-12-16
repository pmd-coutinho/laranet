using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Http;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>TokenGuard</c> (the <c>token</c> driver): a token from the <c>api_token</c> query value, the Bearer
/// header or the Basic password, matched against a user column, SHA-256 hashed first when the guard hashes. A request
/// body is not read (Laravel also reads <c>api_token</c> from the input).
/// </summary>
public sealed class TokenGuard : IGuard
{
    private readonly AuthManager _auth;
    private readonly GuardDefinition _definition;
    private object? _user;
    private bool _resolved;

    internal TokenGuard(GuardDefinition definition, IUserProvider provider, AuthManager auth)
    {
        _definition = definition;
        Provider = provider;
        _auth = auth;
    }

    public string Name => _definition.Name;

    public IUserProvider Provider { get; }

    public bool HasUser => _user is not null;

    public async ValueTask<object?> UserAsync()
    {
        if (_user is not null || _resolved)
            return _user;
        _resolved = true;
        var token = TokenForRequest();
        if (!string.IsNullOrEmpty(token))
        {
            _user = await Provider.RetrieveByCredentialsAsync(
                new SingleCredentialDictionary(_definition.StorageKey, _definition.Hash ? Sha256(token) : token), _auth.Request.Aborted).ConfigureAwait(false);
            if (_user is not null)
                _auth.OnUser(this, _user);
        }
        return _user;
    }

    /// <summary><c>getTokenForRequest()</c>: query value, then Bearer token, then the Basic password.</summary>
    public string? TokenForRequest()
    {
        var request = _auth.Request;
        if (request.Query(_definition.InputKey) is { Length: > 0 } query)
            return query;
        if (BasicCredentials.BearerToken(request) is { Length: > 0 } bearer)
            return bearer;
        return BasicCredentials.Read(request)?.Password;
    }

    public async ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials)
    {
        if (!credentials.TryGetValue(_definition.InputKey, out var token) || string.IsNullOrEmpty(token))
            return false;
        return await Provider.RetrieveByCredentialsAsync(new SingleCredentialDictionary(_definition.StorageKey, token), _auth.Request.Aborted).ConfigureAwait(false) is not null;
    }

    public void SetUser(object user)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _auth.OnUser(this, user);
    }

    public void ForgetUser()
    {
        _user = null;
        _auth.OnUser(this, null);
    }

    internal static string Sha256(string value) => Sha256(value.AsSpan());

    internal static string Sha256(ReadOnlySpan<char> value)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 256)
        {
            Span<byte> utf8 = stackalloc byte[256];
            var written = Encoding.UTF8.GetBytes(value, utf8);
            SHA256.HashData(utf8[..written], hash);
            CryptographicOperations.ZeroMemory(utf8[..written]); // the plaintext token
        }
        else
        {
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(value, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                // The buffer held the plaintext token: clear it before another renter can read it.
                System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
        return Convert.ToHexStringLower(hash);
    }

    internal static void WriteSha256HexUtf8(ReadOnlySpan<char> value, Span<byte> destination64)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 256)
        {
            Span<byte> utf8 = stackalloc byte[256];
            var written = Encoding.UTF8.GetBytes(value, utf8);
            SHA256.HashData(utf8[..written], hash);
            CryptographicOperations.ZeroMemory(utf8[..written]); // the plaintext token
        }
        else
        {
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(value, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                // The buffer held the plaintext token: clear it before another renter can read it.
                System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
        Convert.TryToHexStringLower(hash, destination64, out _);
    }
}

/// <summary>Single-entry credential dictionary for token guards: avoids params-array and Dictionary allocations.</summary>
internal sealed class SingleCredentialDictionary(string key, string? value) : IReadOnlyDictionary<string, string?>
{
    internal string Key => key;
    internal string? Value => value;

    public string? this[string k] => string.Equals(k, key, StringComparison.Ordinal) ? value : throw new KeyNotFoundException(k);
    public IEnumerable<string> Keys => [key];
    public IEnumerable<string?> Values => [value];
    public int Count => 1;
    public bool ContainsKey(string k) => string.Equals(k, key, StringComparison.Ordinal);
    public bool TryGetValue(string k, [MaybeNullWhen(false)] out string? v)
    {
        if (string.Equals(k, key, StringComparison.Ordinal))
        {
            v = value;
            return true;
        }
        v = null;
        return false;
    }
    public IEnumerator<KeyValuePair<string, string?>> GetEnumerator()
    {
        yield return new KeyValuePair<string, string?>(key, value);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Laravel's <c>RequestGuard</c> (<c>Auth::viaRequest</c>): the user is whatever the callback returns for the
/// request, resolved once. Sanctum's guard is one.
/// </summary>
public sealed class RequestGuard : IGuard
{
    private readonly Func<Request, IUserProvider?, ValueTask<object?>> _callback;
    private readonly Request _request;
    private readonly AuthManager? _auth;
    private object? _user;
    private bool _resolved;

    public RequestGuard(string name, Func<Request, IUserProvider?, ValueTask<object?>> callback, Request request, IUserProvider? provider, AuthManager? auth = null)
    {
        Name = name;
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        _request = request ?? throw new ArgumentNullException(nameof(request));
        Provider = provider;
        _auth = auth;
    }

    public string Name { get; }

    public IUserProvider? Provider { get; }

    public bool HasUser => _user is not null;

    public async ValueTask<object?> UserAsync()
    {
        if (_user is not null || _resolved)
            return _user;
        _resolved = true;
        _user = await _callback(_request, Provider).ConfigureAwait(false);
        if (_user is not null)
            _auth?.OnUser(this, _user);
        return _user;
    }

    public async ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials)
        => await _callback(_request, Provider).ConfigureAwait(false) is not null;

    public void SetUser(object user)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _resolved = true;
        _auth?.OnUser(this, user);
    }

    public void ForgetUser()
    {
        _user = null;
        _auth?.OnUser(this, null);
    }
}
