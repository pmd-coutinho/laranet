using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;

namespace IssueTracker.LaraNet;

/// <summary>Resolves the static bearer token to a demo user, or answers the framework's 401.</summary>
public sealed class Authenticate : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = DemoUsers.FromAuthorizationHeader(request.Header("Authorization"));
        if (user is null)
            return ValueTask.FromResult(request.Unauthenticated());

        request.SetUser(user);
        return next(request);
    }
}
