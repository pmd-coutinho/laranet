using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Web;

namespace LaraNet.Testing.Auth;

/// <summary>The user <c>ActingAs</c> set: the user object, the ID the application finds them by, and the guard.</summary>
public sealed record ActingAs(object User, string? Id, string? Guard);

/// <summary>
/// How <c>ActingAs</c> signs a user in: the seam between the test client and the application's authentication. The
/// default is <see cref="SessionActingAsDriver"/>, the session login of M9. A driver for M17's guards plugs in
/// here (<see cref="TestApplicationOptions.ActingAsDriver"/>) and the tests keep calling <c>ActingAs</c>.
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
/// runs, so send its credentials with <c>WithToken</c> as well. M17's other guards are not driven yet.
/// </summary>
public sealed class SessionActingAsDriver : IActingAsDriver
{
    public async ValueTask SignInAsync(TestApplication app, ActingAs actingAs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(actingAs);
        if (actingAs.Guard is { } guard && guard != "web")
            throw new NotSupportedException($"The session login has no guard '{guard}'. ActingAs signs in through M9's session login; a driver for M17's guards is not written yet.");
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
