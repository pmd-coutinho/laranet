using LaraNet.Core.Http;

namespace LaraNet.Core.Auth.Events;

// Laravel's Illuminate\Auth\Events. Dispatched through IEventDispatcher when one is registered (services.AddEvents)
// and something listens; never allocated otherwise. Credentials never include the password: Laravel's events carry
// it, but a listener that logs the event would then log the password, so LaraNet removes every key containing
// "password" before dispatching (a documented difference).

/// <summary><c>Attempting</c>: before the provider is asked for the user.</summary>
public sealed record Attempting(string Guard, IReadOnlyDictionary<string, string?> Credentials, bool Remember);

/// <summary><c>Validated</c>: the credentials matched a user, before login.</summary>
public sealed record Validated(string Guard, object User);

/// <summary><c>Authenticated</c>: the guard has a user for this request.</summary>
public sealed record Authenticated(string Guard, object User);

/// <summary><c>Login</c>: the user signed in (also through a remember cookie, with <see cref="Remember"/> true).</summary>
public sealed record Login(string Guard, object User, bool Remember);

/// <summary><c>Failed</c>: the credentials matched no user, or the password was wrong (<see cref="User"/> is then set).</summary>
public sealed record Failed(string Guard, object? User, IReadOnlyDictionary<string, string?> Credentials);

/// <summary><c>Logout</c>.</summary>
public sealed record Logout(string Guard, object? User);

/// <summary><c>CurrentDeviceLogout</c>: <c>logoutCurrentDevice</c>, or the session's password hash went stale.</summary>
public sealed record CurrentDeviceLogout(string Guard, object? User);

/// <summary><c>OtherDeviceLogout</c>: <c>logoutOtherDevices</c> succeeded.</summary>
public sealed record OtherDeviceLogout(string Guard, object User);

/// <summary>
/// <c>Lockout</c>: login throttling refused a request. Requests are pooled: read <see cref="Request"/> in the listener,
/// during the dispatch, and never keep it.
/// </summary>
public sealed record Lockout(Request Request);

/// <summary>Sanctum's <c>TokenAuthenticated</c>: a personal access token authenticated the request.</summary>
public sealed record TokenAuthenticated(PersonalAccessToken Token);

/// <summary><c>Registered</c>: a user signed up. The application dispatches it; <c>SendEmailVerificationNotification</c> listens.</summary>
public sealed record Registered(object User);

/// <summary><c>Verified</c>: the user verified their address (<c>EmailVerificationRequest::fulfill</c>).</summary>
public sealed record Verified(object User);

/// <summary><c>PasswordReset</c>: the password was reset. The application dispatches it from the reset callback, as Breeze does.</summary>
public sealed record PasswordReset(object User);

/// <summary><c>PasswordResetLinkSent</c>: the broker mailed a reset link.</summary>
public sealed record PasswordResetLinkSent(object User);
