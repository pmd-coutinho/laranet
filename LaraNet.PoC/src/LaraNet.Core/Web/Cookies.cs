using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using SameSiteMode = Microsoft.AspNetCore.Http.SameSiteMode;

namespace LaraNet.Core.Web;

/// <summary>
/// Encrypts and signs cookie values with ASP.NET Core Data Protection, used as a standalone library: authenticated
/// encryption, key rotation and a key ring, without the ASP.NET Core host. Each cookie name gets its own purpose,
/// so a value issued for one cookie (the <c>XSRF-TOKEN</c>, say) is rejected when replayed as another (the session).
/// </summary>
public sealed class CookieProtector
{
    private const string Purpose = "LaraNet.Cookies.v1";
    private readonly IDataProtector _root;
    private readonly IDataProtector _signingRoot;
    private readonly ConcurrentDictionary<string, IDataProtector> _byName = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IDataProtector> _signersByName = new(StringComparer.Ordinal);

    public CookieProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _root = provider.CreateProtector(Purpose);
        // Signing has its own purpose tree, so no cookie name's encryption purpose can equal another's signing one.
        _signingRoot = provider.CreateProtector(Purpose + ".Signing");
    }

    /// <summary>Encrypts <paramref name="value"/> for the cookie <paramref name="name"/>. The result is base64url.</summary>
    public string Encrypt(string name, string value) => For(name).Protect(value);

    /// <summary>Decrypts a value from <see cref="Encrypt"/>. False for a missing, tampered, foreign or expired-key value.</summary>
    public bool TryDecrypt(string name, string? protectedValue, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(protectedValue))
            return false;
        try
        {
            value = For(name).Unprotect(protectedValue);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// A readable but tamper-evident value: <c>base64url(value).base64url(protect(sha256(value)))</c>. Use it for a
    /// value the browser may read (a preference) but must not change. Use <see cref="Encrypt"/> for secrets.
    /// </summary>
    public string Sign(string name, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var digest = SHA256.HashData(bytes);
        var signature = SignerFor(name).Protect(digest);
        return Base64Url.EncodeToString(bytes) + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>Checks a value from <see cref="Sign"/>. False when the value or its signature was changed.</summary>
    public bool TryUnsign(string name, string? signedValue, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(signedValue))
            return false;
        var dot = signedValue.IndexOf('.');
        if (dot <= 0 || dot == signedValue.Length - 1)
            return false;
        try
        {
            var bytes = Base64Url.DecodeFromChars(signedValue.AsSpan(0, dot));
            var signature = Base64Url.DecodeFromChars(signedValue.AsSpan(dot + 1));
            var expected = SignerFor(name).Unprotect(signature);
            if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(bytes)))
                return false;
            value = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return false;
        }
    }

    private IDataProtector For(string name) => _byName.GetOrAdd(name, static (n, root) => root.CreateProtector(n), _root);

    private IDataProtector SignerFor(string name) => _signersByName.GetOrAdd(name, static (n, root) => root.CreateProtector(n), _signingRoot);
}

/// <summary>Builds <c>Set-Cookie</c> values and reads cookies on web routes.</summary>
public static class Cookies
{
    /// <summary>
    /// A <c>Set-Cookie</c> value. <paramref name="maxAge"/> null makes a browser-session cookie; zero or less
    /// deletes it. <c>Secure</c> follows <see cref="WebOptions.SecureCookies"/> unless <paramref name="secure"/> is given.
    /// </summary>
    public static string Build(
        Request request,
        string name,
        string value,
        TimeSpan? maxAge = null,
        bool httpOnly = true,
        SameSiteMode? sameSite = null,
        bool? secure = null,
        string path = "/")
    {
        var state = WebState(request);
        var header = new SetCookieHeaderValue(name, value)
        {
            Path = path,
            HttpOnly = httpOnly,
            Secure = secure ?? state.Options.SecureCookies switch
            {
                CookieSecurePolicy.Always => true,
                CookieSecurePolicy.None => false,
                _ => state.IsHttps
            },
            SameSite = (sameSite ?? state.Options.SameSite) switch
            {
                SameSiteMode.Strict => Microsoft.Net.Http.Headers.SameSiteMode.Strict,
                SameSiteMode.None => Microsoft.Net.Http.Headers.SameSiteMode.None,
                SameSiteMode.Lax => Microsoft.Net.Http.Headers.SameSiteMode.Lax,
                _ => Microsoft.Net.Http.Headers.SameSiteMode.Unspecified
            }
        };
        if (maxAge is { } age)
        {
            var seconds = Math.Max(0, (long)age.TotalSeconds);
            header.MaxAge = TimeSpan.FromSeconds(seconds);
            header.Expires = seconds == 0 ? DateTimeOffset.UnixEpoch : DateTimeOffset.UtcNow.AddSeconds(seconds);
        }
        return header.ToString();
    }

    /// <summary>Adds a cookie to the response of this web request. Encrypt the value first unless it is public.</summary>
    public static void Queue(this Request request, string setCookieHeader)
        => WebState(request).QueueCookie(setCookieHeader);

    /// <summary>Queues an encrypted cookie (HttpOnly, the configured SameSite) for this web request's response.</summary>
    public static void QueueEncryptedCookie(this Request request, string name, string value, TimeSpan? maxAge = null)
    {
        var protector = request.Services.GetCookieProtector();
        request.Queue(Build(request, name, protector.Encrypt(name, value), maxAge));
    }

    /// <summary>Reads and decrypts a cookie set with <see cref="QueueEncryptedCookie"/>. Null when missing or tampered.</summary>
    public static string? EncryptedCookie(this Request request, string name)
        => request.Services.GetCookieProtector().TryDecrypt(name, request.Cookie(name), out var value) ? value : null;

    internal static CookieProtector GetCookieProtector(this IServiceProvider services)
        => (CookieProtector?)services.GetService(typeof(CookieProtector))
           ?? throw new InvalidOperationException("Encrypted cookies need services.AddWeb().");

    internal static WebRequestState WebState(Request request)
        => request.WebState ?? throw new InvalidOperationException(
            "This request is not on a web route. Sessions, cookies and CSRF tokens exist only on routes mapped inside router.Web().");
}
