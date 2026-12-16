using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Web;

namespace LaraNet.Testing.Auth;

/// <summary>
/// The user <c>ActingAs</c> set: the user object, the ID the application finds them by (for the session login), the
/// guard (null for the default guard), and, for <c>Sanctum.ActingAs</c>, the token.
/// </summary>
public sealed record ActingAs(object User, string? Id, string? Guard, IAccessToken? Token = null);

/// <summary>
/// How <c>ActingAs</c> signs a user in: the seam between the test client and the application's authentication. The
/// default is <see cref="GuardActingAsDriver"/> (M17's guards) for an application with <c>services.AddAuth(...)</c>,
/// and <see cref="SessionActingAsDriver"/> (M9's session login) for one without it. Set
/// <see cref="TestApplicationOptions.ActingAsDriver"/> to choose.
/// </summary>
public interface IActingAsDriver
{
    /// <summary>Signs the user in before the first request after <c>ActingAs</c>.</summary>
    ValueTask SignInAsync(TestApplication app, ActingAs actingAs, CancellationToken ct);

    /// <summary>
    /// After each response, with the request the application handled: false when the application signed the user out
    /// (a logout) or signed someone else in, which ends <c>ActingAs</c>, as Laravel's guard forgets or replaces its user.
    /// </summary>
    bool IsStillSignedIn(Request request, ActingAs actingAs);

    /// <summary>Prepares each request while acting, before the pipeline runs.</summary>
    void Prepare(Request request, ActingAs actingAs);
}

/// <summary>
/// <c>ActingAs</c> through the session login (M9's <c>request.Login(user, id)</c>), which M17's session guard still reads
/// after its own key:
/// <list type="bullet">
/// <item>The user's ID is stored in the session the test's cookies carry (or a new one), where <c>AuthenticateSession</c>
/// finds it and asks the application's <c>ISessionUserProvider</c> for the user. Unlike <c>request.Login</c>, the session
/// ID and CSRF token are not regenerated, as Laravel's <c>actingAs</c> regenerates nothing.</item>
/// <item>The user object is also set on each request (<c>request.SetUser</c>) before the pipeline, so, as in Laravel, the
/// user need not exist in the application's store for <c>[CurrentUser]</c> and <c>[Can]</c> to see it.</item>
/// <item>When the application signs the user out, or signs another user in, acting stops. An expired session does not
/// stop it: the next request is still the user's, as Laravel's guard keeps its user.</item>
/// </list>
/// An application without sessions (an API) gets only the per-request user; its own authentication middleware still
/// runs, so send its credentials with <c>WithToken</c> as well.
/// <para>M19 phase 2a keeps this driver for applications without <c>services.AddAuth(...)</c>: they sign users in with
/// M9's <c>request.Login(user, id)</c> and have no guard to set a user on, so the session login is the only way in.
/// With <c>AddAuth</c>, <see cref="GuardActingAsDriver"/> is the default.</para>
/// </summary>
public sealed class SessionActingAsDriver : IActingAsDriver
{
    public async ValueTask SignInAsync(TestApplication app, ActingAs actingAs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(actingAs);
        if (actingAs.Guard is { } guard && guard != "web")
            throw new NotSupportedException($"The session login has no guard '{guard}'. This application has no services.AddAuth(...), so ActingAs signs in through M9's session login, which has only the web guard.");
        if (!app.Sessions.Available)
            return;
        var id = actingAs.Id ?? throw new InvalidOperationException(
            "ActingAs needs the user's ID for the session login: ActingAs(user, id), or set TestApplicationOptions.UserId.");
        await app.Sessions.UpdateAsync(state => state.Data[SessionAuth.UserIdKey] = id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Still acting while the request ends with the user signed in: <c>request.Logout()</c> clears the user and
    /// <c>request.Login(other)</c> replaces it (with another ID in the session). The session's user provider may load
    /// its own copy of the user, so the same object, an equal one, or the same ID in the session all count. An expired
    /// session does not end acting, as in Laravel, where the guard keeps the user <c>actingAs</c> gave it.
    /// </summary>
    public bool IsStillSignedIn(Request request, ActingAs actingAs)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actingAs);
        if (request.GetItem<object>(AuthRequestExtensions.UserItemKey) is not { } user)
            return false;
        if (ReferenceEquals(user, actingAs.User) || user.Equals(actingAs.User))
            return true;
        return actingAs.Id is not null && request.WebState?.Session?.Get(SessionAuth.UserIdKey) == actingAs.Id;
    }

    public void Prepare(Request request, ActingAs actingAs) => request.SetUser(actingAs.User);
}
