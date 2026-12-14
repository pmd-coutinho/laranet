using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.Round2.Http;

/// <summary>Loads <c>{issue:int}</c> route values from the store.</summary>
public sealed class IssueBinder(IIssueStore store) : IRouteModelBinder<Issue, int>
{
    private static readonly Response Missing = Response.Error(IssueMessages.NotFound, 404).Freeze();

    public ValueTask<Issue?> BindAsync(int id, CancellationToken ct = default)
        => ValueTask.FromResult(store.Find(id));

    public Response NotFoundResponse => Missing;
}
