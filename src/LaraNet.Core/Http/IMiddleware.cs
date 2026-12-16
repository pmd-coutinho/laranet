namespace LaraNet.Core.Http;

/// <summary>
/// Continuation delegate for the functional middleware pipeline.
/// </summary>
public delegate ValueTask<Response> NextMiddleware(Request request);

/// <summary>
/// Contract-driven functional middleware interface.
/// Pass the current request to next and await the returned ValueTask once.
/// Hosted requests are reused after the response is written. Do not retain them.
/// </summary>
public interface IMiddleware
{
    ValueTask<Response> HandleAsync(Request request, NextMiddleware next);
}
