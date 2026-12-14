using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;

namespace IssueTracker.LaraNet;

/// <summary>Resolves the static bearer token to a demo user, or answers 401.</summary>
public sealed class Authenticate : IMiddleware
{
    private static readonly Response Unauthorized = Response.Error(IssueMessages.AuthenticationRequired, 401)
        .WithHeader("WWW-Authenticate", "Bearer").Freeze();

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = DemoUsers.FromAuthorizationHeader(request.Header("Authorization"));
        if (user is null)
            return ValueTask.FromResult(Unauthorized);

        request.SetUser(user);
        return next(request);
    }
}
