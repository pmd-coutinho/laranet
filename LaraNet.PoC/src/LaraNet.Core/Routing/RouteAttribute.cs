using LaraNet.Core.Http;

namespace LaraNet.Core.Routing;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public class RouteAttribute(string method, string template) : Attribute
{
    public string Method { get; } = method;
    public string Template { get; } = template;
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class GetAttribute(string template) : RouteAttribute("GET", template);

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class PostAttribute(string template) : RouteAttribute("POST", template);

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class PutAttribute(string template) : RouteAttribute("PUT", template);

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class PatchAttribute(string template) : RouteAttribute("PATCH", template);

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class DeleteAttribute(string template) : RouteAttribute("DELETE", template);

/// <summary>
/// Attaches a route-level middleware to a controller class or specific action method.
/// Processed at compile time by LaraNet.Generators.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class MiddlewareAttribute<TMiddleware> : Attribute
    where TMiddleware : class, IMiddleware;

/// <summary>
/// Marks an action parameter to be deserialized from the JSON request body.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class FromBodyAttribute : Attribute;
