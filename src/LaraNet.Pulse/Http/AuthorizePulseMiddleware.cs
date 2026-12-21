using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Pulse.Http;

/// <summary>
/// Authorization callback holder for Pulse (mirroring the <c>viewPulse</c> gate).
/// </summary>
public sealed class PulseAuthorization
{
    public Func<Request, bool>? Callback { get; set; }

    public async ValueTask<bool> CheckAsync(Request request)
    {
        if (Callback is not null)
            return Callback(request);

        var env = request.Services?.GetService<ApplicationEnvironment>()?.Name
            ?? AppKeyStartup.EnvironmentName();

        if (string.Equals(env, "local", StringComparison.OrdinalIgnoreCase))
            return true;

        var gate = request.Services?.GetService<Gate>();
        if (gate is null || !gate.Has(AuthorizePulseMiddleware.GateAbility))
            return false;

        object? user = request.GetUser<object>();
        if (user is null && request.Services?.GetService<AuthOptions>() is not null)
        {
            try { user = await request.Auth().UserAsync().ConfigureAwait(false); }
            catch { user = null; }
        }

        if (user is null)
            return false;

        return gate.Inspect(request.Services!, user, AuthorizePulseMiddleware.GateAbility).IsAllowed;
    }
}

/// <summary>
/// Enforces the <c>viewPulse</c> gate and optional <see cref="PulseOptions.Domain"/> restriction on every
/// Pulse dashboard route and JSON API endpoint.
/// Default policy mirrors Laravel Pulse: allowed in <c>local</c> environment only; in non-local environments
/// (such as <c>production</c>) with no <c>viewPulse</c> gate defined, every request is denied with 403.
/// </summary>
public sealed class AuthorizePulseMiddleware(PulseAuthorization authorization, PulseOptions options) : IMiddleware
{
    public const string GateAbility = "viewPulse";

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (!string.IsNullOrWhiteSpace(options.Domain))
        {
            var host = request.Header("Host") ?? string.Empty;
            var colonIdx = host.IndexOf(':');
            if (colonIdx >= 0)
                host = host[..colonIdx];
            if (!string.Equals(host, options.Domain, StringComparison.OrdinalIgnoreCase))
                return Response.Text("Not Found", 404);
        }

        var allowed = await authorization.CheckAsync(request).ConfigureAwait(false);
        if (!allowed)
        {
            var wantsJson = request.Path.Contains("/pulse-api/", StringComparison.OrdinalIgnoreCase)
                || (request.Header("Accept")?.Contains("application/json", StringComparison.OrdinalIgnoreCase) ?? false);
            if (wantsJson)
                return Response.Utf8(System.Text.Encoding.UTF8.GetBytes("""{"message":"Forbidden"}"""), "application/json; charset=utf-8", 403);
            return Response.Text("Forbidden", 403);
        }

        return await next(request).ConfigureAwait(false);
    }
}
