using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Http;

namespace LaraNet.Testing.Auth;

/// <summary>
/// <c>ActingAs</c> on M17's guards, as Laravel's <c>actingAs($user, $guard)</c> does it:
/// <c>Auth::guard($guard)-&gt;setUser($user)</c> and <c>Auth::shouldUse($guard)</c>. The default for an application
/// with <c>services.AddAuth(...)</c>.
/// <list type="bullet">
/// <item>Nothing is written to the session and no cookie is set: the user is set on the guard of each request, which
/// is what Laravel's long-lived guard holds. The session guard, the token guard, the Sanctum guard and custom guards
/// all take the user through <see cref="IGuard.SetUser"/>. A session guard's <c>Authenticated</c> is raised once, when
/// <c>ActingAs</c> is called, as Laravel's <c>be()</c> raises it, and not again on each request.</item>
/// <item>The guard becomes the request's default guard, so <c>request.Auth().UserAsync()</c>, <c>[CurrentUser]</c>
/// and <c>[Can]</c> see the user, and the <c>auth:guard</c> middleware lets the request in.</item>
/// <item>When the application signs the user out of that guard, or signs another user in, acting stops, as Laravel's
/// guard forgets or replaces its user.</item>
/// </list>
/// </summary>
public sealed class GuardActingAsDriver : IActingAsDriver
{
    /// <summary>Checks the guard exists, as <c>Auth::guard($name)</c> does; nothing else happens before the request.</summary>
    public ValueTask SignInAsync(TestApplication app, ActingAs actingAs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(actingAs);
        GuardName(app, actingAs);
        return ValueTask.CompletedTask;
    }

    /// <summary>Puts the user (and, for <c>Sanctum.ActingAs</c>, the token) on the request for its guard to take.</summary>
    public void Prepare(Request request, ActingAs actingAs)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actingAs);
        request.SetItem(TestingHooks.ActingAsKey, new ActingAsHook(actingAs.User, actingAs.Guard));
        // The guard becomes the default guard, so the request's user is the acting user from the start, for code that
        // reads it without resolving the guard (as Laravel's $request->user() resolves it).
        request.SetUser(actingAs.User);
        if (actingAs.Token is { } token)
            request.SetItem(LaraNet.Core.Auth.SanctumGuard.TokenItemKey, token);
    }

    /// <summary>
    /// False when the request's guard ended with no user (a logout) or with another user (a login). A request that never
    /// built the guard leaves acting on.
    /// </summary>
    public bool IsStillSignedIn(Request request, ActingAs actingAs)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actingAs);
        if (request.GetItem<AuthManager>(AuthManager.ItemKey) is not { } auth)
            return true;
        if (auth.BuiltGuard(actingAs.Guard ?? auth.Options.DefaultGuard) is not { } guard)
            return true;
        if (!guard.HasUser)
            return false;
        var pending = guard.UserAsync();
        if (!pending.IsCompletedSuccessfully)
            return true;
        return pending.Result is { } user && (ReferenceEquals(user, actingAs.User) || user.Equals(actingAs.User));
    }

    /// <summary>
    /// What Laravel's <c>be()</c> raises when it calls <c>setUser</c>, once, when <c>ActingAs</c> is called:
    /// <c>Authenticated</c> for a session guard. The token and Sanctum guards raise nothing, as Laravel's
    /// <c>TokenGuard</c> and <c>RequestGuard</c> do not; a custom guard's events are not raised (a parity gap).
    /// </summary>
    internal static void RaiseAuthenticated(TestApplication app, ActingAs actingAs)
    {
        var name = GuardName(app, actingAs);
        var options = (AuthOptions)app.Services.GetService(typeof(AuthOptions))!;
        if (options.Guards[name].Driver == GuardDrivers.Session
            && app.Services.GetService(typeof(LaraNet.Core.Events.IEventDispatcher)) is LaraNet.Core.Events.IEventDispatcher events
            && events.HasListeners<Authenticated>())
            events.Dispatch(new Authenticated(name, actingAs.User));
    }

    internal static string GuardName(TestApplication app, ActingAs actingAs)
    {
        var options = app.Services.GetService(typeof(AuthOptions)) as AuthOptions
                      ?? throw new InvalidOperationException("ActingAs on a guard needs services.AddAuth(...).");
        var name = actingAs.Guard ?? options.DefaultGuard;
        if (!options.Guards.ContainsKey(name))
            throw new InvalidOperationException($"Auth guard [{name}] is not defined.");
        return name;
    }
}
