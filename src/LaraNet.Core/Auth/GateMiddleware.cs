using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>can:ability</c> middleware for an ability without a route model: the gate answers for the request's
/// user, or for a guest (only abilities defined with <c>DefineAllowingGuests</c> can allow a guest). A denial is the
/// <see cref="IAuthorizationResponses"/> denial, with the response's status and message, as <c>[Can]</c>'s is.
/// </summary>
internal sealed class GateAbilityMiddleware(string ability) : IMiddleware, Http.Middleware.IAuthorizesRequests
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

/// <summary>
/// M25: Laravel's <c>can:ability,a,b</c> (<c>Authorize::getGateArguments</c>): every parameter is an argument, in
/// order. A route parameter the generated dispatcher binds to a model is passed as that model once it is bound (a single
/// model is answered by its policy); any other route parameter is its string value; a quoted parameter
/// (<c>can:view,'draft'</c>) is that literal string; a name the route does not have is null. As in PHP, an ability
/// defined with fewer arguments ignores the rest.
/// </summary>
/// <remarks>
/// <para>
/// A parameter that contains a backslash is a class name (<c>can:create,App\Models\Post</c>, Laravel's
/// <c>Authorize::isClassName</c>): the gate decides the ability for that class, which is the policy's ability without a
/// model (<c>create</c>, <c>viewAny</c>). It names one of the model types an <c>AddPolicy</c> registered, as
/// <c>Namespace\Type</c> (the C# full name with backslashes, exactly: Laravel finds a policy by that string, so another
/// case or a leading backslash finds none); the name is bound at startup (routes and the global stack) or on the first request, once. Laravel's
/// <c>Gate::resolveAuthCallback</c> falls back, for a class with no policy, to a defined ability of that name (the class
/// string is its argument; the <c>before</c> hooks run) and answers 403 only when nothing decides; LaraNet refuses a name no
/// policy has, so a typo is never silent. Like Laravel, quotes around the name stay part of it, so a quoted
/// class name is not found.
/// </para>
/// <para>
/// LaraNet's gate takes at most two arguments, so a third parameter is refused when the route is mapped, and a class
/// name must be the only parameter. A bound model that resolves to null is a 404, as <c>.Can&lt;TUser, TResource&gt;()</c>
/// answers.
/// </para>
/// </remarks>
internal sealed class GateModelMiddleware : IMiddleware, Http.Middleware.IAuthorizesRequests
{
    private readonly string _ability;
    private readonly string[] _parameters;
    private readonly string?[] _literals;
    private readonly string? _className;
    private PolicyRegistration? _classPolicy;

    public GateModelMiddleware(string ability, string[] parameters)
    {
        if (parameters.Length > 2)
            throw new InvalidOperationException(
                $"can:{ability},{string.Join(',', parameters)} passes {parameters.Length} arguments; LaraNet's gate takes at most two (Define<T1, T2>).");
        _ability = ability;
        _parameters = parameters;
        // Authorize::getModel: a name with a backslash is a class name (trimmed); else the route's value, else the text
        // between a first and a last quote, which need not be the same quote (/^['"](.*)['"]$/).
        for (var i = 0; i < parameters.Length; i++)
        {
            if (!parameters[i].Contains('\\'))
                continue;
            if (parameters.Length != 1)
                throw new InvalidOperationException(
                    $"can:{ability},{string.Join(',', parameters)}: a class name ({parameters[i].Trim()}) must be the only parameter; LaraNet's gate checks a class on its own.");
            _className = parameters[i].Trim();
        }
        _literals = parameters.Select(static p => Literal(p)).ToArray();
    }

    private static string? Literal(string parameter)
    {
        var text = parameter.Trim();
        return !text.Contains('\\') && text.Length >= 2 && text[0] is '\'' or '"' && text[^1] is '\'' or '"' && text.IndexOf('\n') < 0 ? text[1..^1] : null;
    }

    /// <summary>
    /// Resolves a class-name parameter against the registered policies, once, at startup. A name that is none of them
    /// fails here with the names that are registered; a middleware without a class name has nothing to do.
    /// </summary>
    internal void Bind(IEnumerable<PolicyRegistration> registrations)
    {
        if (_className is null || Volatile.Read(ref _classPolicy) is not null)
            return;
        var wanted = _className;
        var known = new List<string>();
        foreach (var registration in registrations)
        {
            var name = LaravelName(registration.Resource);
            known.Add(name);
            if (string.Equals(name, wanted, StringComparison.Ordinal))
            {
                Interlocked.CompareExchange(ref _classPolicy, registration, null);
                return;
            }
        }
        throw new InvalidOperationException(
            $"can:{_ability},{_className}: no policy is registered for the model class '{_className}'. Register one with services.AddPolicy<TUser, {_className.Split('\\')[^1].Trim('\'', '"')}, TPolicy>(), " +
            $"and write the name as Namespace\\Type. Registered: {(known.Count == 0 ? "none" : string.Join(", ", known))}.");
    }

    private PolicyRegistration BindOnFirstUse(IServiceProvider services)
    {
        Bind(services.GetServices<PolicyRegistration>());
        return _classPolicy!;
    }

    // PHP spells a class Namespace\Type; C# Namespace.Type (nested: Outer+Inner). Laravel finds a policy by that exact
    // string (Gate::$policies is a map), so a different case or a leading backslash finds none there either.
    private static string LaravelName(Type type) => (type.FullName ?? type.Name).Replace('.', '\\').Replace('+', '\\');

