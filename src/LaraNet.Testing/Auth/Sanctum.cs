using LaraNet.Core.Auth;

namespace LaraNet.Testing.Auth;

/// <summary>Laravel Sanctum's testing helper, <c>Sanctum::actingAs($user, $abilities, $guard)</c>.</summary>
public static class Sanctum
{
    /// <summary>
    /// <c>Sanctum::actingAs($user, $abilities, $guard = 'sanctum')</c>: later requests run as <paramref name="user"/> on the
    /// Sanctum guard, with a token that can do <paramref name="abilities"/> (every ability for <c>*</c>; none by
    /// default, as in Laravel). The token is the user's current access token (<see cref="IHasApiTokens.WithAccessToken"/>)
    /// and the request's (<c>request.CurrentAccessToken()</c>, <c>TokenCan</c>, the <c>abilities</c> and <c>ability</c>
    /// middleware). No token is stored. Returns the user.
    /// </summary>
    public static TUser ActingAs<TUser>(TestApplication app, TUser user, IEnumerable<string>? abilities = null, string guard = "sanctum")
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(guard);
        var token = new ActingAsToken([.. abilities ?? []]);
        (user as IHasApiTokens)?.WithAccessToken(token);
        app.ActingAs(user, guard, null, token);
        return user;
    }
}

/// <summary>
/// The token <see cref="Sanctum.ActingAs{TUser}"/> gives the user, Laravel's mocked <c>PersonalAccessToken</c>:
/// <c>can($ability)</c> is true for the listed abilities, or for any ability when <c>*</c> is listed.
/// </summary>
public sealed class ActingAsToken(IReadOnlyList<string> abilities) : IAccessToken
{
    /// <summary>The abilities given to <c>Sanctum.ActingAs</c>.</summary>
    public IReadOnlyList<string> Abilities { get; } = abilities;

    public bool Can(string ability) => Abilities.Contains("*") || Abilities.Contains(ability);
}
