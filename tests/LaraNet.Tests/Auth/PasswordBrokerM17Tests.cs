using System.Collections.Concurrent;
using System.Diagnostics;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Mail;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// A user with every phase 2 contract: <c>Authenticatable</c> (generated), <c>CanResetPassword</c>,
/// <c>MustVerifyEmail</c> and <c>Notifiable</c>, as Laravel's default <c>App\Models\User</c> with
/// <c>implements MustVerifyEmail</c>.
/// </summary>
[Authenticatable]
public sealed partial class M17Account : ICanResetPassword, IMustVerifyEmail, INotifiable, IMailRecipient
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? RememberToken { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }

    public string GetEmailForPasswordReset() => Email;
    public string GetEmailForVerification() => Email;
    public string? NotifiableKey => Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Counts the calls a test makes the user send (the listener tests).</summary>
    public int VerificationMailsSent { get; set; }

    public M17Account Copy() => new()
    {
        Id = Id, Name = Name, Email = Email, Password = Password, RememberToken = RememberToken, EmailVerifiedAt = EmailVerifiedAt,
    };
}

/// <summary>An Eloquent-like provider over a dictionary: every column is saved, as <c>$user-&gt;save()</c> does.</summary>
public sealed class M17AccountProvider(IHasher hasher, params M17Account[] users) : UserProvider<M17Account>(hasher)
{
    private readonly ConcurrentDictionary<int, M17Account> _users = new(users.ToDictionary(static u => u.Id));

    public M17Account? Stored(int id) => _users.TryGetValue(id, out var user) ? user : null;

    public IReadOnlyCollection<M17Account> All => _users.Values.ToArray();

    public M17Account Create(string name, string email, string password)
    {
        var user = new M17Account { Id = _users.Count + 1, Name = name, Email = email, Password = Hasher.Make(password) };
        _users[user.Id] = user;
        return user.Copy();
    }

    public override ValueTask<M17Account?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        => ValueTask.FromResult(int.TryParse(identifier, out var id) && _users.TryGetValue(id, out var user) ? user.Copy() : null);