    /// <summary>Binds every <c>can:ability,Class\Name</c> route middleware; see <see cref="Bind"/>.</summary>
    internal static void BindAll(IEnumerable<Routing.RouteEndpoint> endpoints, IServiceProvider services,
        IEnumerable<Func<IServiceProvider, IMiddleware>>? global = null)
    {
        List<PolicyRegistration>? registrations = null;
        void Visit(Func<IServiceProvider, IMiddleware> factory)
        {
            if (MiddlewareFactory.PriorityTypeOf(factory) != typeof(GateModelMiddleware) || factory(services) is not GateModelMiddleware middleware)
                return;
            registrations ??= [.. services.GetServices<PolicyRegistration>()];
            middleware.Bind(registrations);
        }
        foreach (var factory in global ?? [])
            Visit(factory);
        foreach (var endpoint in endpoints)
            foreach (var factory in endpoint.RouteMiddlewares)
                Visit(factory);
    }

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var services = request.Services;
        var gate = services.GetService<Gate>()
            ?? throw new InvalidOperationException($"The can:{_ability} middleware needs a gate: call services.AddGate<TUser>(gate => gate.Define(...)).");
        var user = request.GetItem<object>(AuthRequestExtensions.UserItemKey);

        if (_className is not null)
        {
            // Bound at startup where it can be seen (BindAll: routes and the global stack); a middleware registered
            // anywhere else (a group applied globally) binds on first use, once. A name no policy has is a setup mistake
            // and throws; it never looks like a denial.
            var policy = Volatile.Read(ref _classPolicy) ?? BindOnFirstUse(services);
            var classDecision = policy.InvokeFor(services, gate, user, _ability);
            return classDecision.IsAllowed ? await next(request).ConfigureAwait(false) : RouteAuthorization.Denied(services, request, classDecision);
        }

        var arguments = new object?[_parameters.Length];
        var pending = 0;
        for (var i = 0; i < _parameters.Length; i++)
        {
            if (_literals[i] is { } literal)
            {
                arguments[i] = literal;
            }
            else if (request.CurrentRoute?.HasModel(_parameters[i]) == true)
            {
                pending++;
            }
            else if (request.RouteParam(_parameters[i]) is { } value)
            {
                arguments[i] = value;
            }
        }

        if (pending == 0)
        {
            var decision = Decide(services, gate, user, arguments);
            return decision.IsAllowed ? await next(request).ConfigureAwait(false) : RouteAuthorization.Denied(services, request, decision);
        }

        // The models are bound after the middleware (RouteBinding.AuthorizeBound, once per parameter): the gate runs when
        // the last one is bound, with every argument in place.
        var added = 0;
        var remaining = pending;
        for (var i = 0; i < _parameters.Length; i++)
        {
            if (_literals[i] is not null || request.CurrentRoute?.HasModel(_parameters[i]) != true)
                continue;
            var index = i;
            (request.PendingPolicies ??= []).Add((_parameters[i], model =>
            {
                if (model is null)
                    return Response.NotFound();
                arguments[index] = model;
                if (--remaining > 0)
                    return null;
                var decision = Decide(services, gate, user, arguments);
                return decision.IsAllowed ? null : RouteAuthorization.Denied(services, request, decision);
            }));
            added++;
        }
        try
        {
            return await next(request).ConfigureAwait(false);
        }
        finally
        {
            request.PendingPolicies!.RemoveRange(request.PendingPolicies.Count - added, added);
        }
    }

    private PolicyResult Decide(IServiceProvider services, Gate gate, object? user, object?[] arguments) => arguments.Length switch
    {
        1 when arguments[0] is { } model => PolicyRegistry.Inspect(services, gate, user, _ability, model),
        1 => gate.Inspect<object?>(services, user, _ability, null),
        _ => gate.Inspect<object?, object?>(services, user, _ability, arguments[0], arguments[1]),
    };
}

/// <summary>
/// M25: the policies registered with <c>AddPolicy</c>, by resource type, so a string <c>can:update,post</c> can find the
/// policy of a model it only knows at run time. No reflection: each registration records a typed callback.
/// </summary>
internal sealed class PolicyRegistration(
    Type resource,
    Func<IServiceProvider, Gate, object?, string, object, PolicyResult> inspect,
    Func<IServiceProvider, Gate, object?, string, PolicyResult> inspectFor)
{
    public Type Resource { get; } = resource;
    public Func<IServiceProvider, Gate, object?, string, object, PolicyResult> Invoke { get; } = inspect;

    /// <summary>The ability for the resource's class, without an instance (<c>create</c>, <c>viewAny</c>).</summary>
    public Func<IServiceProvider, Gate, object?, string, PolicyResult> InvokeFor { get; } = inspectFor;
}

internal static class PolicyRegistry
{
    public static PolicyResult Inspect(IServiceProvider services, Gate gate, object? user, string ability, object? model)
    {
        if (model is null)
            return gate.Inspect(services, user, ability);
        foreach (var registration in services.GetServices<PolicyRegistration>())
        {
            if (registration.Resource.IsInstanceOfType(model))
                return registration.Invoke(services, gate, user, ability, model);
        }
        return gate.Inspect(services, user, ability, model);
    }
}
