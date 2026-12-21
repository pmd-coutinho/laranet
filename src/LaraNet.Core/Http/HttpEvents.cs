using System.Text;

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
/// <remarks>
/// <see cref="MemoryBytes"/> is lazy diagnostic metadata: unless an explicit value is supplied to the 6-argument
/// constructor, it is measured via <see cref="GC.GetTotalMemory(bool)"/> on first read and cached after the first
/// read for the lifetime of the event. Listeners that do not read <see cref="MemoryBytes"/> (such as Pulse's default
/// recorders) avoid cross-heap Server GC contention. <see cref="long.MinValue"/> is reserved as the uncomputed
/// sentinel so the event remains 64 bytes with zero extra fields. Structural equality, <see cref="GetHashCode"/>,
/// and <see cref="ToString"/> do not trigger a memory read and treat <see cref="MemoryBytes"/> as non-identity
/// diagnostic metadata.
/// </remarks>
public sealed record RequestHandled
{
    private const long UncomputedMemory = long.MinValue;
    private long _memoryBytes;

    public Request Request { get; init; }
    public Response Response { get; init; }
    public TimeSpan Duration { get; init; }
    public string? RouteTemplate { get; init; }
    public string? ControllerAction { get; init; }

    public long MemoryBytes
    {
        get
        {
            var value = Volatile.Read(ref _memoryBytes);
            if (value != UncomputedMemory)
                return value;

            var measured = GC.GetTotalMemory(false);
            var prior = Interlocked.CompareExchange(ref _memoryBytes, measured, UncomputedMemory);
            return prior != UncomputedMemory ? prior : measured;
        }
        init => _memoryBytes = value;
    }

    internal bool HasReadMemory => Volatile.Read(ref _memoryBytes) != UncomputedMemory;

    public RequestHandled(
        Request Request,
        Response Response,
        TimeSpan Duration,
        string? RouteTemplate,
        string? ControllerAction)
    {
        this.Request = Request;
        this.Response = Response;
        this.Duration = Duration;
        this.RouteTemplate = RouteTemplate;
        this.ControllerAction = ControllerAction;
        _memoryBytes = UncomputedMemory;
    }

    public RequestHandled(
        Request Request,
        Response Response,
        TimeSpan Duration,
        string? RouteTemplate,
        string? ControllerAction,
        long MemoryBytes)
    {
        this.Request = Request;
        this.Response = Response;
        this.Duration = Duration;
        this.RouteTemplate = RouteTemplate;
        this.ControllerAction = ControllerAction;
        _memoryBytes = MemoryBytes;
    }

    public bool Equals(RequestHandled? other)
        => other is not null
           && EqualityComparer<Request>.Default.Equals(Request, other.Request)
           && EqualityComparer<Response>.Default.Equals(Response, other.Response)
           && Duration.Equals(other.Duration)
           && EqualityComparer<string?>.Default.Equals(RouteTemplate, other.RouteTemplate)
           && EqualityComparer<string?>.Default.Equals(ControllerAction, other.ControllerAction);

    public override int GetHashCode()
        => HashCode.Combine(Request, Response, Duration, RouteTemplate, ControllerAction);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Request = ");
        builder.Append(Request);
        builder.Append(", Response = ");
        builder.Append(Response);
        builder.Append(", Duration = ");
        builder.Append(Duration);
        builder.Append(", RouteTemplate = ");
        builder.Append(RouteTemplate);
        builder.Append(", ControllerAction = ");
        builder.Append(ControllerAction);
        builder.Append(", MemoryBytes = ");
        var value = Volatile.Read(ref _memoryBytes);
        if (value != UncomputedMemory)
            builder.Append(value);
        else
            builder.Append("<not read>");
        return true;
    }

    public void Deconstruct(
        out Request Request,
        out Response Response,
        out TimeSpan Duration,
        out string? RouteTemplate,
        out string? ControllerAction,
        out long MemoryBytes)
    {
        Request = this.Request;
        Response = this.Response;
        Duration = this.Duration;
        RouteTemplate = this.RouteTemplate;
        ControllerAction = this.ControllerAction;
        MemoryBytes = this.MemoryBytes;
    }
}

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
