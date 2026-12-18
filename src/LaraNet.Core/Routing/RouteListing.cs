using System.Reflection;
using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

/// <summary>Whether a route needs an authenticated user before its action runs.</summary>
public enum RouteUserRequirement
{
    /// <summary>The handler is not generated, so LaraNet cannot tell.</summary>
    Unknown,

    /// <summary>The action takes no current user and has no <c>[Can]</c>.</summary>
    None,

    /// <summary>The action takes a nullable <c>[CurrentUser]</c>: anonymous requests receive null.</summary>
    Optional,

    /// <summary>A non-nullable <c>[CurrentUser]</c> or a <c>[Can]</c>: the dispatcher answers 401 when no middleware set a user.</summary>
    Required
}

/// <summary>Where a middleware of a route was attached. Middleware runs in this order.</summary>
public enum RouteMiddlewareStage
{
    /// <summary><c>WithMiddleware(m =&gt; m.Use&lt;T&gt;())</c>: runs for every request, before routing.</summary>
    Global,

    /// <summary>A route group's <c>.Middleware&lt;T&gt;()</c>, or middleware passed to <c>router.Map</c>/<c>Get</c>/….</summary>
    Route,

    /// <summary><c>[Middleware&lt;T&gt;]</c> on the controller or action: part of the generated dispatcher.</summary>
    Attribute
}

/// <summary>What the container resolves for one service type.</summary>
/// <param name="ServiceType">The service the route resolves.</param>
/// <param name="IsRegistered">False when resolving it would throw.</param>
/// <param name="Lifetime">The lifetime of the registration that wins, or null when not registered or provided by the container itself.</param>
/// <param name="ImplementationType">The class that serves it, when known (a type or instance registration).</param>
/// <param name="Implementation">A display string: the class name, <c>instance of X</c>, <c>factory (…)</c>, <c>provided by the container</c> or <c>not registered</c>.</param>
/// <param name="OverriddenRegistrations">Earlier registrations of the same service that the winning one replaces.</param>
public sealed record ServiceRegistrationDescription(
    Type ServiceType,
    bool IsRegistered,
    ServiceLifetime? Lifetime,
    Type? ImplementationType,
    string Implementation,
    int OverriddenRegistrations)
{
    /// <summary>
    /// For a service that is not registered: the classes in the project that implement it and why the convention
    /// skipped them, for example <c>IssueBinder implements it but is marked [RegisterExplicitly], …</c>. Otherwise null.
    /// </summary>
    public string? SkippedCandidates { get; init; }
}

/// <summary>One middleware of a route.</summary>
/// <param name="Stage">Where it was attached.</param>
/// <param name="Type">The middleware class, or null for a hand-written factory.</param>
/// <param name="Name">The class name, or a description of the factory.</param>
/// <param name="Registration">How the class is registered, or null for a hand-written factory.</param>
public sealed record RouteMiddlewareDescription(
    RouteMiddlewareStage Stage,
    Type? Type,
    string Name,
    ServiceRegistrationDescription? Registration);

/// <summary>One action parameter of a generated route.</summary>
/// <param name="Name">The parameter name.</param>
/// <param name="Type">The parameter type.</param>
/// <param name="Source">Where the value comes from: <c>route</c>, <c>route model</c>, <c>body</c>, <c>query</c>, <c>service</c>, <c>current user</c>, <c>request</c>, <c>cancellation token</c>.</param>
/// <param name="RouteKey">The route value it reads, for route values and route models.</param>
/// <param name="IsNullable">The parameter is declared nullable: an optional current user (null when anonymous), a route model that receives null instead of 404, or a nullable service, body or query parameter.</param>
/// <param name="IsFormRequest">A body or query object that implements <c>IFormRequest</c>: <c>Validate()</c> runs, and then its non-nullable reference-type members (strings, for a query object) are checked for null, before the action.</param>
/// <param name="Service">The service resolved for it (the service itself or the route model binder) and its registration.</param>
public sealed record RouteParameterDescription(
    string Name,
    Type Type,
    string Source,
    string? RouteKey,
    bool IsNullable,
    bool IsFormRequest,
    ServiceRegistrationDescription? Service);

