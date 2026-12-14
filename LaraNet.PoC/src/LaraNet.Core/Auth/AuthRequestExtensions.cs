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
    }

    public static TUser? GetUser<TUser>(this Request request)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.GetItem<TUser>(UserItemKey);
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
