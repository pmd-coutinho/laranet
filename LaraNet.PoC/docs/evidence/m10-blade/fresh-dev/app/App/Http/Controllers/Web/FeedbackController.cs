using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Requests;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>"Report a problem": a validated form that is not stored. A failed Validate() redirects back automatically.</summary>
public sealed class FeedbackController
{
    [Get("/feedback")]
    public Response Create(Request request) => Views_Pages_Feedback.Render(request);

    [Post("/feedback")]
    public Response Store([FromBody] FeedbackRequest form, Request request)
        => Redirect.Route(request, "feedback.create").With(request, "status", "Thanks, we got your report.");
}
