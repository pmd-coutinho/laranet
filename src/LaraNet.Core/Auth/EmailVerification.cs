using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>MustVerifyEmail</c> contract and trait: a user who must confirm their address. Implement
/// <see cref="EmailVerifiedAt"/> (the <c>email_verified_at</c> column) and <see cref="GetEmailForVerification"/>
/// (the trait returns <c>$this-&gt;email</c>); the rest has the trait's behaviour. Implement
/// <see cref="SendEmailVerificationNotificationAsync"/> on the user to send another mail than <c>VerifyEmail</c>.
/// </summary>
public interface IMustVerifyEmail
{
    /// <summary><c>email_verified_at</c>: null until the address is verified.</summary>
    DateTimeOffset? EmailVerifiedAt { get; set; }

    /// <summary><c>getEmailForVerification()</c>.</summary>
    string GetEmailForVerification();

    /// <summary><c>hasVerifiedEmail()</c>.</summary>
    bool HasVerifiedEmail() => EmailVerifiedAt is not null;

    /// <summary><c>sendEmailVerificationNotification()</c>: by default the <c>VerifyEmail</c> notification.</summary>
    ValueTask SendEmailVerificationNotificationAsync(IServiceProvider services, CancellationToken ct = default)
        => AuthNotifications.Sender(services).SendEmailVerificationAsync(this, ct);
}

/// <summary>
/// The parts of Laravel's <c>MustVerifyEmail</c> trait that save the user (<c>markEmailAsVerified</c>,
/// <c>markEmailAsUnverified</c>), and of <c>EmailVerificationRequest</c> (<c>authorize</c>, <c>fulfill</c>). LaraNet
/// users are saved by their provider (<see cref="IUserProvider.SaveAsync"/>), not by themselves.
/// </summary>
public static class EmailVerification
{
    /// <summary>
    /// <c>markEmailAsVerified()</c>: sets <c>email_verified_at</c> to now (to the second, as the <c>timestamp</c>
    /// column keeps it) and saves the user through <paramref name="provider"/>.
    /// </summary>
    public static async ValueTask MarkAsVerifiedAsync(IMustVerifyEmail user, IUserProvider provider, TimeProvider? time = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(provider);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        user.EmailVerifiedAt = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        await provider.SaveAsync(user, ct).ConfigureAwait(false);
    }

    /// <summary><c>markEmailAsUnverified()</c>: clears <c>email_verified_at</c> and saves the user.</summary>
    public static async ValueTask MarkAsUnverifiedAsync(IMustVerifyEmail user, IUserProvider provider, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(provider);
        user.EmailVerifiedAt = null;
        await provider.SaveAsync(user, ct).ConfigureAwait(false);
    }