/// <summary>One <c>[Can&lt;TUser&gt;]</c> check of a generated route.</summary>
/// <param name="Ability">The ability passed to the policy.</param>
/// <param name="Resource">The action parameter it authorizes.</param>
/// <param name="Policy">The policy service (<c>IResourcePolicy&lt;TUser, TResource&gt;</c>) and the class registered for it.</param>
public sealed record RoutePolicyDescription(string Ability, string Resource, ServiceRegistrationDescription Policy);

/// <summary>Everything LaraNet knows about one mapped route. See <see cref="RouteListing"/>.</summary>
public sealed record RouteDescription
{
    public required string Method { get; init; }
    public required string Template { get; init; }
    public bool IsFallback { get; init; }
    public string? ResourceAction { get; init; }

    /// <summary>True when the handler is a generated dispatcher. Otherwise only the method, template and middleware are known.</summary>
    public required bool IsGenerated { get; init; }

    /// <summary><c>Controller.Method</c> for a generated dispatcher, or a description of the hand-written handler.</summary>
    public required string Handler { get; init; }

    /// <summary>Middleware in the order it runs: global, then route (group), then attribute.</summary>
    public required IReadOnlyList<RouteMiddlewareDescription> Middleware { get; init; }

    public required RouteUserRequirement User { get; init; }

    /// <summary>The <c>[Can]</c> checks in the order they run. Empty for a hand-written handler.</summary>
    public required IReadOnlyList<RoutePolicyDescription> Policies { get; init; }

    /// <summary>The action's parameters in declaration order. Empty for a hand-written handler.</summary>
    public required IReadOnlyList<RouteParameterDescription> Parameters { get; init; }

    /// <summary>The controller class and its registration. Null for a hand-written handler.</summary>
    public ServiceRegistrationDescription? Controller { get; init; }

    /// <summary>The route model parameters.</summary>
    public IEnumerable<RouteParameterDescription> RouteModels => Parameters.Where(static p => p.Source == RouteListing.RouteModelSource);

    /// <summary>The <c>[FromBody]</c> parameter, if any.</summary>
    public RouteParameterDescription? Body => Parameters.FirstOrDefault(static p => p.Source == RouteListing.BodySource);
}

/// <summary>
/// Describes mapped routes from the metadata the source generator puts on each dispatcher and from the service
/// registrations. Used by <c>Application.DescribeRoutes()</c> and <c>--routes</c>. Uses reflection; call it at
/// startup or from tooling, never per request.
/// </summary>
public static class RouteListing
{
    internal const string RouteModelSource = "route model";
    internal const string BodySource = "body";
    internal const string CurrentUserSource = "current user";

