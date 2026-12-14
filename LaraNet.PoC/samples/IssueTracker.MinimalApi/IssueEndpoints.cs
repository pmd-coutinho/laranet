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
        issues.MapGet("/search", Search);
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

    // GET /issues/search (SPEC.md), parsed by hand. Scalar binding ([AsParameters] or int? parameters) would join
    // repeated values, drop empty ones and answer a bad integer with an empty 400, so read the raw collection.
    private static Results<Ok<IssueSearchPage>, UnprocessableEntity<ValidationErrors>> Search(
        HttpRequest request, IIssueStore store)
    {
        Dictionary<string, string[]>? bindingErrors = null;
        var q = Single(request.Query, "q", IssueRules.SearchTextInvalid, ref bindingErrors);
        var status = Single(request.Query, "status", IssueRules.StatusInvalid, ref bindingErrors);
        var priority = Single(request.Query, "priority", IssueRules.PriorityFilterInvalid, ref bindingErrors);
        var owner = Integer(request.Query, "owner", IssueRules.OwnerInvalid, ref bindingErrors);
        var sort = Single(request.Query, "sort", IssueRules.SortInvalid, ref bindingErrors);
        var page = Integer(request.Query, "page", IssueRules.PageInvalid, ref bindingErrors);
        var perPage = Integer(request.Query, "per_page", IssueRules.PerPageInvalid, ref bindingErrors);

        var errors = IssueRules.ValidateSearch(q, status, priority, owner, sort, page, perPage);
        if (bindingErrors is not null)
        {
            errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (key, messages) in bindingErrors)
                errors[key] = messages;
        }
        if (errors is not null)
            return TypedResults.UnprocessableEntity(new ValidationErrors(errors));

        return TypedResults.Ok(store.Search(IssueRules.ToSearch(q!, status, priority, owner, sort, page, perPage)));
    }

    // One value, or null for a missing key. A repeated key (even with an empty entry) records the key's message.
    private static string? Single(IQueryCollection query, string key, string message, ref Dictionary<string, string[]>? errors)
    {
        var values = query[key];
        if (values.Count <= 1)
            return values.Count == 0 ? null : values[0] ?? string.Empty;
        (errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[key] = [message];
        return null;
    }

    // Decimal digits only: no sign, whitespace or NUL. A value that does not parse records the key's message.
    private static int? Integer(IQueryCollection query, string key, string message, ref Dictionary<string, string[]>? errors)
    {
        var value = Single(query, key, message, ref errors);
        if (value is null)
            return null;
        if (!value.Contains('\0') && int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        (errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[key] = [message];
        return null;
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
