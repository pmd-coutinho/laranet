using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Requests;
using PoC.App.App.Services;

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
        if (SessionAuthors.Attempt(form.Email, form.Password) is not { } author)
            return await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans("auth.failed")] }).WithInputAsync(request).ConfigureAwait(false);

        request.Login(author, author.IdText);
        var home = urls.Has("posts.index") ? urls.Route("posts.index") : urls.Route("home");
        return Redirect.Intended(request, home).With(request, "status", request.Trans("messages.status.welcome_back", ("name", author.Name)));
    }

    [Post("/logout")]
    public Response Destroy(Request request)
    {
        request.Logout();
        return Redirect.To("/").With(request, "status", request.Trans("messages.status.signed_out"));
    }
}