    /// <summary>
    /// Describes every endpoint in mapping order. <paramref name="registrations"/> are the service descriptors the
    /// provider was built from; <paramref name="services"/> answers for services the container provides itself.
    /// </summary>
    public static IReadOnlyList<RouteDescription> Describe(
        IEnumerable<RouteEndpoint> endpoints,
        IReadOnlyList<ServiceDescriptor> registrations,
        IServiceProvider? services = null,
        IReadOnlyList<Func<IServiceProvider, IMiddleware>>? globalMiddleware = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(registrations);
        var endpointList = endpoints as IReadOnlyCollection<RouteEndpoint> ?? endpoints.ToList();
        // Binder and policy classes the generator saw but did not register, from each generated assembly.
        var candidates = endpointList
            .Select(static e => e.Handler.Method.DeclaringType).OfType<Type>().Distinct()
            .SelectMany(static t => t.GetCustomAttributes<ConventionCandidateAttribute>(inherit: false))
            .GroupBy(static c => c.Service)
            .ToDictionary(static g => g.Key, static g => (IReadOnlyList<ConventionCandidateAttribute>)g.ToList());
        var lookup = new RegistrationLookup(registrations, services?.GetService(typeof(IServiceProviderIsService)) as IServiceProviderIsService, candidates);
        var global = (globalMiddleware ?? []).Select(f => DescribeFactory(RouteMiddlewareStage.Global, f, lookup)).ToList();

        var result = new List<RouteDescription>();
        foreach (var endpoint in endpointList)
        {
            var middleware = new List<RouteMiddlewareDescription>(global);
            middleware.AddRange(endpoint.RouteMiddlewares.Select(f => DescribeFactory(RouteMiddlewareStage.Route, f, lookup)));

            var method = endpoint.Handler.Method;
            var action = method.GetCustomAttribute<RouteActionAttribute>(inherit: false);
            if (action is null)
            {
                result.Add(new RouteDescription
                {
                    Method = endpoint.Method,
                    Template = endpoint.Template,
                    IsFallback = endpoint.IsFallback,
                    IsGenerated = false,
                    Handler = DescribeHandler(method),
                    Middleware = middleware,
                    User = RouteUserRequirement.Unknown,
                    Policies = [],
                    Parameters = [],
                });
                continue;
            }

            middleware.AddRange(action.Middleware.Where(t => endpoint.ExcludedMiddleware?.Contains(t) != true).Select(t =>
                new RouteMiddlewareDescription(RouteMiddlewareStage.Attribute, t, TypeName(t), lookup.Find(t))));

            var parameters = method.GetCustomAttributes<RouteParameterAttribute>(inherit: false)
                .OrderBy(static p => p.Position)
                .Select(p => new RouteParameterDescription(
                    p.Name, p.Type, p.Source, p.RouteKey, p.IsNullable, p.IsFormRequest,
                    p.Service is null ? null : lookup.Find(p.Service)))
                .ToList();
            var policies = method.GetCustomAttributes<RoutePolicyAttribute>(inherit: false)
                .OrderBy(static p => p.Order)
                .Select(p => new RoutePolicyDescription(p.Ability, p.Resource, lookup.Find(p.Policy)))
                .ToList();

            var users = parameters.Where(static p => p.Source == CurrentUserSource).ToList();
            var user = policies.Count > 0 || users.Any(static p => !p.IsNullable)
                ? RouteUserRequirement.Required
                : users.Count > 0 ? RouteUserRequirement.Optional : RouteUserRequirement.None;

            result.Add(new RouteDescription
            {
                Method = endpoint.Method,
                Template = endpoint.Template,
                IsFallback = endpoint.IsFallback,
                ResourceAction = endpoint.ActionName,
                IsGenerated = true,
                Handler = $"{TypeName(action.Controller)}.{action.Method}",
                Middleware = middleware,
                User = user,
                Policies = policies,
                Parameters = parameters,
                Controller = lookup.Find(action.Controller),
            });
        }
        return result;
    }

