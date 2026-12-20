namespace LaraNet.Core.Logging;

/// <summary>
/// Dispatched when a message is written to a <see cref="LogChannel"/> (Laravel's
/// <c>Illuminate\Log\Events\MessageLogged</c>).
/// </summary>
public sealed record MessageLogged(
    LogSeverity Level,
    string Message,
    IReadOnlyDictionary<string, object?> Context,
    IReadOnlyDictionary<string, object?> Extra,
    string Channel,
    DateTimeOffset Timestamp);
