using LaraNet.Core.Http;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Exceptions;

/// <summary>
/// Dispatched when <see cref="ExceptionHandler"/> reports an exception (supporting Telescope's
/// <c>ExceptionWatcher</c> and Pulse's <c>Exceptions</c> recorder).
/// </summary>
public sealed record ExceptionReported(
    Exception Exception,
    LogLevel Level,
    IReadOnlyDictionary<string, object?>? Context,
    Request? Request = null);