    /// <summary>Formats the descriptions as one block per route, for a terminal.</summary>
    public static string Format(IReadOnlyList<RouteDescription> routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var sb = new StringBuilder();
        sb.Append(routes.Count == 1 ? "1 route" : $"{routes.Count} routes")
            .Append(". Middleware runs top to bottom; a generated route then checks the user (401), then the body (415/400/422), query (422) and route models (404) in parameter order, then each [Can].")
            .AppendLine();

        foreach (var route in routes)
        {
            sb.AppendLine();
            sb.Append(route.Method).Append(' ').Append(route.Template).Append("  ->  ").Append(route.Handler);
            if (route.IsFallback) sb.Append(" (fallback)");
            if (route.ResourceAction != null) sb.Append(" (resource ").Append(route.ResourceAction).Append(')');
            if (!route.IsGenerated)
                sb.Append(" (not generated)");
            sb.AppendLine();

            var rows = new List<(string Label, string[] Cells)>();
            if (route.Middleware.Count == 0)
                rows.Add(("middleware", ["none"]));
            foreach (var mw in route.Middleware)
                rows.Add(("middleware", [mw.Name, mw.Stage.ToString().ToLowerInvariant(), mw.Registration is not null ? Registered(mw.Registration) : mw.Type is null ? "custom factory" : "framework"]));

            if (!route.IsGenerated)
            {
                Table(sb, rows);
                sb.AppendLine("  (hand-written handler: user, [Can] checks, parameters and services are unknown)");
                continue;
            }

            var userTypes = string.Join(", ", route.Parameters.Where(static p => p.Source == CurrentUserSource).Select(static p => TypeName(p.Type))
                .Concat(route.Policies.Select(static p => TypeName(p.Policy.ServiceType.GetGenericArguments()[0])))
                .Distinct());
            rows.Add(("user", [route.User switch
            {
                RouteUserRequirement.Required => $"required: {userTypes} (401 if no middleware called SetUser)",
                RouteUserRequirement.Optional => $"optional: {userTypes}? (null when anonymous)",
                _ => "not needed",
            }]));

            foreach (var policy in route.Policies)
            {
                var resource = route.Parameters.FirstOrDefault(p => p.Name == policy.Resource);
                rows.Add(("can", [
                    $"\"{policy.Ability}\" on {policy.Resource}" + (resource is null ? string.Empty : $" ({TypeName(resource.Type)})"),
                    TypeName(policy.Policy.ServiceType),
                    Registered(policy.Policy)]));
            }

            foreach (var p in route.Parameters)
            {
                var source = p.Source switch
                {
                    RouteModelSource or "route" when p.RouteKey is not null => $"{p.Source} {{{p.RouteKey}}}",
                    BodySource when p.IsFormRequest => "body, IFormRequest",
                    "query" when p.IsFormRequest => "query, IFormRequest",
                    CurrentUserSource when p.IsNullable => "current user, optional",
                    _ => p.Source,
                };
                var type = TypeName(p.Type) + (p.IsNullable && p.Source == RouteModelSource ? "? (null when missing)" : string.Empty);
                var service = p.Service is null
                    ? []
                    : p.Source == RouteModelSource
                        ? new[] { "via " + TypeName(p.Service.ServiceType), Registered(p.Service) }
                        : [Registered(p.Service)];
                rows.Add(("parameter", [p.Name, source, type, .. service]));
            }

            if (route.Controller is not null)
                rows.Add(("controller", [TypeName(route.Controller.ServiceType), Registered(route.Controller)]));

            Table(sb, rows);
        }
        return sb.ToString();
    }

    // Each label's rows share column widths, so the cells of one section line up.
    private static void Table(StringBuilder sb, List<(string Label, string[] Cells)> rows)
    {
        const int labelWidth = 12;
        foreach (var group in rows.GroupBy(static r => r.Label))
        {
            var widths = new int[group.Max(static r => r.Cells.Length)];
            foreach (var row in group)
            {
                for (var i = 0; i < row.Cells.Length - 1; i++)
                    widths[i] = Math.Max(widths[i], row.Cells[i].Length);
            }

            var first = true;
            foreach (var row in group)
            {
                var line = new StringBuilder("  ").Append((first ? row.Label : string.Empty).PadRight(labelWidth));
                first = false;
                for (var i = 0; i < row.Cells.Length; i++)
                {
                    if (i > 0)
                        line.Append("  ");
                    line.Append(i < row.Cells.Length - 1 ? row.Cells[i].PadRight(widths[i]) : row.Cells[i]);
                }
                sb.AppendLine(line.ToString().TrimEnd());
            }
        }
    }

    private static string Registered(ServiceRegistrationDescription registration)
    {
        if (!registration.IsRegistered)
            return registration.SkippedCandidates is { } skipped ? $"NOT REGISTERED ({skipped})" : "NOT REGISTERED";
        // "scoped" when the class is the service itself, "-> transient IssuePolicy" when another class serves it.
        var text = registration.Lifetime is not { } lifetime
            ? registration.Implementation
            : registration.ImplementationType == registration.ServiceType
                ? lifetime.ToString().ToLowerInvariant()
                : $"-> {lifetime.ToString().ToLowerInvariant()} {registration.Implementation}";
        return registration.OverriddenRegistrations switch
        {
            0 => text,
            1 => text + " (replaces 1 earlier registration)",
            var n => text + $" (replaces {n} earlier registrations)",
        };
    }

