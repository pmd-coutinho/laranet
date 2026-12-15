using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Requests;
using PoC.App.App.Services;
using PoC.Data;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>Cookie sign-in and sign-out. The session ID and CSRF token change at both.</summary>
public sealed class SessionController
{
    [Get("/login")]
    public Response Create(Request request) => Views_Pages_Auth_Login.Render(request);

    // A failed Validate() never reaches here: the web group redirects back with the errors and the email.
    [Post("/login")]
    public async Task<Response> Store([FromBody] LoginRequest form, Request request, UrlGenerator urls)
    {
        // M17: Auth::attempt on the session guard (Hash::check, session regenerated, password hash stored).
        var auth = request.Auth();
        if (!await auth.AttemptAsync(Credentials.Of(("email", form.Email), ("password", form.Password))).ConfigureAwait(false)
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
