using LaraNet.Core.Http;

namespace LaraNet.Core.Auth;

/// <summary>
/// M19 phase 2a: what LaraNet.Testing's <c>ActingAs</c> puts on each test request (as the request item
/// <see cref="TestingHooks.ActingAsKey"/>): the user, and the guard to set it on (null for the default guard).
/// </summary>
internal sealed record ActingAsHook(object User, string? Guard);

// M19 phase 2a: the ActingAs seam (Laravel's actingAs: $auth->guard($guard)->setUser($user); $auth->shouldUse($guard)).
// Read only behind TestingHooks.On. Laravel's test application keeps one AuthManager, whose guard keeps the user from one
// request to the next; a LaraNet AuthManager lives for one request, so the test client puts the hook on every request
// while it acts as the user, and each request's manager sets the user on the guard when it builds that guard.
public sealed partial class AuthManager
{
    private ActingAsHook? _actingAs;
    private bool _actingAsQuiet;

    internal void UseActingAsGuard()
    {
        if (Request.GetItem<ActingAsHook>(TestingHooks.ActingAsKey) is not { } hook)
            return;
        _actingAs = hook;
        ShouldUse(hook.Guard);
    }

    private void ActAs(string name, IGuard guard)
    {
        if (_actingAs is not { } hook || !string.Equals(hook.Guard ?? Options.DefaultGuard, name, StringComparison.Ordinal))
            return;
        // Laravel sets the user once, at actingAs time, and its guard keeps it; here each request's guard takes it, so
        // the guard's events (Authenticated) are not raised again: the test client raised them when ActingAs was called.
        _actingAsQuiet = true;
        try
        {
            guard.SetUser(hook.User);
        }
        finally
        {
            _actingAsQuiet = false;
        }
    }

    /// <summary>The guard this request built under <paramref name="name"/>, or null when it built none.</summary>
    internal IGuard? BuiltGuard(string name)
    {
        if (_guard0 is not null && string.Equals(_guard0Name, name, StringComparison.Ordinal))
            return _guard0;
        return _overflowGuards?.GetValueOrDefault(name);
    }
}
