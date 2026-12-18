using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>can:ability</c> middleware for an ability without a route model: the gate answers for the request's
/// user, or for a guest (only abilities defined with <c>DefineAllowingGuests</c> can allow a guest). A denial is the
/// <see cref="IAuthorizationResponses"/> denial, with the response's status and message, as <c>[Can]</c>'s is.
/// </summary>
internal sealed class GateAbilityMiddleware(string ability) : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var services = request.Services;
        var gate = services.GetService<Gate>()
            ?? throw new InvalidOperationException($"The Can(\"{ability}\") middleware needs a gate: call services.AddGate<TUser>(gate => gate.Define(...)).");
        var decision = gate.Inspect(services, request.GetItem<object>(AuthRequestExtensions.UserItemKey), ability);
        return decision.IsAllowed ? next(request) : new(RouteAuthorization.Denied(services, request, decision));
    }
}
