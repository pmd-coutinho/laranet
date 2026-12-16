using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Publishing.Data;

/// <summary>
/// The signed-in author. Not sealed: with a database the session guard's user is the app's <c>AuthorAccount</c>, which
/// adds the account columns (M17 phase 2).
/// </summary>
public record AuthenticatedAuthor(int Id, string Name, string Email)
{
    public string IdText { get; } = Id.ToString(CultureInfo.InvariantCulture);
}

public enum AuthorAuthFailure : byte
{
    None = 0,
    Missing = 1,
    Invalid = 2
}

public readonly record struct AuthorAuthResult(AuthenticatedAuthor? Author, AuthorAuthFailure Failure)
{
    public bool IsAuthenticated => Author is not null && Failure == AuthorAuthFailure.None;

    public static AuthorAuthResult Succeeded(AuthenticatedAuthor author) => new(author, AuthorAuthFailure.None);
    public static AuthorAuthResult Missing() => new(null, AuthorAuthFailure.Missing);
    public static AuthorAuthResult Invalid() => new(null, AuthorAuthFailure.Invalid);
}

/// <summary>
/// Stateless, zero-allocation HMAC-SHA256 bearer token authenticator shared by LaraNet
/// and Minimal API Baseline. Token format: "v1.{authorId}.{64-hex-hmac-sha256}".
/// </summary>
public sealed class AuthorTokenAuthenticator
{
    // Local sample tokens expire when the process exits. Separate hosts need an explicit shared key.
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);
    private const string BearerPrefix = "Bearer ";
    private const string TokenVersionPrefix = "v1.";
    private const int SignatureByteLength = 32;
    private const int SignatureHexLength = 64;

    private readonly byte[] _keyBytes;
    private readonly AuthenticatedAuthor?[] _authorsById;

    public AuthorTokenAuthenticator(string? signingKey = null)
    {
        _keyBytes = string.IsNullOrWhiteSpace(signingKey) ? ProcessKey : Encoding.UTF8.GetBytes(signingKey);

        var maxId = 0;
        foreach (var seed in PostDatabaseInitializer.CanonicalSeedAuthors)
        {
            if (seed.Id > maxId)
                maxId = seed.Id;
        }

        _authorsById = new AuthenticatedAuthor?[maxId + 1];
        foreach (var seed in PostDatabaseInitializer.CanonicalSeedAuthors)
        {
            _authorsById[seed.Id] = new AuthenticatedAuthor(seed.Id, seed.Name, seed.Email);
        }
    }

    public string CreateToken(int authorId)
    {
        var payload = $"{TokenVersionPrefix}{authorId.ToString(CultureInfo.InvariantCulture)}";
        Span<byte> payloadBytes = stackalloc byte[32];
        var written = Encoding.UTF8.GetBytes(payload, payloadBytes);
        Span<byte> hash = stackalloc byte[SignatureByteLength];
        HMACSHA256.HashData(_keyBytes, payloadBytes[..written], hash);
        return $"{payload}.{Convert.ToHexStringLower(hash)}";
    }

    public AuthorAuthResult Authenticate(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return AuthorAuthResult.Missing();

        var span = authorizationHeader.AsSpan().Trim();
        if (span.Length <= BearerPrefix.Length ||
            !span[..BearerPrefix.Length].Equals(BearerPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return AuthorAuthResult.Invalid();

        var token = span[BearerPrefix.Length..].Trim();
        if (!token.StartsWith(TokenVersionPrefix.AsSpan(), StringComparison.Ordinal))
            return AuthorAuthResult.Invalid();

        var rest = token[TokenVersionPrefix.Length..];
        var dotIndex = rest.IndexOf('.');
        if (dotIndex <= 0)
            return AuthorAuthResult.Invalid();

        var idSpan = rest[..dotIndex];
        var sigSpan = rest[(dotIndex + 1)..];
        if (sigSpan.Length != SignatureHexLength)
            return AuthorAuthResult.Invalid();

        if (idSpan.IsEmpty ||
            idSpan[0] == '0' ||
            !int.TryParse(idSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var authorId) ||
            authorId <= 0 ||
            authorId >= _authorsById.Length)
            return AuthorAuthResult.Invalid();

        var author = _authorsById[authorId];
        if (author is null)
            return AuthorAuthResult.Invalid();

        // Decode hex signature into a stack buffer (zero heap allocation)
        Span<byte> providedSig = stackalloc byte[SignatureByteLength];
        if (!TryDecodeHex(sigSpan, providedSig))
            return AuthorAuthResult.Invalid();

        // Compute expected HMAC over "v1.{authorId}" on the stack
        var payloadSpan = token[..(TokenVersionPrefix.Length + dotIndex)];
        if (payloadSpan.Length > 32)
            return AuthorAuthResult.Invalid();

        Span<byte> payloadUtf8 = stackalloc byte[32];
        var byteCount = Encoding.UTF8.GetBytes(payloadSpan, payloadUtf8);
        Span<byte> expectedSig = stackalloc byte[SignatureByteLength];
        if (!HMACSHA256.TryHashData(_keyBytes, payloadUtf8[..byteCount], expectedSig, out var hashLen) ||
            hashLen != SignatureByteLength)
            return AuthorAuthResult.Invalid();

        return CryptographicOperations.FixedTimeEquals(providedSig, expectedSig)
            ? AuthorAuthResult.Succeeded(author)
            : AuthorAuthResult.Invalid();
    }

    private static bool TryDecodeHex(ReadOnlySpan<char> hex, Span<byte> destination)
    {
        if (hex.Length != destination.Length * 2)
            return false;

        for (var i = 0; i < destination.Length; i++)
        {
            var hi = HexVal(hex[i * 2]);
            var lo = HexVal(hex[i * 2 + 1]);
            if ((hi | lo) < 0)
                return false;

            destination[i] = (byte)((hi << 4) | lo);
        }

        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };
}

public static class AuthorTokens
{
    private static readonly AuthorTokenAuthenticator DefaultAuthenticator = new();

    public static string ForAuthor(int authorId) => DefaultAuthenticator.CreateToken(authorId);
}
