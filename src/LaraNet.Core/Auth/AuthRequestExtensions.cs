using LaraNet.Core.Http;

namespace LaraNet.Core.Auth;

/// <summary>
/// Typed accessors for storing the authenticated principal on <see cref="Request"/>
/// using its inline item storage (cleared automatically on <see cref="Request"/> reset).
/// </summary>
public static class AuthRequestExtensions
{
    public const string UserItemKey = "LaraNet.Auth.User";

    public static void SetUser<TUser>(this Request request, TUser user)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);
        request.SetItem(UserItemKey, user);
        if (request.InKernel)
            RequestContext.Set(request);
    }

    public static TUser? GetUser<TUser>(this Request request)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.GetItem<TUser>(UserItemKey);
    }

    /// <summary>
    /// The application's 401: the registered <see cref="IAuthorizationResponses"/> (for example from
    /// <c>services.AddAuthenticationChallenge("Bearer")</c>), or the default. Return it from authentication
    /// middleware so its 401 and the one <c>[CurrentUser]</c> and <c>[Can]</c> return are defined in one place.
    /// </summary>
    public static Response Unauthenticated(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RouteAuthorization.Unauthenticated(request.Services, request);
    }

    public static bool TryGetUser<TUser>(this Request request, out TUser user)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(request);
        var found = request.GetItem<TUser>(UserItemKey);
        if (found is not null)
        {
            user = found;
            return true;
        }

        user = null!;
        return false;
    }
}
