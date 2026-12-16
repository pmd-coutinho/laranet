namespace LaraNet.Core.Web;

/// <summary>Per-request browser state, created by <see cref="StartSession"/> on web routes only.</summary>
internal sealed class WebRequestState(WebOptions options)
{
    public WebOptions Options { get; } = options;
    public Session? Session { get; set; }
    public List<string>? QueuedCookies { get; private set; }
    public bool IsHttps => string.Equals(Scheme, "https", StringComparison.OrdinalIgnoreCase);

    /// <summary>The scheme the browser used: the connection's, or a trusted proxy's <c>X-Forwarded-Proto</c>.</summary>
    public string Scheme { get; set; } = "http";

    /// <summary>The host (and port) the browser used: <c>Host</c>, or a trusted proxy's <c>X-Forwarded-Host</c>.</summary>
    public string? Host { get; set; }

    /// <summary>A test request's parsed form (live requests cache theirs in the form feature).</summary>
    public Microsoft.AspNetCore.Http.IFormCollection? TestForm { get; set; }

    public void QueueCookie(string setCookieHeader) => (QueuedCookies ??= []).Add(setCookieHeader);
}
