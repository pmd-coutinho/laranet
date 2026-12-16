using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Publishing.App.App.Http.Requests;

namespace Publishing.App.App.Http.Controllers.Web;

/// <summary>
/// M14: stores the chosen language in the session, where <see cref="SetLocale"/> reads it on every later request,
/// and goes back to the page the form was on.
/// </summary>
public sealed class LocaleController
{
    [Post("/locale")]
    public Response Update([FromBody] LocaleRequest form, Request request)
    {
        request.Session().Put("locale", form.Locale);
        // This request already runs in the old locale: switch it so the flash message is in the new one.
        request.SetLocale(form.Locale);
        return Redirect.Back(request).With(request, "status", request.Trans("messages.status.locale_changed"));
    }
}
