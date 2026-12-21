using LaraNet.Core.Diagnostics;

namespace LaraNet.Telescope.Recording;

/// <summary>
/// Owned, bounded raw HTTP request/response snapshot captured on the request thread
/// and parsed, scrubbed, and JSON-serialized off-thread by <see cref="TelescopeBuffer"/>.
/// Holds no references to pooled <c>HttpContext</c>, <c>Request</c>, or <c>Response</c> instances.
/// </summary>
internal sealed class RawRequestSnapshot
{
    public required Guid Uuid { get; init; }
    public required Guid BatchId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string Method { get; init; }
    public required string RawUri { get; init; }
    public required string IpAddress { get; init; }
    public required string ControllerAction { get; init; }
    public required int ResponseStatus { get; init; }
    public required double DurationMs { get; init; }
    public required double MemoryMb { get; init; }
    public required int MaxBytes { get; init; }
    public required KeyValuePair<string, string>[] RequestHeaders { get; init; }
    public KeyValuePair<string, string>[]? QueryParams { get; init; }
    public KeyValuePair<string, string>[]? FormParams { get; init; }
    public byte[]? RequestJsonBytes { get; init; }
    public bool RequestBodyExceededLimit { get; init; }
    public string[]? SessionKeys { get; init; }
    public required KeyValuePair<string, string>[] ResponseHeaders { get; init; }
    public required string ResponseContentType { get; init; }
    public string? ResponseBodyPreview { get; init; }
    public string? UserId { get; init; }
    public string? UserAvatar { get; init; }
}

/// <summary>
/// Owned raw SQL query snapshot captured on the request thread and hashed, scrubbed,
/// and JSON-serialized off-thread by <see cref="TelescopeBuffer"/>.
/// </summary>
internal sealed class RawQuerySnapshot
{
    public required Guid Uuid { get; init; }
    public required Guid BatchId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string ConnectionName { get; init; }
    public required string Sql { get; init; }
    public required IReadOnlyList<QueryParameter> Parameters { get; init; }
    public required double DurationMs { get; init; }
    public required bool Slow { get; init; }
    public string? Error { get; init; }
}
