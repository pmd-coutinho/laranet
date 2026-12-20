using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Telescope.Http;

/// <summary>
/// Authorization callback holder for Telescope (mirroring <c>Telescope::auth()</c> and the <c>viewTelescope</c> gate).
/// </summary>
public sealed class TelescopeAuthorization
{
    /// <summary>Custom authorization callback (<c>Telescope::auth(fn ($request) =&gt; ...)</c>).</summary>
    public Func<Request, bool>? Callback { get; set; }

    /// <summary>
    /// Evaluates whether <paramref name="request"/> may access Telescope dashboards, APIs, mail previews, or assets.
    /// Default policy:
    /// 1. If <see cref="Callback"/> is set, use it.
    /// 2. If <c>APP_ENV</c> is <c>local</c>, allow (matching Laravel's <c>TelescopeApplicationServiceProvider</c>).
    /// 3. Otherwise, require the <c>viewTelescope</c> <see cref="Gate"/> ability to be explicitly defined and allow the current user.
    /// 4. In production (or any non-local environment) with no <c>viewTelescope</c> gate defined, deny every user (403).
    /// </summary>
    public async ValueTask<bool> CheckAsync(Request request)
    {
        if (Callback is not null)
            return Callback(request);

        var env = request.Services?.GetService<ApplicationEnvironment>()?.Name
            ?? AppKeyStartup.EnvironmentName();

        if (TelescopeOptions.IsLocalEnvironment(env))
            return true;

        var gate = request.Services?.GetService<Gate>();
        if (gate is null || !gate.Has("viewTelescope"))
            return false;

        object? user = request.GetUser<object>();
        if (user is null && request.Services?.GetService<AuthOptions>() is not null)
        {
            try { user = await request.Auth().UserAsync().ConfigureAwait(false); }
            catch { user = null; }
        }

        if (user is null)
            return false;

        return gate.Inspect(request.Services!, user, "viewTelescope").IsAllowed;
    }
}

/// <summary>
/// Middleware guarding every Telescope route (HTML, Inertia, JSON API, mail preview/download, and assets).
/// Returns <c>403 Forbidden</c> when unauthorized.
/// </summary>
public sealed class AuthorizeTelescopeMiddleware(TelescopeAuthorization authorization, TelescopeOptions options) : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (!string.IsNullOrWhiteSpace(options.Domain))
        {
            var host = request.Raw?.Host.Host;
            if (!string.Equals(host, options.Domain, StringComparison.OrdinalIgnoreCase))
                return Response.NotFound();
        }

        if (!await authorization.CheckAsync(request).ConfigureAwait(false))
            return Response.Text("Forbidden", 403);

        return await next(request).ConfigureAwait(false);
    }
}
