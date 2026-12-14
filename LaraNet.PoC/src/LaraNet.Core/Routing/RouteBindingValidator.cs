using System.ComponentModel;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

/// <summary>
/// Emitted by LaraNet.Generators on each generated dispatcher: one per route value the action reads.
/// Lets the router reject a route whose template cannot supply that value when the route is mapped.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class RouteValueBindingAttribute(string name, string action, string sourceTemplate) : Attribute
{
    /// <summary>The route parameter name the dispatcher reads (case-insensitive).</summary>
    public string Name { get; } = name;

    /// <summary>The controller action, for example <c>IssueController.Update</c>.</summary>
    public string Action { get; } = action;

    /// <summary>The template in the action's route attribute.</summary>
    public string SourceTemplate { get; } = sourceTemplate;
}

/// <summary>
/// Emitted by LaraNet.Generators on each generated dispatcher: one per service it resolves
/// (DI parameters, route model binders, the controller and attribute middleware).
/// Lets the application report a missing registration when it is built, not on the first request.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class RequiresServiceAttribute(Type serviceType, string parameter, string action) : Attribute
{
    /// <summary>The service the dispatcher resolves with GetRequiredService.</summary>
    public Type ServiceType { get; } = serviceType;

    /// <summary>The action parameter, or <c>(controller)</c> / <c>(middleware)</c>.</summary>
    public string Parameter { get; } = parameter;

    /// <summary>The controller action, for example <c>IssueController.Update</c>.</summary>
    public string Action { get; } = action;
}

/// <summary>
/// Startup check that a mapped template supplies every route value its generated dispatcher reads.
/// Called by <see cref="RadixRouter.Map"/>. Custom <see cref="IRouter"/> implementations should call it too.
/// </summary>
public static class RouteBindingValidator
{
    /// <summary>Throws <see cref="InvalidOperationException"/> with a fix-it message when the template and handler disagree.</summary>
    public static void Validate(string method, string template, RouteHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        // Only generated dispatchers carry bindings; lambdas and hand-written handlers are skipped.
        var bindings = handler.Method.GetCustomAttributes<RouteValueBindingAttribute>(inherit: false);
        List<string>? templateParams = null;
        foreach (var binding in bindings)
        {
            templateParams ??= ParameterNames(template);
            if (templateParams.Contains(binding.Name, StringComparer.OrdinalIgnoreCase))
                continue;

            var available = templateParams.Count == 0
                ? "it has no route parameters"
                : "it declares " + string.Join(", ", templateParams.Select(static p => "{" + p + "}"));
            throw new InvalidOperationException(
                $"Route '{method} {template}' cannot bind '{binding.Name}' for {binding.Action}: {available}. " +
                $"The action reads '{{{binding.Name}}}' (its attribute template is '{binding.SourceTemplate}'). " +
                $"Rename the route parameter to '{{{binding.Name}}}', or rename it in the action's attribute and parameter as well.");
        }
    }

    private static List<string> ParameterNames(string template)
    {
        var names = new List<string>(2);
        var i = 0;
        while ((i = template.IndexOf('{', i)) >= 0)
        {
            var close = template.IndexOf('}', i + 1);
            if (close < 0)
                break;
            var inner = template.AsSpan(i + 1, close - i - 1);
            var colon = inner.IndexOf(':');
            names.Add(new string(colon >= 0 ? inner[..colon] : inner));
            i = close + 1;
        }
        return names;
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> listing every service a mapped generated dispatcher
    /// resolves that is not registered. Called by <c>ApplicationBuilder.Build</c> after routes are mapped.
    /// </summary>
    public static void ValidateServices(IEnumerable<RouteEndpoint> endpoints, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService(typeof(IServiceProviderIsService)) is not IServiceProviderIsService isService)
            return;

        var problems = new List<string>();
        var seen = new HashSet<(Type, string, string)>();
        foreach (var endpoint in endpoints)
        {
            foreach (var required in endpoint.Handler.Method.GetCustomAttributes<RequiresServiceAttribute>(inherit: false))
            {
                if (isService.IsService(required.ServiceType) || !seen.Add((required.ServiceType, required.Parameter, required.Action)))
                    continue;
                problems.Add($"  {endpoint.Method} {endpoint.Template} ({required.Action}): {Describe(required)}");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Some routes resolve services that are not registered, so every request to them would fail:" +
                Environment.NewLine + string.Join(Environment.NewLine, problems));
        }
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> listing every mapped route that needs an authenticated user
    /// but runs no middleware at all, so nothing can call <c>request.SetUser</c> and every request would get 401.
    /// Called by <c>ApplicationBuilder.Build</c>.
    /// </summary>
    public static void ValidateAuthentication(IEnumerable<RouteEndpoint> endpoints, bool hasGlobalMiddleware)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (hasGlobalMiddleware)
            return;

        var problems = new List<string>();
        foreach (var endpoint in endpoints)
        {
            if (endpoint.RouteMiddlewares.Length > 0 ||
                endpoint.Handler.Method.GetCustomAttribute<Auth.RequiresAuthenticatedUserAttribute>(inherit: false) is not { } marker)
            {
                continue;
            }
            problems.Add($"  {endpoint.Method} {endpoint.Template} ({marker.Action})");
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Some routes need an authenticated user ([CurrentUser] or [Can]) but no middleware runs before them, " +
                "so nothing calls request.SetUser and every request would get 401:" + Environment.NewLine +
                string.Join(Environment.NewLine, problems) + Environment.NewLine +
                "Add [Middleware<YourAuthentication>] to the action or controller, map the route in a router.Middleware<YourAuthentication>() group, " +
                "or add global middleware with WithMiddleware. Declare [CurrentUser] parameters nullable on routes that also serve anonymous requests.");
        }
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> listing every global or route (group) middleware type that is not
    /// registered, so every request through it would fail. Middleware attached with <c>Use&lt;T&gt;()</c>,
    /// <c>router.Middleware&lt;T&gt;()</c> or a group's <c>.Middleware&lt;T&gt;()</c> is checked; a hand-written factory
    /// is not, because its type is unknown. <c>[Middleware&lt;T&gt;]</c> is checked by <see cref="ValidateServices"/>.
    /// Called by <c>ApplicationBuilder.Build</c>.
    /// </summary>
    public static void ValidateMiddleware(
        IEnumerable<RouteEndpoint> endpoints,
        IReadOnlyList<Func<IServiceProvider, Http.IMiddleware>> globalMiddleware,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(globalMiddleware);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService(typeof(IServiceProviderIsService)) is not IServiceProviderIsService isService)
            return;

