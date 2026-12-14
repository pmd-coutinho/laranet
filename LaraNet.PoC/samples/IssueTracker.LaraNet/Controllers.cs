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
    public Response Index(Request request, IIssueStore store)
    {
        var errors = IssueRules.ValidateListQuery(request.Query("status"), request.Query("limit"), out var limit);
        if (errors is not null)
            return Response.ValidationFailed(errors);

        var items = store.List(request.Query("status"), limit);
        return Response.Json(new IssueList(items), AppJsonContext.Default.IssueList);
    }

    [Get("/issues/{issue:int}")]
    public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);

    [Post("/issues")]
    [Middleware<Authenticate>]
    public Response Store(Request request, [FromBody] CreateIssueRequest form, IIssueStore store)
    {
        request.TryGetUser<User>(out var user);
        var issue = store.Create(user!.Id, form.Title!, form.Description, form.Priority!);
        return Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
            .WithHeader("Location", $"/issues/{issue.Id}");
    }

    // [FromBody] before the bound issue: validation (422) wins over a missing issue (404).
    [Put("/issues/{issue:int}")]
    [Middleware<Authenticate>]
    public Response Update(Request request, [FromBody] UpdateIssueRequest form, Issue issue,
        IResourcePolicy<User, Issue> policy, IIssueStore store)
    {
        request.TryGetUser<User>(out var user);
        var decision = policy.Authorize(user!, issue, "update");
        if (!decision.IsAllowed)
            return Response.Error(decision.Reason ?? IssueMessages.NotOwner, decision.StatusCode);

        var updated = store.Update(issue.Id, form.Title!, form.Description, form.Priority!, form.Status!);
        return updated is null
            ? Response.Error(IssueMessages.NotFound, 404)
            : Response.Json(updated, AppJsonContext.Default.Issue);
    }
}
