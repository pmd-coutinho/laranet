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
    where TMiddleware : class, IMiddleware
{
    public string[] Only { get; init; } = [];
    public string[] Except { get; init; } = [];
}

/// <summary>
/// Marks an action parameter to be deserialized from the JSON request body.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class FromBodyAttribute : Attribute;

/// <summary>
/// On an action parameter: bind the query string into this class or record (see the README, "Query strings").
/// On a member of that type (a property or a positional constructor parameter): set the query key it reads
/// (<see cref="Name"/>, default the camelCase member name) and the message of its 422 when the value does not
/// parse or is repeated (<see cref="InvalidMessage"/>). Processed at compile time by LaraNet.Generators.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property, AllowMultiple = false)]
public sealed class FromQueryAttribute : Attribute
{
    /// <summary>The query key a member reads. Only valid on a member of the query type.</summary>
    public string? Name { get; init; }

    /// <summary>Replaces the default 422 message of a member. Only valid on a member of the query type.</summary>
    public string? InvalidMessage { get; init; }
}
