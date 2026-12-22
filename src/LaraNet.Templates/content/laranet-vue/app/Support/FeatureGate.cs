using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.App.Support;

/// <summary>
/// Fortify registers a feature's routes only when the feature is on. The starter kit's routes always exist (a kit built with
/// <c>--noRegister</c> or <c>--noTwoFactor</c> leaves them out entirely), so this middleware answers 404, as a missing route would,
/// to everyone, before any guest or auth check, while <c>config/fortify.json</c> turns the feature off.
/// </summary>
public sealed class FeatureGate(Func<IServiceProvider, bool> isOn) : IMiddleware
{
    /// <summary><c>"registration"</c> in <c>config/fortify.json</c>.</summary>
    public static FeatureGate Registration { get; } = new(static services => KitConfig.Flag(services, "fortify.registration", true));

    /// <summary><c>TwoFactorOptions.Enabled</c>, which <c>"two_factor_authentication.enabled"</c> in <c>config/fortify.json</c> sets.</summary>
    public static FeatureGate TwoFactor { get; } = new(static services => services.GetRequiredService<TwoFactorOptions>().Enabled);

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        => isOn(request.Services) ? next(request) : new ValueTask<Response>(Response.NotFound());
}