        var problems = new List<string>();
        foreach (var type in globalMiddleware.Select(Http.MiddlewareFactory.TypeOf).OfType<Type>().Distinct())
        {
            if (isService.IsService(type))
                continue;
            var name = TypeName(type);
            problems.Add($"  {name} (global middleware): register it with WithMiddleware(m => m.Use<{name}>()) or m.UseSingleton<{name}>(), " +
                $"which register it for you, or with services.AddScoped<{name}>().");
        }

        // One line per middleware type, naming every route it guards, in mapping order.
        var routesByType = new Dictionary<Type, List<string>>();
        foreach (var endpoint in endpoints)
        {
            foreach (var type in endpoint.RouteMiddlewares.Select(Http.MiddlewareFactory.TypeOf).OfType<Type>().Distinct())
            {
                if (isService.IsService(type))
                    continue;
                if (!routesByType.TryGetValue(type, out var routes))
                    routesByType[type] = routes = [];
                routes.Add($"{endpoint.Method} {endpoint.Template}");
            }
        }
        foreach (var (type, routes) in routesByType)
        {
            var name = TypeName(type);
            problems.Add($"  {name} (route middleware) on {string.Join(", ", routes)}: router.Middleware<{name}>() does not register it. " +
                $"Call services.AddScoped<{name}>(), or services.AddSingleton<{name}>() when it keeps no per-request state, in a provider or WithServices.");
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Some middleware is not registered, so every request through it would fail with 500:" +
                Environment.NewLine + string.Join(Environment.NewLine, problems));
        }
    }

    private static string Describe(RequiresServiceAttribute required)
    {
        var type = TypeName(required.ServiceType);
        if (required.Parameter == "(controller)")
            return $"controller {type} is not registered. Call GeneratedRouteRegistry.RegisterControllers(services) or register it yourself.";
        if (required.Parameter == "(middleware)")
            return $"middleware {type} from [Middleware<>] is not registered. Call GeneratedRouteRegistry.RegisterControllers(services) or register it yourself.";
        if (required.ServiceType.IsGenericType && required.ServiceType.GetGenericTypeDefinition() == typeof(IRouteModelBinder<,>))
        {
            var args = required.ServiceType.GetGenericArguments();
            return $"parameter '{required.Parameter}' needs a route model binder: {type} is not registered. " +
                $"Call services.AddRouteModelBinder<{TypeName(args[0])}, {TypeName(args[1])}, YourBinder>(), or add a class that implements it " +
                "to this project (GeneratedRouteRegistry.RegisterControllers registers it unless it is marked [RegisterExplicitly]).";
        }
        if (required.ServiceType.IsGenericType && required.ServiceType.GetGenericTypeDefinition() == typeof(Auth.IResourcePolicy<,>))
        {
            var args = required.ServiceType.GetGenericArguments();
            var subject = required.Parameter.StartsWith("[Can] ", StringComparison.Ordinal)
                ? $"[Can<{TypeName(args[0])}>] on '{required.Parameter[6..]}' needs a policy"
                : $"parameter '{required.Parameter}' needs a policy";
            return $"{subject}: {type} is not registered (the policy must implement exactly this interface). " +
                $"Call services.AddPolicy<{TypeName(args[0])}, {TypeName(args[1])}, YourPolicy>(), or add a class that implements it " +
                "to this project (GeneratedRouteRegistry.RegisterControllers registers it unless it is marked [RegisterExplicitly]).";
        }
        return $"parameter '{required.Parameter}' resolves {type} from DI, but it is not registered. " +
            "Register it, or if it should come from the route, check that the parameter and template segment names match.";
    }

    private static string TypeName(Type type)
    {
        if (!type.IsGenericType)
            return type.Name;
        var name = type.Name[..type.Name.IndexOf('`')];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(TypeName))}>";
    }
}
