using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Services;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers.Web;

/// <summary>The sign-in page's model: whether the account pages exist (M17 phase 2, with PostgreSQL).</summary>
public sealed record LoginView(bool AccountPages);

/// <summary>Cookie sign-in and sign-out. The session ID and CSRF token change at both.</summary>
public sealed class SessionController
{
    [Get("/login")]
    public Response Create(Request request, UrlGenerator urls) => Views_Pages_Auth_Login.Render(request, new LoginView(urls.Has("register")));

    // A failed Validate() never reaches here: the web group redirects back with the errors and the email.
    [Post("/login")]
    public async Task<Response> Store([FromBody] LoginRequest form, Request request, UrlGenerator urls)
    {
        // M17: Auth::attempt on the session guard (Hash::check, session regenerated, password hash stored).
        var auth = request.Auth();
        if (!await auth.AttemptAsync(Credentials.Of(("email", form.Email), ("password", form.Password)), form.RememberMe).ConfigureAwait(false)
            || await auth.UserAsync<AuthenticatedAuthor>().ConfigureAwait(false) is not { } author)
            return await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans("auth.failed")] }).WithInputAsync(request).ConfigureAwait(false);

        var home = urls.Has("posts.index") ? urls.Route("posts.index") : urls.Route("home");
        return Redirect.Intended(request, home).With(request, "status", request.Trans("messages.status.welcome_back", ("name", author.Name)));
    }

    [Post("/logout")]
    public async Task<Response> Destroy(Request request)
    {
        // Laravel's logout: Auth::logout(), then invalidate the session (new ID and CSRF token).
        await request.Auth().LogoutAsync().ConfigureAwait(false);
        request.Session().Invalidate();
        return Redirect.To("/").With(request, "status", request.Trans("messages.status.signed_out"));
    }
}
