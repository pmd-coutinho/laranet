using System.Security.Claims;
using IssueTracker.Domain;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;

namespace IssueTracker.MinimalApi;

public static class IssueEndpoints
{
    public static void MapIssues(this IEndpointRouteBuilder app)
    {
        var issues = app.MapGroup("/issues");
        issues.MapGet("/", List);
        issues.MapGet("/{id:int}", Show);
        issues.MapPost("/", Create).RequireAuthorization().CheckContentTypeAfterAuth();
        issues.MapPut("/{id:int}", Update).RequireAuthorization().CheckContentTypeAfterAuth();
    }

    // Routing answers a non-JSON content type with an empty 415 *before* authorization runs (AcceptsMatcherPolicy).
    // Clearing the inferred accepts metadata leaves the check to body binding, which runs after auth and throws a
    // BadHttpRequestException(415) for JsonBodyExceptionHandler.
    private static RouteHandlerBuilder CheckContentTypeAfterAuth(this RouteHandlerBuilder builder)
        => builder.WithMetadata(new AcceptsMetadata([]));

    private static Results<Ok<IssueList>, UnprocessableEntity<ValidationErrors>> List(
        HttpRequest request, IIssueStore store)
    {
        // Scalar binding joins values and drops empty entries. Keep multiplicity for the contract.
        var statuses = request.Query["status"];
        var limits = request.Query["limit"];
        var status = statuses.Count == 1 ? statuses[0] : null;
        var limit = limits.Count > 1 ? string.Empty : limits.FirstOrDefault();
        var errors = IssueRules.ValidateListQuery(status, limit, out var parsedLimit, statuses.Count > 1);
        if (errors is not null)
            return TypedResults.UnprocessableEntity(new ValidationErrors(errors));

        return TypedResults.Ok(new IssueList(store.List(status, parsedLimit)));
    }

    private static Results<Ok<Issue>, NotFound<ErrorResponse>> Show(int id, IIssueStore store)
        => store.Find(id) is { } issue
            ? TypedResults.Ok(issue)
            : TypedResults.NotFound(new ErrorResponse(IssueMessages.NotFound));

    private static Results<Created<Issue>, UnprocessableEntity<ValidationErrors>> Create(
        CreateIssueRequest request, ClaimsPrincipal principal, IIssueStore store)
    {
        var errors = IssueRules.ValidateCreate(request.Title, request.Description, request.Priority);
        if (errors is not null)
            return TypedResults.UnprocessableEntity(new ValidationErrors(errors));

        var user = DemoBearerHandler.ToUser(principal);
        var issue = store.Create(user.Id, request.Title!, request.Description, request.Priority!);
        return TypedResults.Created($"/issues/{issue.Id}", issue);
    }

    private static Results<Ok<Issue>, UnprocessableEntity<ValidationErrors>, NotFound<ErrorResponse>, JsonHttpResult<ErrorResponse>> Update(
        int id, UpdateIssueRequest request, ClaimsPrincipal principal, IIssueStore store)
    {
        var errors = IssueRules.ValidateUpdate(request.Title, request.Description, request.Priority, request.Status);
        if (errors is not null)
            return TypedResults.UnprocessableEntity(new ValidationErrors(errors));

        if (store.Find(id) is not { } existing)
            return TypedResults.NotFound(new ErrorResponse(IssueMessages.NotFound));

        if (!IssueRules.CanUpdate(DemoBearerHandler.ToUser(principal), existing))
            return TypedResults.Json(new ErrorResponse(IssueMessages.NotOwner), statusCode: StatusCodes.Status403Forbidden);

        var updated = store.Update(id, request.Title!, request.Description, request.Priority!, request.Status!);
        return updated is null
            ? TypedResults.NotFound(new ErrorResponse(IssueMessages.NotFound))
            : TypedResults.Ok(updated);
    }
}
