using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using Publishing.App.App.Models;
using Publishing.Data;

namespace Publishing.App.App.Http.Middleware;

/// <summary>
/// Stateless bearer-token authentication middleware.
/// Rejects anonymous/invalid requests with 401 before body parsing or database access,
/// and binds the authenticated author onto <see cref="Request"/> inline item storage.
/// </summary>
public sealed class AuthorAuthenticationMiddleware(AuthorTokenAuthenticator authenticator) : IMiddleware
{
    private static readonly Response InvalidAuthResponse = Response.Json(
        new ErrorResponse("Invalid authentication token."),
        AppJsonContext.Default.ErrorResponse,
        statusCode: 401)
        .WithHeader("WWW-Authenticate", "Bearer")
        .Freeze();

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var result = authenticator.Authenticate(request.Header("Authorization"));
        if (!result.IsAuthenticated)
        {
            return result.Failure == AuthorAuthFailure.Missing
                ? request.Unauthenticated() // the same 401 as [CurrentUser] and [Can]: see AppServiceProvider
                : InvalidAuthResponse;
        }

        var author = result.Author!;
        request.SetUser(author);
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Author-Id", author.IdText);
    }
}
