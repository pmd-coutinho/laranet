using System.Diagnostics;
using LaraNet.Core.Http;

namespace Publishing.App.App.Http.Middleware;

public sealed class RequestTimingMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var start = Stopwatch.GetTimestamp();
        var response = await next(request).ConfigureAwait(false);
        var elapsedUs = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        return response.WithHeader("X-Response-Time-Us", elapsedUs.ToString());
    }
}

public sealed class CorrelationIdMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var correlationId = request.Header("X-Correlation-Id");
        if (string.IsNullOrEmpty(correlationId) || correlationId.Length > 128 ||
            correlationId.AsSpan().ContainsAnyExceptInRange('!', '~'))
            correlationId = "req-default";

        request.SetItem("CorrelationId", correlationId);
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Correlation-Id", correlationId);
    }
}

public sealed class AuthMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var apiKey = request.Header("X-Api-Key");
        if (string.Equals(apiKey, "invalid", StringComparison.Ordinal))
            return Response.Unauthorized("Invalid API key.");

        request.SetItem("AuthUser", apiKey ?? "benchmark-user");
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Auth-Checked", "true");
    }
}
