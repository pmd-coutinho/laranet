namespace LaraNet.Core.Http;

/// <summary>
/// Dispatched at the beginning of an HTTP request inside <see cref="HttpKernel"/>, before middleware and routing run,
/// so observability packages (Telescope, Pulse) can establish a per-request batch context.
/// </summary>
public sealed record RequestStarting(Request Request);

/// <summary>
/// Dispatched after an HTTP request completes inside <see cref="HttpKernel"/> (Laravel's
/// <c>Illuminate\Foundation\Http\Events\RequestHandled</c>), while the request scope is still active.
/// </summary>
public sealed record RequestHandled(
    Request Request,
    Response Response,
    TimeSpan Duration,
    string? RouteTemplate,
    string? ControllerAction,
    long MemoryBytes);

/// <summary>
/// Lightweight ambient holder for the active authenticated <see cref="Request"/> inside <see cref="HttpKernel"/>.
/// Active only while at least one consumer (such as Pulse's <c>UserJobsRecorder</c>) holds an <see cref="Enable"/>
/// token, and populated lazily only when a user is attached to a request (via <c>Request.SetUser</c>), so guest
/// requests and applications without an active consumer never write to an <see cref="AsyncLocal{T}"/>.
/// </summary>
public static class RequestContext
{
    private static readonly AsyncLocal<Request?> s_current = new();
    private static int s_enabledCount;

    public static Request? Current => Volatile.Read(ref s_enabledCount) > 0 ? s_current.Value : null;

    public static IDisposable Enable()
    {
        Interlocked.Increment(ref s_enabledCount);
        return new EnableToken();
    }

    internal static void Set(Request request)
    {
        if (Volatile.Read(ref s_enabledCount) == 0)
            return;
        if (!ReferenceEquals(s_current.Value, request))
            s_current.Value = request;
    }

    internal static void Clear()
    {
        if (Volatile.Read(ref s_enabledCount) == 0)
            return;
        if (s_current.Value is not null)
            s_current.Value = null;
    }

    private sealed class EnableToken : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Interlocked.Decrement(ref s_enabledCount) == 0)
                s_current.Value = null;
        }
    }
}
