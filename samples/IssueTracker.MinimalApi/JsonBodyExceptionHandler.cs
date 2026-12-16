using IssueTracker.Domain;
using Microsoft.AspNetCore.Diagnostics;

namespace IssueTracker.MinimalApi;

/// <summary>
/// Turns Minimal API body binding failures (thrown because ThrowOnBadRequest is on) into the contract's 415/400 bodies.
/// </summary>
public sealed class JsonBodyExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException badRequest)
            return false;

        var (status, message) = badRequest.StatusCode == StatusCodes.Status415UnsupportedMediaType
            ? (StatusCodes.Status415UnsupportedMediaType, "Expected a JSON content type.")
            : (StatusCodes.Status400BadRequest, "Invalid JSON request payload.");

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ErrorResponse(message), AppJsonContext.Default.ErrorResponse, cancellationToken: cancellationToken);
        return true;
    }
}
