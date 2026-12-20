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
