using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;

namespace IssueTracker.Round2.Http;

/// <summary>Resolves the bearer token to a demo user, or rejects the request with 401.</summary>
public sealed class AuthenticateBearer : IMiddleware
{
    private static readonly Response Unauthenticated = Response
        .Error(IssueMessages.AuthenticationRequired, 401)
        .WithHeader("WWW-Authenticate", "Bearer")
        .Freeze();

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = DemoUsers.FromAuthorizationHeader(request.Header("Authorization"));
        if (user is null)
            return ValueTask.FromResult(Unauthenticated);

        request.SetUser(user);
        return next(request);
    }
}
