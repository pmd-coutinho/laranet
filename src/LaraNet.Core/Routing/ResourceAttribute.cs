using LaraNet.Core.Http;

namespace LaraNet.Core.Routing;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public class ResourceAttribute(params string[] paths) : Attribute
{
    public string[] Paths { get; } = paths;
    public string[] Only { get; init; } = [];
    public string[] Except { get; init; } = [];
    public string[] Names { get; init; } = [];
    public string[] Parameters { get; init; } = [];
    public bool Shallow { get; init; }
    public bool Scoped { get; init; }
    public bool WithTrashed { get; init; }
    public string? Missing { get; init; }
    public bool Creatable { get; init; }
    public bool Destroyable { get; init; }
}

public sealed class ApiResourceAttribute(params string[] paths) : ResourceAttribute(paths);
public sealed class ResourcesAttribute(params string[] paths) : ResourceAttribute(paths);
public sealed class ApiResourcesAttribute(params string[] paths) : ResourceAttribute(paths);
public sealed class SingletonAttribute(params string[] paths) : ResourceAttribute(paths);
public sealed class ApiSingletonAttribute(params string[] paths) : ResourceAttribute(paths);

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class InvokeAttribute(string path, string method = "GET") : Attribute
{
    public string Path => path;
    public string Method => method;
}

public static class ResourceRegistration
{
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static void ConfigureResource(this IRouter router, string name, string action, bool scoped,
        bool trashed, Func<Request,Response>? missing)
    {
        var endpoint = router.Endpoints[^1];
        endpoint.Name = name;
        endpoint.ActionName = action;
        if (scoped) endpoint.ScopeBindingsEnabled = true;
        endpoint.AllowsTrashedBindings = trashed;
        if (missing != null) endpoint.MissingHandler = request => ValueTask.FromResult(missing(request));
    }
}

/// <summary>Generate dispatchers but leave mapping to the application.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ExplicitRoutesAttribute : Attribute;
