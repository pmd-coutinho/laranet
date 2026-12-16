using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.LaraNet;

public sealed class HealthController
{
    [Get("/health")]
    public Response Check() => Response.Text("OK");
}

public sealed class IssueController
{
    [Get("/issues")]
    public Response Index([FromQuery] IssueListQuery query, IIssueStore store)
        => Response.Json(new IssueList(store.List(query.Status, query.ListLimit)), AppJsonContext.Default.IssueList);

    [Get("/issues/search")]
    public Response Search([FromQuery] IssueSearchQuery query, IIssueStore store)
        => Response.Json(store.Search(query.ToSearch()), AppJsonContext.Default.IssueSearchPage);

    [Get("/issues/{issue:int}")]
    public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);

    [Post("/issues")]
    [Middleware<Authenticate>]
    public Response Store([CurrentUser] User user, [FromBody] CreateIssueRequest form, IIssueStore store)
    {
        var issue = store.Create(user.Id, form.Title, form.Description, form.Priority);
        return Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
            .WithHeader("Location", $"/issues/{issue.Id}");
    }

    // The dispatcher checks, in order: authentication, the body (422), the issue (404), then IssuePolicy (403).
    [Put("/issues/{issue:int}")]
    [Middleware<Authenticate>]
    [Can<User>("update", nameof(issue))]
    public Response Update([FromBody] UpdateIssueRequest form, Issue issue, IIssueStore store)
    {
        var updated = store.Update(issue.Id, form.Title, form.Description, form.Priority, form.Status);
        return updated is null
            ? Response.Error(IssueMessages.NotFound, 404)
            : Response.Json(updated, AppJsonContext.Default.Issue);
    }
}
