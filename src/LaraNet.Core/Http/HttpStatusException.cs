using System.Text.Json.Nodes;
using LaraNet.Core.Queue;

namespace LaraNet.Core.Http;

/// <summary>
/// An exception that stands for an HTTP error status, like Laravel's <c>HttpExceptionInterface</c>: the kernel answers
/// it with that status and the exception's message instead of a logged 500. Its message is shown to the client, so
/// it must never carry secrets.
/// </summary>
public interface IHttpStatusException
{
    /// <summary>The response status, from 400 to 599.</summary>
    int StatusCode { get; }
}

/// <summary>
/// Turns the exceptions Laravel renders as HTTP errors into responses (M23): <see cref="ModelNotFoundException"/>
/// becomes a 404 (Laravel converts it to a <c>NotFoundHttpException</c>) and an <see cref="IHttpStatusException"/>
/// becomes its own status. The body is Laravel's JSON, <c>{"message": "..."}</c> printed with four-space indents and
/// unescaped slashes; the web group swaps it for the HTML page of the status when the client does not expect JSON.
/// Neither is reported to the log, as Laravel's <c>$internalDontReport</c> leaves them out.
/// </summary>
internal static class HttpExceptionRenderer
{
    public static bool TryRender(Exception error, out Response response)
    {
        int status;
        switch (error)
        {
            case ModelNotFoundException:
                status = 404;
                break;
            case IHttpStatusException http when http.StatusCode is >= 400 and <= 599:
                status = http.StatusCode;
                break;
            default:
                response = default!;
                return false;
        }

        response = Response.Json(new JsonObject { ["message"] = error.Message },
            JsonEncodingOptions.PrettyPrint | JsonEncodingOptions.UnescapedSlashes, status);
        return true;
    }
}
