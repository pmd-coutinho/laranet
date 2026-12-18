using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Web;

/// <summary>
/// Settings for web routes: sessions, cookies, CSRF, form limits and the login redirect. Register with
/// <c>services.AddWeb(options =&gt; ...)</c>. API routes never read them.
/// </summary>
public sealed class WebOptions
{
    /// <summary>The session cookie. Default <c>laranet_session</c>.</summary>
    public string SessionCookieName { get; set; } = "laranet_session";

    /// <summary>
    /// A session unused for this long starts over, empty. Checked on the server, so an old cookie cannot extend it.
    /// Default 120 minutes, Laravel's <c>session.lifetime</c>.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(120);

    /// <summary>
    /// A session older than this starts over, however active it is. Default 12 hours. Laravel has no equivalent;
    /// it bounds how long a stolen cookie stays useful.
    /// </summary>
    public TimeSpan AbsoluteTimeout { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    /// When cookies get the <c>Secure</c> attribute. Default <see cref="CookieSecurePolicy.SameAsRequest"/>:
    /// over HTTPS only. Behind a TLS-terminating proxy, list it in
    /// <see cref="TrustedProxies"/> or set <see cref="CookieSecurePolicy.Always"/>.
    /// </summary>
    public CookieSecurePolicy SecureCookies { get; set; } = CookieSecurePolicy.SameAsRequest;

    /// <summary>
    /// <c>SameSite</c> for the session and <c>XSRF-TOKEN</c> cookies. Default <see cref="SameSiteMode.Lax"/>: the
    /// browser sends them on top-level navigation from another site (a link in an email keeps the user signed in)
    /// but not on a cross-site POST, image or frame. CSRF tokens are checked either way.
    /// </summary>
    public SameSiteMode SameSite
    {
        get => _sameSite;
        set
        {
            _sameSite = value;
            SameSiteSetInCode = true;
        }
    }

    private SameSiteMode _sameSite = SameSiteMode.Lax;

    /// <summary>True once code assigned <see cref="SameSite"/>, even to <c>Lax</c>: the session file then only raises it.</summary>
    internal bool SameSiteSetInCode { get; private set; }

    /// <summary>The session file's <c>same_site</c>: it is not "set in code", so a later file read may still apply.</summary>
    internal void SetSameSiteFromFile(SameSiteMode mode) => _sameSite = mode;

    /// <summary>The largest request body a web form may send, files included. Default 10 MiB. Larger is 413.</summary>
    public long MaxRequestBodyBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>The largest single multipart section (one uploaded file). Default 5 MiB. Larger is 413.</summary>
    public long MaxFileBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>The most form fields and files in one request. Default 256. More is 413.</summary>
    public int MaxFormValues { get; set; } = 256;

    /// <summary>The longest single form value. Default 1 MiB. Longer is 413.</summary>
    public int MaxFormValueLength { get; set; } = 1024 * 1024;

    /// <summary>
    /// The named route a browser is sent to when a web action needs a user and has none (Laravel's <c>login</c>).
    /// When no route has this name, the request gets the HTML 401 page instead.
    /// </summary>
    public string LoginRouteName { get; set; } = "login";

    /// <summary>Where <c>Redirect.Back</c> and <c>Redirect.Intended</c> go when they have nothing safe to use. Default <c>/</c>.</summary>
    public string HomeUrl { get; set; } = "/";

    /// <summary>
    /// Paths that skip the CSRF check, such as a webhook. A trailing <c>*</c> matches a prefix. Prefer an API route.
    /// </summary>
    public IList<string> CsrfExcept { get; } = new List<string>();

    /// <summary>
    /// A directory for the Data Protection key ring, so encrypted cookies survive restarts and are shared by
    /// instances. Null keeps the keys in memory: every restart signs everyone out. Ignored when the application
    /// registers its own <c>IDataProtectionProvider</c>.
    /// </summary>
    public string? KeysDirectory { get; set; }

    /// <summary>
    /// Proxies whose <c>X-Forwarded-Proto</c> and <c>X-Forwarded-Host</c> headers are believed, by the address of the
    /// connection, for example <c>IPNetwork.Parse("10.0.0.0/8")</c>. Empty, the default, ignores forwarded headers
    /// from everyone. Behind a trusted TLS-terminating proxy the request then counts as HTTPS: session cookies get
    /// <c>Secure</c> and <c>Redirect.Back</c> accepts the browser's <c>https</c> <c>Referer</c>. The rightmost value
    /// is used, the one the nearest proxy appended. Only web routes read them; the request itself is not changed.
    /// </summary>
    public IList<System.Net.IPNetwork> TrustedProxies { get; } = new List<System.Net.IPNetwork>();

    /// <summary>
    /// Session keys whose values are never kept as old input after a failed form, besides any field whose name
    /// contains <c>password</c>. Default: <c>_token</c> and <c>_method</c>.
    /// </summary>
    public ISet<string> DontFlash { get; } = new HashSet<string>(StringComparer.Ordinal) { "_token", "_method" };

    /// <summary>
    /// M25: Laravel's <c>session.lottery</c>: on this many requests out of <see cref="SessionLotteryOutOf"/>, a store
    /// that implements <see cref="ISessionGarbageCollector"/> (the file store) deletes expired sessions. Default 2 in
    /// 100, as Laravel; 0 turns it off.
    /// </summary>
    public int SessionLotteryChances { get; set; } = 2;

    /// <summary>The second number of <c>session.lottery</c> (default 100).</summary>
    public int SessionLotteryOutOf { get; set; } = 100;
}
