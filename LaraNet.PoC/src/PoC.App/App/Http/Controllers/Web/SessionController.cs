using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Requests;
using PoC.App.App.Http.Views;
using PoC.App.App.Services;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>Cookie sign-in and sign-out. The session ID and CSRF token change at both.</summary>
public sealed class SessionController
{
    private static readonly Dictionary<string, string[]> BadCredentials = new()
    {
        ["email"] = ["These credentials do not match our records."]
    };

    [Get("/login")]
    public Response Create(Request request)
        => Pages.Layout(request, "Sign in",
            "<form method=\"post\" action=\"/login\">" + Html.CsrfField(request) +
            Pages.Field(request, "email", "Email", null, "email") +
            Pages.Field(request, "password", "Password", null, "password") +
            "<button type=\"submit\">Sign in</button></form>");

    // A failed Validate() never reaches here: the web group redirects back with the errors and the email.
    [Post("/login")]
    public async Task<Response> Store([FromBody] LoginRequest form, Request request, UrlGenerator urls)
    {
        if (SessionAuthors.Attempt(form.Email, form.Password) is not { } author)
            return await Redirect.Back(request).WithErrors(request, BadCredentials).WithInputAsync(request).ConfigureAwait(false);

        request.Login(author, author.IdText);
        var home = urls.Has("posts.index") ? urls.Route("posts.index") : urls.Route("home");
        return Redirect.Intended(request, home).With(request, "status", $"Welcome back, {author.Name}.");
    }

    [Post("/logout")]
    public Response Destroy(Request request)
    {
        request.Logout();
        return Redirect.To("/").With(request, "status", "You have been signed out.");
    }
}