    public override ValueTask<M17Account?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        var email = LookupCredentials(credentials).FirstOrDefault(static p => p.Key == "email").Value;
        return ValueTask.FromResult(email is null ? null : _users.Values.FirstOrDefault(u => u.Email == email)?.Copy());
    }

    protected override ValueTask SaveAsync(M17Account user, CancellationToken ct)
    {
        _users[user.Id] = user.Copy();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Laravel's <c>tests/Auth/AuthPasswordBrokerTest.php</c> (Laravel 12.77), test by test, with a recording token
/// repository and user provider in place of Mockery's; then the parts the PHP test mocks away: the timebox, the
/// <see cref="PasswordResetLinkSent"/> event and the manager (<c>PasswordBrokerManager</c>, <c>auth.passwords</c>).
/// </summary>
public sealed class PasswordBrokerM17Tests
{
    private static readonly HashManager Hasher = AuthTestApp.Hasher;

    /// <summary><c>m::mock(TokenRepositoryInterface::class)</c>: answers and a log of the calls.</summary>
    private sealed class RecordingTokens : ITokenRepository
    {
        public List<string> Calls { get; } = [];
        public bool Recent { get; set; }
        public bool Exists { get; set; }
        public string Token { get; set; } = "token";

        public ValueTask<string> CreateAsync(ICanResetPassword user, CancellationToken ct = default)
        {
            Calls.Add("create:" + user.GetEmailForPasswordReset());
            return ValueTask.FromResult(Token);
        }

        public ValueTask<bool> ExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default)
        {
            Calls.Add("exists:" + user.GetEmailForPasswordReset() + ":" + token);
            return ValueTask.FromResult(Exists);
        }

        public ValueTask<bool> RecentlyCreatedTokenAsync(ICanResetPassword user, CancellationToken ct = default)
        {
            Calls.Add("recentlyCreatedToken:" + user.GetEmailForPasswordReset());
            return ValueTask.FromResult(Recent);
        }

        public ValueTask DeleteAsync(ICanResetPassword user, CancellationToken ct = default)
        {
            Calls.Add("delete:" + user.GetEmailForPasswordReset());
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteExpiredAsync(CancellationToken ct = default)
        {
            Calls.Add("deleteExpired");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary><c>m::mock(UserProvider::class)</c>: <c>retrieveByCredentials</c> returns a set value and logs its argument.</summary>
    private sealed class RecordingUsers(object? user) : IUserProvider
    {
        public List<IReadOnlyDictionary<string, string?>> Lookups { get; } = [];

        public ValueTask<object?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
        {
            Lookups.Add(credentials);
            return ValueTask.FromResult(user);
        }

        public ValueTask<object?> RetrieveByIdAsync(string identifier, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<object?> RetrieveByTokenAsync(string identifier, string token, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask UpdateRememberTokenAsync(object user, string token, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<bool> ValidateCredentialsAsync(object user, IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask RehashPasswordIfRequiredAsync(object user, IReadOnlyDictionary<string, string?> credentials, bool force = false, CancellationToken ct = default) => throw new NotSupportedException();
        public string GetAuthIdentifier(object user) => "1";
        public string? GetAuthPassword(object user) => null;
        public string? GetRememberToken(object user) => null;
        public void SetRememberToken(object user, string? token) { }
    }

    /// <summary>A user that records <c>sendPasswordResetNotification($token)</c> instead of mailing.</summary>
    private sealed class ResettableUser(string email = "taylor@laravel.com") : ICanResetPassword
    {
        public List<string> NotifiedTokens { get; } = [];

        public string GetEmailForPasswordReset() => email;

        public ValueTask SendPasswordResetNotificationAsync(string token, IServiceProvider services, CancellationToken ct = default)
        {
            NotifiedTokens.Add(token);
            return ValueTask.CompletedTask;
        }
    }

    private static Dictionary<string, string?> Creds(params (string Key, string? Value)[] pairs) => pairs.ToDictionary(static p => p.Key, static p => p.Value);

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private static PasswordBroker Broker(RecordingTokens tokens, IUserProvider users) => new(tokens, users, NoServices, TimeSpan.Zero);

    [Fact]
    public async Task IfUserIsNotFoundErrorRedirectIsReturned()
    {
        var tokens = new RecordingTokens();
        Assert.Equal(PasswordBroker.InvalidUser, await Broker(tokens, new RecordingUsers(null)).SendResetLinkAsync(Creds(("email", "nobody@laravel.com"))));
        Assert.Empty(tokens.Calls);
    }

    [Fact]
    public async Task IfTokenIsRecentlyCreated()
    {
        var user = new ResettableUser();
        var tokens = new RecordingTokens { Recent = true };
        var users = new RecordingUsers(user);
        Assert.Equal(PasswordBroker.ResetThrottled, await Broker(tokens, users).SendResetLinkAsync(Creds(("email", "taylor@laravel.com"))));
        Assert.Equal(["recentlyCreatedToken:taylor@laravel.com"], tokens.Calls);
        Assert.Empty(user.NotifiedTokens);
    }

    [Fact]
    public async Task GetUserThrowsExceptionIfUserDoesntImplementCanResetPassword()
    {
        var broker = Broker(new RecordingTokens(), new RecordingUsers("bar"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await broker.GetUserAsync(Creds(("email", "foo"))));
        Assert.Equal("User must implement CanResetPassword interface.", error.Message);
    }

    [Fact]
    public async Task UserIsRetrievedByCredentials()
    {
        var user = new ResettableUser();
        var users = new RecordingUsers(user);
        Assert.Same(user, await Broker(new RecordingTokens(), users).GetUserAsync(Creds(("email", "foo"))));
        Assert.Equal("foo", Assert.Single(users.Lookups)["email"]);
    }

    [Fact]
    public async Task BrokerCreatesTokenAndRedirectsWithoutError()
    {
        var user = new ResettableUser();
        var tokens = new RecordingTokens();
        Assert.Equal(PasswordBroker.ResetLinkSent, await Broker(tokens, new RecordingUsers(user)).SendResetLinkAsync(Creds(("email", "taylor@laravel.com"))));
        Assert.Equal(["recentlyCreatedToken:taylor@laravel.com", "create:taylor@laravel.com"], tokens.Calls);
        Assert.Equal(["token"], user.NotifiedTokens);
    }

    [Fact]
    public async Task RedirectIsReturnedByResetWhenUserCredentialsInvalid()
    {
        var called = false;
        var status = await Broker(new RecordingTokens(), new RecordingUsers(null)).ResetAsync(Creds(("email", "creds")), (_, _) =>
        {
            called = true;
            return ValueTask.CompletedTask;
        });
        Assert.Equal(PasswordBroker.InvalidUser, status);
        Assert.False(called);
    }

    [Fact]
    public async Task RedirectReturnedByRemindWhenRecordDoesntExistInTable()
    {
        var user = new ResettableUser();
        var users = new RecordingUsers(user);
        var tokens = new RecordingTokens { Exists = false };
        var status = await Broker(tokens, users).ResetAsync(Creds(("email", "taylor@laravel.com"), ("token", "token")), static (_, _) => ValueTask.CompletedTask);
        Assert.Equal(PasswordBroker.InvalidToken, status);
        // Arr::except($creds, ['token']): the provider never sees the token.
        Assert.False(Assert.Single(users.Lookups).ContainsKey("token"));
        Assert.Equal(["exists:taylor@laravel.com:token"], tokens.Calls);
    }

    [Fact]
    public async Task ResetRemovesRecordOnReminderTableAndCallsCallback()
    {
        var user = new ResettableUser();
        var tokens = new RecordingTokens { Exists = true };
        (ICanResetPassword User, string Password)? received = null;
        var status = await Broker(tokens, new RecordingUsers(user)).ResetAsync(
            Creds(("email", "taylor@laravel.com"), ("password", "password"), ("token", "token")),
            (u, password) =>
            {
                received = (u, password);
                return ValueTask.CompletedTask;
            });
        Assert.Equal(PasswordBroker.PasswordReset, status);
        Assert.Same(user, received!.Value.User);
        Assert.Equal("password", received.Value.Password);
        Assert.Equal("delete:taylor@laravel.com", tokens.Calls[^1]);
    }

    [Fact]
    public async Task ExecutesCallbackInsteadOfSendingNotification()
    {
        var user = new ResettableUser();
        var executed = false;
        var status = await Broker(new RecordingTokens(), new RecordingUsers(user)).SendResetLinkAsync(Creds(("email", "taylor@laravel.com")), (_, token) =>
        {
            executed = token == "token";
            return ValueTask.FromResult<string?>(null);
        });
        Assert.Equal(PasswordBroker.ResetLinkSent, status);
        Assert.True(executed);
        Assert.Empty(user.NotifiedTokens);
    }

    // Beyond the PHP test: a callback's non-null result is the status (Laravel: `return $callback(...) ?? static::RESET_LINK_SENT`).
    [Fact]
    public async Task A_send_callbacks_result_is_the_status()
    {
        var status = await Broker(new RecordingTokens(), new RecordingUsers(new ResettableUser()))
            .SendResetLinkAsync(Creds(("email", "taylor@laravel.com")), static (_, _) => ValueTask.FromResult<string?>("custom.status"));
        Assert.Equal("custom.status", status);
    }

    // Laravel wraps both calls in a 200 ms Timebox: a missing user, a throttled user and a sent link all take as long,
    // so the answer's timing does not say which; a successful reset returns early.
    [Fact]
    public async Task SendResetLink_takes_the_timebox_whatever_the_answer_and_a_reset_returns_early()
    {
        var timebox = TimeSpan.FromMilliseconds(150);
        var missing = new PasswordBroker(new RecordingTokens(), new RecordingUsers(null), NoServices, timebox);
        var watch = Stopwatch.StartNew();
        Assert.Equal(PasswordBroker.InvalidUser, await missing.SendResetLinkAsync(Creds(("email", "nobody@laravel.com"))));
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(140), watch.Elapsed.ToString());

        var throttled = new PasswordBroker(new RecordingTokens { Recent = true }, new RecordingUsers(new ResettableUser()), NoServices, timebox);
        watch.Restart();
        Assert.Equal(PasswordBroker.ResetThrottled, await throttled.SendResetLinkAsync(Creds(("email", "taylor@laravel.com"))));
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(140), watch.Elapsed.ToString());

        var badToken = new PasswordBroker(new RecordingTokens { Exists = false }, new RecordingUsers(new ResettableUser()), NoServices, timebox);
        watch.Restart();
        Assert.Equal(PasswordBroker.InvalidToken, await badToken.ResetAsync(Creds(("email", "taylor@laravel.com"), ("token", "x")), static (_, _) => ValueTask.CompletedTask));
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(140), watch.Elapsed.ToString());

        var good = new PasswordBroker(new RecordingTokens { Exists = true }, new RecordingUsers(new ResettableUser()), NoServices, TimeSpan.FromSeconds(5));
        watch.Restart();
        Assert.Equal(PasswordBroker.PasswordReset, await good.ResetAsync(Creds(("email", "taylor@laravel.com"), ("token", "x")), static (_, _) => ValueTask.CompletedTask));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task CreateToken_DeleteToken_and_TokenExists_go_to_the_repository()
    {
        var user = new ResettableUser();
        var tokens = new RecordingTokens { Exists = true };
        var broker = Broker(tokens, new RecordingUsers(user));
        Assert.Equal("token", await broker.CreateTokenAsync(user));
        Assert.True(await broker.TokenExistsAsync(user, "abc"));
        await broker.DeleteTokenAsync(user);
        Assert.Equal(["create:taylor@laravel.com", "exists:taylor@laravel.com:abc", "delete:taylor@laravel.com"], tokens.Calls);
        Assert.Same(tokens, broker.Repository);
    }

    [Fact]
    public async Task Without_a_mail_package_the_default_notification_names_the_fix()
    {
        var user = new M17Account { Id = 1, Email = "ada@example.com" };
        var broker = new PasswordBroker(new RecordingTokens(), new RecordingUsers(user), NoServices, TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await broker.SendResetLinkAsync(Creds(("email", "ada@example.com"))));
        Assert.Contains("AddNotifications", error.Message);
    }

    // config/auth.php: the manager builds the brokers of auth.passwords; an unknown one throws Laravel's message.
    [Fact]
    public void The_manager_builds_the_configured_brokers_and_rejects_unknown_ones()
    {
        var users = new M17AccountProvider(Hasher);
        var services = new ServiceCollection();
        services.AddCache();
        services.AddHashing(o => o.BcryptRounds = 4);
        services.AddAppKey(AuthTestApp.AppKeyValue);
        services.AddAuth(o =>
        {
            o.Provider("users", _ => users).SessionGuard("web");
            o.Passwords("users", expire: 30, throttle: 0, configure: b => b with { Driver = "cache" });
            o.Passwords("admins", configure: b => b with { Driver = "cache" });
        });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<PasswordBrokerManager>();
        Assert.Equal("users", manager.DefaultDriver);
        var broker = manager.Broker();
        Assert.Same(broker, manager.Broker("users"));
        var repository = Assert.IsType<CacheTokenRepository>(broker.Repository);
        Assert.Equal(30 * 60, repository.Expires);
        Assert.Equal(0, repository.Throttle);
        Assert.NotSame(broker, manager.Broker("admins"));
        var error = Assert.Throws<ArgumentException>(() => manager.Broker("nope"));
        Assert.Equal("Password resetter [nope] is not defined.", error.Message);
        manager.DefaultDriver = "admins";
        Assert.Same(manager.Broker("admins"), manager.Broker());
    }

    [Fact]
    public void A_broker_over_an_unknown_provider_or_driver_fails_the_options_check()
    {
        var problems = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAuth(o =>
        {
            o.Provider("users", _ => new M17AccountProvider(Hasher)).SessionGuard("web");
            o.Passwords("users", provider: "admins");
        }));
        Assert.Contains("admins", problems.Message);
        var driver = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAuth(o =>
        {
            o.Provider("users", _ => new M17AccountProvider(Hasher)).SessionGuard("web");
            o.Passwords("users", configure: b => b with { Driver = "redis" });
        }));
        Assert.Contains("redis", driver.Message);
    }
}