    /// <summary><c>sha1($user-&gt;getEmailForVerification())</c>: the <c>{hash}</c> of the verification URL.</summary>
    public static string Hash(string email)
    {
        ArgumentNullException.ThrowIfNull(email);
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(email)));
    }

    /// <summary>
    /// <c>EmailVerificationRequest::authorize()</c>: the signed-in user's key equals <paramref name="id"/> and the
    /// SHA-1 of their address equals <paramref name="hash"/>, both compared in fixed time.
    /// </summary>
    public static bool Authorize(object user, IUserProvider provider, string? id, string? hash)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(provider);
        if (!FixedTime.AreEqual(provider.GetAuthIdentifier(user), id ?? string.Empty))
            return false;
        return user is IMustVerifyEmail verifiable && FixedTime.AreEqual(Hash(verifiable.GetEmailForVerification()), hash ?? string.Empty);
    }

    /// <summary>
    /// <c>EmailVerificationRequest::fulfill()</c>: marks the user verified and dispatches <see cref="Verified"/>,
    /// unless they already were.
    /// </summary>
    public static async ValueTask FulfillAsync(IMustVerifyEmail user, IUserProvider provider, IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.HasVerifiedEmail())
            return;
        await MarkAsVerifiedAsync(user, provider, services.GetService<TimeProvider>(), ct).ConfigureAwait(false);
        await AuthEventDispatch.DispatchAsync(services, new Verified(user), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Laravel's <c>EmailVerificationRequest</c> for a route <c>verify-email/{id}/{hash}</c>: null when the signed-in
    /// user may verify (then <see cref="FulfillAsync(Request, CancellationToken)"/>), otherwise the 403
    /// <c>This action is unauthorized.</c> a failed <c>authorize()</c> gives.
    /// </summary>
    public static async ValueTask<Response?> AuthorizeAsync(Request request, string? id, string? hash)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = request.Auth();
        var user = await auth.UserAsync().ConfigureAwait(false);
        var provider = auth.Guard().Provider;
        if (user is null || provider is null || !Authorize(user, provider, id, hash))
            return RouteAuthorization.Denied(request.Services, request, PolicyResult.Deny("This action is unauthorized."));
        return null;
    }

    /// <summary><c>$request-&gt;fulfill()</c> for the signed-in user.</summary>
    public static async ValueTask FulfillAsync(Request request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var auth = request.Auth();
        if (await auth.UserAsync().ConfigureAwait(false) is IMustVerifyEmail user && auth.Guard().Provider is { } provider)
            await FulfillAsync(user, provider, request.Services, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Laravel's <c>EnsureEmailIsVerified</c> (<c>verified</c>, <c>verified:route</c>): a request without a user, or with
/// a <see cref="IMustVerifyEmail"/> user who has not verified, gets 403 <c>Your email address is not verified.</c>
/// when it expects JSON, and is otherwise redirected to <c>verification.notice</c> (or the given route), remembering
/// the page as Laravel's <c>Redirect::guest</c> does.
/// </summary>
public sealed class EnsureEmailIsVerified(string? redirectToRoute = null) : IMiddleware
{
    /// <summary>The route verification sends the user to; null is <c>verification.notice</c>.</summary>
    public string? RedirectToRoute { get; } = redirectToRoute;

    /// <summary><c>EnsureEmailIsVerified::redirectTo($route)</c>.</summary>
    public static Func<IServiceProvider, IMiddleware> RedirectTo(string route) => Requires.Verified(route);

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = request.GetUser<object>() ?? await request.Auth().UserAsync().ConfigureAwait(false);
        if (user is not null && (user is not IMustVerifyEmail verifiable || verifiable.HasVerifiedEmail()))
            return await next(request).ConfigureAwait(false);
        if (WebRequests.ExpectsJson(request))
            return Requires.JsonMessage("Your email address is not verified.", 403);
        if (request.IsWeb())
        {
            var session = request.Session();
            if (request.Method == "GET")
                session.Put(Session.IntendedUrlKey, WebRequests.BrowserPathAndQuery(request));
            else if (session.Get(Session.PreviousUrlKey) is { } previous)
                session.Put(Session.IntendedUrlKey, previous);
        }
        var urls = request.Services.GetRequiredService<UrlGenerator>();
        return Response.Redirect(urls.Route(request, RedirectToRoute ?? "verification.notice"));
    }
}

/// <summary>
/// Laravel's <c>SendEmailVerificationNotification</c> listener: on <see cref="Registered"/>, a
/// <see cref="IMustVerifyEmail"/> user who has not verified gets the verification mail. <c>AddAuth</c> registers it,
/// as Laravel's <c>EventServiceProvider::configureEmailVerification</c> does for every application.
/// </summary>
public sealed class SendEmailVerificationNotification : IListener
{
    /// <summary>The descriptor the event dispatcher uses (Core has no generated listeners of its own).</summary>
    internal static readonly QueueableDescriptor Descriptor = new(
        typeof(SendEmailVerificationNotification),
        typeof(SendEmailVerificationNotification).FullName!,
        QueueableKind.Listener,
        create: static _ => new SendEmailVerificationNotification(),
        handlers:
        [
            new ListenerHandler(typeof(Registered), static (listener, @event, invocation)
                => ((SendEmailVerificationNotification)listener).HandleAsync((Registered)@event, invocation.Services, invocation.CancellationToken)),
        ]);

    /// <summary><c>handle(Registered $event)</c>.</summary>
    public async ValueTask HandleAsync(Registered @event, IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event.User is IMustVerifyEmail user && !user.HasVerifiedEmail())
            await user.SendEmailVerificationNotificationAsync(services, ct).ConfigureAwait(false);
    }

    /// <summary>Registers the listener on <paramref name="events"/> once (Laravel skips it when the application already listens with it).</summary>
    internal static void Register(EventDispatcher events)
    {
        QueueRegistry.Register(Descriptor);
        lock (s_registered)
        {
            if (s_registered.TryGetValue(events, out _))
                return;
            s_registered.Add(events, Descriptor);
        }
        events.Listen<Registered, SendEmailVerificationNotification>();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EventDispatcher, object> s_registered = new();
}

/// <summary>
/// The <c>current_password[:guard]</c> rule of M15 on M17's guards, as Laravel's <c>validateCurrentPassword</c>: the
/// guard has a user and <c>Hash::check($value, $user-&gt;getAuthPassword())</c>. Registered per request scope by
/// <c>AddAuth</c>; it reads the request's <see cref="AuthManager"/>.
/// </summary>
/// <remarks>
/// Validation is synchronous, so the rule reads the user the guard has already loaded and never waits for a lookup:
/// the web group's session authentication loads the default guard's user, and <c>auth:guard</c> loads that guard's.
/// On a route where nothing has asked the guard for its user, the rule fails, as it does for a guest. Laravel loads
/// the user there; put the route behind <c>auth</c>, as Breeze does.
/// </remarks>
public sealed class GuardCurrentPasswordVerifier : Validation.ICurrentPasswordVerifier
{
    private readonly IServiceProvider? _services;

    /// <summary>Creates a verifier without a scope (uses <see cref="Auth"/> when set directly).</summary>
    public GuardCurrentPasswordVerifier()
    {
    }

    /// <summary>Creates a verifier bound to the request's scoped <see cref="IServiceProvider"/>.</summary>
    public GuardCurrentPasswordVerifier(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>Optional explicit auth manager override; otherwise looks up the active request's <see cref="AuthManager"/>.</summary>
    internal AuthManager? Auth { get; set; }

    public bool Check(object? password, string? guard)
    {
        var auth = Auth ?? (_services is not null ? ActiveAuthTable.TryGet(_services) : null);
        if (auth is null || password is not string plain)
            return false;
        var instance = auth.Guard(guard);
        if (!instance.HasUser)
            return false;
        var pending = instance.UserAsync(); // completes at once: the guard holds its user
        var user = pending.IsCompletedSuccessfully ? pending.Result : null;
        if (user is null || instance.Provider?.GetAuthPassword(user) is not { } hash)
            return false;
        var hasher = auth.Request.Services.GetRequiredService<Hashing.IHasher>();
        return hasher.Check(plain, hash);
    }
}
