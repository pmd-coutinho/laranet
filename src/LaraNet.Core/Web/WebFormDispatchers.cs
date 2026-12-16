using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using LaraNet.Core.Routing;

namespace LaraNet.Core.Web;

/// <summary>
/// Pairs each generated JSON-only dispatcher with its form-capable twin (<c>{name}__WebForm</c>). The source generator
/// registers the pairs from a module initializer; a route mapped inside <c>router.Web()</c> gets the twin, every other
/// route keeps the JSON-only dispatcher, so API routes run exactly the code they ran before M9.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WebFormDispatchers
{
    private static readonly ConcurrentDictionary<MethodInfo, RouteHandler> Twins = new();

    /// <summary>Called by generated code only.</summary>
    public static void Register(RouteHandler json, RouteHandler webForm)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(webForm);
        Twins[json.Method] = webForm;
    }

    /// <summary>The dispatcher a web route should run for <paramref name="handler"/>.</summary>
    internal static RouteHandler ForWeb(RouteHandler handler)
        => !Twins.IsEmpty && handler.Target is null && Twins.TryGetValue(handler.Method, out var webForm) ? webForm : handler;

}
