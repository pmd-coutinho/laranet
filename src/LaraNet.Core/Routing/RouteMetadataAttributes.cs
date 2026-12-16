using System.ComponentModel;

namespace LaraNet.Core.Routing;

// Emitted by LaraNet.Generators on each generated dispatcher so the route listing (Application.DescribeRoutes,
// `--routes`) can show what the dispatcher does without source access. Read with reflection at listing time only:
// nothing on the request path reads them, and Build() does not either.

/// <summary>The controller action a generated dispatcher calls, and its <c>[Middleware&lt;T&gt;]</c> types in the order they run.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class RouteActionAttribute(Type controller, string method, params Type[] middleware) : Attribute
{
    /// <summary>The controller class.</summary>
    public Type Controller { get; } = controller;

    /// <summary>The action method name.</summary>
    public string Method { get; } = method;

    /// <summary>The action's <c>[Middleware&lt;T&gt;]</c> types: the controller's first, then the action's.</summary>
    public Type[] Middleware { get; } = middleware;
}

/// <summary>
/// One action parameter of a generated dispatcher and where its value comes from.
/// <see cref="Source"/> is a display name chosen by the generator ("route", "route model", "body", "service",
/// "current user", "request", "cancellation token"), so a new parameter source is listed without a runtime change.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class RouteParameterAttribute(int position, string name, Type type, string source) : Attribute
{
    /// <summary>The zero-based position of the parameter in the action.</summary>
    public int Position { get; } = position;

    /// <summary>The parameter name.</summary>
    public string Name { get; } = name;

    /// <summary>The parameter type, without nullable reference annotations.</summary>
    public Type Type { get; } = type;

    /// <summary>Where the value comes from, for example <c>body</c> or <c>route model</c>.</summary>
    public string Source { get; } = source;

    /// <summary>The route value the parameter reads, for route values and route models.</summary>
    public string? RouteKey { get; set; }

    /// <summary>The service the dispatcher resolves for this parameter: the service itself, or the route model binder.</summary>
    public Type? Service { get; set; }

    /// <summary>The parameter is declared nullable: an optional current user (null when anonymous), a route model that receives null instead of 404, or a nullable service, body or query parameter.</summary>
    public bool IsNullable { get; set; }

    /// <summary>The body or query object type implements <c>IFormRequest</c>, so it is validated (422) before the action runs.</summary>
    public bool IsFormRequest { get; set; }
}

/// <summary>One <c>[Can&lt;TUser&gt;]</c> check of a generated dispatcher, in the order the checks run.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class RoutePolicyAttribute(int order, string ability, string resource, Type policy) : Attribute
{
    /// <summary>The zero-based position of the check among the action's <c>[Can]</c> attributes.</summary>
    public int Order { get; } = order;

    /// <summary>The ability passed to the policy.</summary>
    public string Ability { get; } = ability;

    /// <summary>The action parameter the policy authorizes.</summary>
    public string Resource { get; } = resource;

    /// <summary>The policy service the dispatcher resolves: <c>IResourcePolicy&lt;TUser, TResource&gt;</c>.</summary>
    public Type Policy { get; } = policy;
}

/// <summary>
/// Emitted by LaraNet.Generators on <c>GeneratedDispatchers</c>: a binder or policy class in the project that implements a
/// service some route needs, but that <c>GeneratedRouteRegistry.RegisterControllers</c> does not register by convention.
/// Read only when that service is missing, by <c>Build()</c>'s startup check and by the route listing, so the error
/// names the class that exists and why it was skipped.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ConventionCandidateAttribute(Type service, string implementation, string reason) : Attribute
{
    /// <summary>The service the class implements, for example <c>IResourcePolicy&lt;User, Issue&gt;</c>.</summary>
    public Type Service { get; } = service;

    /// <summary>The class name as written in C#, for example <c>IssuePolicy</c>.</summary>
    public string Implementation { get; } = implementation;

    /// <summary>
    /// Why it was skipped: <c>RegisterExplicitly</c>, <c>Ambiguous</c> (several classes implement the service, LN012),
    /// <c>NoPublicConstructor</c>, <c>Generic</c> or <c>NotAccessible</c> (private or file-local).
    /// </summary>
    public string Reason { get; } = reason;
}
