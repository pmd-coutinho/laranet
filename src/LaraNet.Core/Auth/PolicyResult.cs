namespace LaraNet.Core.Auth;

/// <summary>
/// Allocation-free outcome of a policy or gate check: Laravel's <c>Illuminate\Auth\Access\Response</c>. A gate callback
/// may return a <see cref="bool"/> (converted implicitly), a <see cref="PolicyResult"/> or null (no answer).
/// </summary>
public readonly record struct PolicyResult(bool IsAllowed, int StatusCode, string? Reason = null)
{
    /// <summary>Laravel's <c>code()</c>: an application-defined code, such as <c>"insufficient_funds"</c>.</summary>
    public object? Code { get; init; }

    /// <summary>
    /// True when the status was set (<see cref="DenyWithStatus"/>, <see cref="DenyAsNotFound"/>,
    /// <see cref="WithStatus"/>, or an M4 <see cref="Deny"/> with a status other than 403): Laravel's <c>hasStatus</c>.
    /// </summary>
    public bool HasStatus { get; init; }

    /// <summary>
    /// True for a gate callback's plain <c>false</c> (or <c>true</c>), as opposed to a <c>Response</c>: only a plain
    /// false is replaced by the gate's default denial response, as in Laravel. Not part of equality.
    /// </summary>
    internal bool FromBoolean { get; init; }

    /// <summary>Laravel's <c>message()</c>: the reason given, or null.</summary>
    public string? Message => Reason;

    /// <summary>Laravel's <c>denied()</c>.</summary>
    public bool IsDenied => !IsAllowed;

    /// <summary>Laravel's <c>status()</c>: the status set, or null.</summary>
    public int? Status => HasStatus ? StatusCode : null;

    /// <summary>An allow with no message.</summary>
    public static PolicyResult Allow() => new(true, 200, null);

    /// <summary>Laravel's <c>Response::allow($message, $code)</c>.</summary>
    public static PolicyResult Allow(string? message, object? code = null) => new(true, 200, message) { Code = code };

    /// <summary>M4's denial: <paramref name="reason"/> (default <c>Forbidden</c>) with <paramref name="statusCode"/> (default 403).</summary>
    public static PolicyResult Deny(string reason = "Forbidden", int statusCode = 403)
        => new(false, statusCode, reason) { HasStatus = statusCode != 403 };

    /// <summary>
    /// Laravel's <c>Response::deny($message, $code)</c>: a 403 whose message defaults to null, which renders as
    /// <c>This action is unauthorized.</c>
    /// </summary>
    public static PolicyResult Denied(string? message = null, object? code = null) => new(false, 403, message) { Code = code };

    /// <summary>Laravel's <c>Response::denyWithStatus($status, $message, $code)</c>.</summary>
    public static PolicyResult DenyWithStatus(int status, string? message = null, object? code = null)
        => new(false, status, message) { Code = code, HasStatus = true };

    /// <summary>Laravel's <c>Response::denyAsNotFound($message, $code)</c>: a denial rendered as 404.</summary>
    public static PolicyResult DenyAsNotFound(string? message = null, object? code = null) => DenyWithStatus(404, message, code);

    /// <summary>M4's conflict: a 409 denial.</summary>
    public static PolicyResult Conflict(string reason = "Conflict")
        => new(false, 409, reason) { HasStatus = true };

    /// <summary>Laravel's <c>withStatus($status)</c>.</summary>
    public PolicyResult WithStatus(int status) => this with { StatusCode = status, HasStatus = true };

    /// <summary>Laravel's <c>asNotFound()</c>.</summary>
    public PolicyResult AsNotFound() => WithStatus(404);

    /// <summary>Laravel's <c>authorize()</c>: returns this when allowed, else throws <see cref="AuthorizationException"/>.</summary>
    public PolicyResult Authorize() => IsAllowed ? this : throw new AuthorizationException(this);

    /// <summary>A gate callback's <c>true</c> or <c>false</c>: Laravel's <c>Response::allow()</c> or <c>Response::deny()</c>.</summary>
    public static implicit operator PolicyResult(bool allowed)
        => allowed ? Allow() with { FromBoolean = true } : Denied() with { FromBoolean = true };

    /// <summary>
    /// Equal when the outcome, status code, message and code are equal. <see cref="HasStatus"/> is left out, so M4's
    /// comparisons hold: <c>PolicyResult.Deny("x", 404) == new PolicyResult(false, 404, "x")</c>.
    /// </summary>
    public bool Equals(PolicyResult other)
        => IsAllowed == other.IsAllowed && StatusCode == other.StatusCode && Reason == other.Reason
            && Equals(Code, other.Code);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(IsAllowed, StatusCode, Reason, Code);
}

/// <summary>
/// Laravel's <c>Illuminate\Auth\Access\AuthorizationException</c>: a denied <see cref="PolicyResult.Authorize"/>,
/// <c>request.Gate().Authorize(...)</c> or form request <c>Authorize</c>. The exception handler renders it as 403 with
/// its message, or with the response's status (and the message, or the status text) when one was set.
/// </summary>
public sealed class AuthorizationException : Exception
{
    /// <summary>Laravel's default message.</summary>
    public const string DefaultMessage = "This action is unauthorized.";

    /// <summary>An exception for a denial (Laravel's <c>setResponse($response)</c>: <c>Response::authorize</c> throws this).</summary>
    public AuthorizationException(PolicyResult response)
        : base(response.Reason ?? DefaultMessage)
    {
        Response = response;
        HasResponse = true;
    }

    /// <summary>An exception with a message (Laravel's <c>new AuthorizationException($message, $code)</c>), without a response.</summary>
    public AuthorizationException(string? message = null, object? code = null)
        : base(message ?? DefaultMessage)
    {
        // toResponse(): Response::deny($this->message, $this->code).
        Response = PolicyResult.Denied(message ?? DefaultMessage, code);
    }

    /// <summary>The denial (Laravel's <c>toResponse()</c>).</summary>
    public PolicyResult Response { get; private set; }

    /// <summary>
    /// True when the exception carries the gate's or policy's response (Laravel's <c>response()</c> is not null). Only
    /// then does a denial with a status render with the response's message; otherwise it renders with the status text.
    /// </summary>
    public bool HasResponse { get; }

    /// <summary>Laravel's <c>withStatus($status)</c>: renders as that status.</summary>
    public AuthorizationException WithStatus(int status)
    {
        Response = Response.WithStatus(status);
        return this;
    }

    /// <summary>Laravel's <c>asNotFound()</c>.</summary>
    public AuthorizationException AsNotFound() => WithStatus(404);

    /// <summary>The denial's code.</summary>
    public object? Code => Response.Code;

    /// <summary>Laravel's <c>hasStatus()</c>.</summary>
    public bool HasStatus => Response.HasStatus;

    /// <summary>Laravel's <c>status()</c>: the status set, or null.</summary>
    public int? Status => Response.Status;

    /// <summary>Laravel's <c>toResponse()</c>.</summary>
    public PolicyResult ToResponse() => Response;
}
