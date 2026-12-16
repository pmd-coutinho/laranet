namespace LaraNet.Core.Auth;

/// <summary>
/// Allocation-free outcome of a resource policy evaluation.
/// </summary>
public readonly record struct PolicyResult(bool IsAllowed, int StatusCode, string? Reason = null)
{
    public static PolicyResult Allow() => new(true, 200, null);

    public static PolicyResult Deny(string reason = "Forbidden", int statusCode = 403)
        => new(false, statusCode, reason);

    public static PolicyResult Conflict(string reason = "Conflict")
        => new(false, 409, reason);
}