    private static RouteMiddlewareDescription DescribeFactory(
        RouteMiddlewareStage stage, Func<IServiceProvider, IMiddleware> factory, RegistrationLookup lookup)
        => MiddlewareFactory.TypeOf(factory) is { } type
            ? new RouteMiddlewareDescription(stage, type, TypeName(type), lookup.Find(type))
            // M25: middleware the framework builds itself (the default global stack, aliases such as throttle:60,1)
            // are named by their type or alias; they need no registration.
            : MiddlewareFactory.PriorityTypeOf(factory) is { } built
                ? new RouteMiddlewareDescription(stage, built, MiddlewareFactory.DisplayNameOf(factory) ?? TypeName(built), null)
                : new RouteMiddlewareDescription(stage, null, DescribeHandler(factory.Method), null);

    // A lambda's method is "<Define>b__1_0" on a compiler-generated class: name the method it was written in.
    private static string DescribeHandler(MethodInfo method)
    {
        var type = method.DeclaringType;
        while (type is not null && type.Name.Contains('<'))
            type = type.DeclaringType;
        var owner = type is null ? "?" : TypeName(type);
        if (!method.Name.Contains('<'))
            return $"{owner}.{method.Name}";
        // The enclosing method is between the first '<' and its matching '>': "<<Main>$>b__0_0" is in "<Main>$",
        // the compiler's name for top-level statements.
        var start = method.Name.IndexOf('<') + 1;
        var end = start;
        for (var depth = 1; end < method.Name.Length; end++)
        {
            if (method.Name[end] == '<')
                depth++;
            else if (method.Name[end] == '>' && --depth == 0)
                break;
        }
        var outer = end > start && end < method.Name.Length ? method.Name[start..end] : string.Empty;
        return outer switch
        {
            "" => $"lambda in {owner}",
            "<Main>$" => $"lambda in {owner} (top-level statements)",
            _ => $"lambda in {owner}.{outer}",
        };
    }

    internal static string TypeName(Type type) => TypeName(type, substitute: null);

    /// <summary>
    /// A C#-like name. <paramref name="substitute"/> closes an open generic definition without MakeGenericType
    /// (not trim-safe): its type parameters are replaced by position, including those inherited from a generic
    /// containing class, so <c>Outer&lt;&gt;.Repo</c> closed over <c>int</c> reads <c>Outer&lt;int&gt;.Repo</c>.
    /// </summary>
    private static string TypeName(Type type, Type[]? substitute)
    {
        if (type.IsGenericParameter)
        {
            return substitute is not null && type.DeclaringMethod is null && type.GenericParameterPosition < substitute.Length
                ? TypeName(substitute[type.GenericParameterPosition])
                : type.Name;
        }
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return TypeName(underlying, substitute) + "?";
        var alias = Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => "bool",
            TypeCode.Byte => "byte",
            TypeCode.SByte => "sbyte",
            TypeCode.Char => "char",
            TypeCode.Int16 => "short",
            TypeCode.UInt16 => "ushort",
            TypeCode.Int32 => "int",
            TypeCode.UInt32 => "uint",
            TypeCode.Int64 => "long",
            TypeCode.UInt64 => "ulong",
            TypeCode.Single => "float",
            TypeCode.Double => "double",
            TypeCode.Decimal => "decimal",
            TypeCode.String => "string",
            _ => type == typeof(object) ? "object" : null,
        };
        // An enum's type code is its underlying type's: never alias it.
        if (alias is not null && !type.IsEnum)
            return alias;

