using IssueTracker.Domain;
using IssueTracker.Round3.Http;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.Round3.Controllers;

public sealed class IssuesController
{
    [Get("/issues")]
    public Response Index(Request request, IIssueStore store)
    {
        var errors = IssueRules.ValidateListQuery(request.Query("status"), request.Query("limit"), out var limit);
        if (errors is not null)
            return Response.ValidationFailed(errors);
        return Response.Json(new IssueList(store.List(request.Query("status"), limit)), AppJsonContext.Default.IssueList);
    }

    [Get("/issues/{issue:int}")]
    public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);

    [Post("/issues")]
    [Middleware<Authenticate>]
    public Response Store([CurrentUser] User user, [FromBody] CreateIssueRequest form, IIssueStore store)
    {
        var issue = store.Create(user.Id, form.Title!, form.Description, form.Priority!);
        return Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
            .WithHeader("Location", $"/issues/{issue.Id}");
    }

    [Put("/issues/{issue:int}")]
    [Middleware<Authenticate>]
    [Can<User>("update", nameof(issue))]
    public Response Update([FromBody] UpdateIssueRequest form, Issue issue, IIssueStore store)
    {
        var updated = store.Update(issue.Id, form.Title!, form.Description, form.Priority!, form.Status!);
        return updated is null
            ? Response.Error(IssueMessages.NotFound, 404)
            : Response.Json(updated, AppJsonContext.Default.Issue);
    }
}
