using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;

namespace IssueTracker.Round3.Http;

/// <summary>Static bearer-token authentication (DemoUsers). Rejects anonymous requests with 401.</summary>
public sealed class Authenticate : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = DemoUsers.FromAuthorizationHeader(request.Header("Authorization"));
        if (user is null)
            return ValueTask.FromResult(BearerResponses.Challenge);
        request.SetUser(user);
        return next(request);
    }
}

/// <summary>Adds WWW-Authenticate: Bearer to the framework's own 401 as well.</summary>
public sealed class BearerResponses : IAuthorizationResponses
{
    internal static readonly Response Challenge = Response.Error(IssueMessages.AuthenticationRequired, 401)
        .WithHeader("WWW-Authenticate", "Bearer").Freeze();

    public Response Unauthenticated(Request request) => Challenge;

    public Response Denied(Request request, PolicyResult decision)
        => DefaultAuthorizationResponses.Instance.Denied(request, decision);
}
