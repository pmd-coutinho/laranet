using IssueTracker.Domain;
using IssueTracker.Round2.Http;
using IssueTracker.Round2.Requests;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.Round2.Controllers;

public sealed class IssuesController(IIssueStore store)
{
    [Get("/issues")]
    public Response Index(Request request)
    {
        var status = request.Query("status");
        var errors = IssueRules.ValidateListQuery(status, request.Query("limit"), out var limit);
        if (errors is not null)
            return Response.ValidationFailed(errors);

        return Response.Json(new IssueList(store.List(status, limit)), AppJsonContext.Default.IssueList);
    }

    [Get("/issues/{issue:int}")]
    public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);

    [Post("/issues")]
    [Middleware<AuthenticateBearer>]
    public Response Store([FromBody] CreateIssueRequest form, Request request)
    {
        var user = request.GetUser<User>()!;
        var issue = store.Create(user.Id, form.Title!, form.Description, form.Priority!);
        return Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
            .WithHeader("Location", $"/issues/{issue.Id}");
    }

    // [FromBody] comes first so an invalid body returns 422 before the binder's 404.
    [Put("/issues/{issue:int}")]
    [Middleware<AuthenticateBearer>]
    public Response Update([FromBody] UpdateIssueRequest form, Issue issue, Request request,
        IResourcePolicy<User, Issue> policy)
    {
        var decision = policy.Authorize(request.GetUser<User>()!, issue, "update");
        if (!decision.IsAllowed)
            return Response.Error(decision.Reason ?? "Forbidden", decision.StatusCode);

        var updated = store.Update(issue.Id, form.Title!, form.Description, form.Priority!, form.Status!);
        return updated is null
            ? Response.Error(IssueMessages.NotFound, 404)
            : Response.Json(updated, AppJsonContext.Default.Issue);
    }
}
