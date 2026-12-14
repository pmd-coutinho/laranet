using IssueTracker.Domain;
using LaraNet.Core.Http;

namespace IssueTracker.LaraNet;

public static class Errors
{
    public static Response Unauthorized()
        => Response.Json(new ErrorResponse(IssueMessages.AuthenticationRequired), AppJsonContext.Default.ErrorResponse, statusCode: 401)
            .WithHeader("WWW-Authenticate", "Bearer");

    public static Response NotFound()
        => Response.Json(new ErrorResponse(IssueMessages.NotFound), AppJsonContext.Default.ErrorResponse, statusCode: 404);

    public static Response Validation(Dictionary<string, string[]> errors)
        => Response.Json(new ValidationErrors(errors), AppJsonContext.Default.ValidationErrors, statusCode: 422);

    public static Response Denied(string? reason, int statusCode)
        => Response.Json(new ErrorResponse(reason ?? IssueMessages.NotOwner), AppJsonContext.Default.ErrorResponse, statusCode: statusCode);
}
