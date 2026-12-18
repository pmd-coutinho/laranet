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
