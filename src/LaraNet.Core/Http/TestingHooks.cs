using LaraNet.Core.Views;

namespace LaraNet.Core.Http;

/// <summary>
/// M19: the two places LaraNet.Testing reaches into a request: skipping middleware (Laravel's
/// <c>withoutMiddleware()</c>) and recording the views a request renders (<c>assertViewHas</c>). Both are off until a
/// test application switches them on, so a production request pays one static read per middleware and per view, and
/// nothing else. Once on, they act only on a request that carries the hook as a request item, which only the
/// in-process test client sets: other requests in the same process, including other tests running in parallel, are
/// not affected.
/// </summary>
internal static class TestingHooks
{
    internal const string MiddlewareFilterKey = "laranet.testing.middleware-filter";
    internal const string ViewRecorderKey = "laranet.testing.view-recorder";
    internal const string ActingAsKey = "laranet.testing.acting-as";

    /// <summary>True once any test application in this process has been created. Never switched off again.</summary>
    internal static volatile bool Active;

    /// <summary>The feature switch that keeps the hooks in a trimmed or AOT application (see <see cref="Supported"/>).</summary>
    internal const string FeatureSwitch = "LaraNet.Testing.Hooks";

    /// <summary>
    /// M19 phase 2a: false only when the application turns the <c>LaraNet.Testing.Hooks</c> switch off. In a trimmed or
    /// AOT application the switch is off unless the application sets it (ILLink.Substitutions.xml makes this property
    /// the constant false, with the switch off by default), so the trimmer removes every hook it guards, and the fakes'
    /// seams are not in the output. LaraNet.Testing's AOT proof sets the switch on.
    /// </summary>
    internal static bool Supported { get; } = !AppContext.TryGetSwitch(FeatureSwitch, out var enabled) || enabled;

    /// <summary>True when the hooks are compiled in and a test application has switched them on.</summary>
    internal static bool On => Supported && Active;

    /// <summary>
    /// True when the request's filter says to skip the middleware that <paramref name="factory"/> resolves. The filter
    /// gets the middleware type, or null for a middleware added with a hand-written factory.
    /// </summary>
    internal static bool Skips(Request request, Func<IServiceProvider, IMiddleware> factory)
        => request.GetItem<Func<Type?, bool>>(MiddlewareFilterKey) is { } filter && filter(MiddlewareFactory.TypeOf(factory));

    internal static void ViewRendered(Request request, Template view)
        => request.GetItem<Action<Template>>(ViewRecorderKey)?.Invoke(view);
}