        // A nested type's generic arguments start with those of its containing types; the rest are its own.
        var args = type.IsGenericType ? type.GetGenericArguments() : [];
        var prefix = string.Empty;
        var inherited = 0;
        if (type.IsNested && type.DeclaringType is { } outer)
        {
            inherited = outer.IsGenericType ? Math.Min(outer.GetGenericArguments().Length, args.Length) : 0;
            prefix = TypeName(outer, args[..inherited].Select(a => Resolve(a, substitute)).ToArray()) + ".";
        }

        var tick = type.Name.IndexOf('`');
        var name = tick < 0 ? type.Name : type.Name[..tick];
        var own = args[inherited..];
        return own.Length == 0
            ? prefix + name
            : $"{prefix}{name}<{string.Join(", ", own.Select(a => TypeName(a, substitute)))}>";
    }

    private static Type Resolve(Type type, Type[]? substitute)
        => type.IsGenericParameter && type.DeclaringMethod is null && substitute is not null && type.GenericParameterPosition < substitute.Length
            ? substitute[type.GenericParameterPosition]
            : type;

    /// <summary>Answers "which registration does GetRequiredService(type) use?" the way Microsoft.Extensions.DependencyInjection does: the last one wins.</summary>
    private sealed class RegistrationLookup(
        IReadOnlyList<ServiceDescriptor> registrations,
        IServiceProviderIsService? isService,
        IReadOnlyDictionary<Type, IReadOnlyList<ConventionCandidateAttribute>> candidates)
    {
        private readonly Dictionary<Type, ServiceRegistrationDescription> _cache = [];

        public ServiceRegistrationDescription Find(Type serviceType)
        {
            if (_cache.TryGetValue(serviceType, out var cached))
                return cached;

            var matches = registrations.Where(d => !d.IsKeyedService && d.ServiceType == serviceType).ToList();
            ServiceRegistrationDescription result;
            if (matches.Count > 0)
            {
                result = Describe(serviceType, matches[^1], matches.Count - 1, closedOver: null);
            }
            else if (serviceType.IsConstructedGenericType &&
                     registrations.Where(d => !d.IsKeyedService && d.ServiceType == serviceType.GetGenericTypeDefinition()).ToList() is { Count: > 0 } open)
            {
                result = Describe(serviceType, open[^1], open.Count - 1, closedOver: serviceType.GetGenericArguments());
            }
            else if (isService?.IsService(serviceType) == true)
            {
                result = new ServiceRegistrationDescription(serviceType, true, null, null, "provided by the container", 0);
            }
            else
            {
                result = new ServiceRegistrationDescription(serviceType, false, null, null, "not registered", 0)
                {
                    SkippedCandidates = candidates.TryGetValue(serviceType, out var skipped) ? RouteBindingValidator.ExplainCandidates(skipped) : null,
                };
            }

            _cache[serviceType] = result;
            return result;
        }

        private static ServiceRegistrationDescription Describe(Type serviceType, ServiceDescriptor descriptor, int overridden, Type[]? closedOver)
        {
            Type? implementation = null;
            string text;
            if (descriptor.ImplementationType is { } type)
            {
                // An open generic registration (AddScoped(typeof(IRepo<>), typeof(Repo<>))): name the closed type
                // without MakeGenericType, which is not trim-safe.
                if (closedOver is not null && type == descriptor.ServiceType)
                {
                    // AddScoped(typeof(Repo<>)): the class serves itself, closed exactly as requested.
                    implementation = serviceType;
                    text = TypeName(serviceType);
                }
                else if (closedOver is not null && type.IsGenericTypeDefinition)
                {
                    text = TypeName(type, closedOver);
                }
                else
                {
                    implementation = type;
                    text = TypeName(type);
                }
            }
            else if (descriptor.ImplementationInstance is { } instance)
            {
                implementation = instance.GetType();
                text = "instance of " + TypeName(implementation);
            }
            else if (descriptor.ImplementationFactory is { } factory)
            {
                text = $"factory ({DescribeHandler(factory.Method)})";
            }
            else
            {
                text = "unknown";
            }
            return new ServiceRegistrationDescription(serviceType, true, descriptor.Lifetime, implementation, text, overridden);
        }
    }
}
