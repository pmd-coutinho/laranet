using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Support;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>CanResetPassword</c> contract and trait: a user whose password can be reset by mail. Implement
/// <see cref="GetEmailForPasswordReset"/> (Laravel's trait returns <c>$this-&gt;email</c>). Sending the mail defaults to
/// the <c>ResetPassword</c> notification of LaraNet.Mail; implement <see cref="SendPasswordResetNotificationAsync"/> on
/// the user to send something else, as a Laravel model overrides <c>sendPasswordResetNotification</c>.
/// </summary>
public interface ICanResetPassword
{
    /// <summary><c>getEmailForPasswordReset()</c>: the address the token belongs to (the token table's <c>email</c>).</summary>
    string GetEmailForPasswordReset();

    /// <summary><c>sendPasswordResetNotification($token)</c>: by default the <c>ResetPassword</c> notification.</summary>
    ValueTask SendPasswordResetNotificationAsync(string token, IServiceProvider services, CancellationToken ct = default)
        => AuthNotifications.Sender(services).SendPasswordResetAsync(this, token, ct);
}

/// <summary>
/// Sends the framework's authentication mails: <c>ResetPassword</c> and <c>VerifyEmail</c>. LaraNet.Mail registers
/// one with <c>services.AddNotifications()</c>; Core has no mail of its own.
/// </summary>
public interface IAuthNotificationSender
{
    /// <summary><c>$user-&gt;notify(new ResetPassword($token))</c>.</summary>
    ValueTask SendPasswordResetAsync(ICanResetPassword user, string token, CancellationToken ct = default);

    /// <summary><c>$user-&gt;notify(new VerifyEmail)</c>.</summary>
    ValueTask SendEmailVerificationAsync(IMustVerifyEmail user, CancellationToken ct = default);
}

/// <summary>Finds the registered <see cref="IAuthNotificationSender"/>.</summary>
public static class AuthNotifications
{
    /// <summary>The registered sender, or an exception that names the fix.</summary>
    public static IAuthNotificationSender Sender(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<IAuthNotificationSender>()
            ?? throw new InvalidOperationException(
                "Password reset and verification mails need LaraNet.Mail's notifications: call services.AddMail(...) and services.AddNotifications(), " +
                "or implement SendPasswordResetNotificationAsync / SendEmailVerificationNotificationAsync on the user.");
    }
}

/// <summary>Laravel's <c>TokenRepositoryInterface</c>: where password reset tokens are kept.</summary>
public interface ITokenRepository
{
    /// <summary><c>create($user)</c>: deletes the user's token, makes a new one, stores its hash and returns it.</summary>
    ValueTask<string> CreateAsync(ICanResetPassword user, CancellationToken ct = default);

    /// <summary><c>exists($user, $token)</c>: the user has this token and it has not expired.</summary>
    ValueTask<bool> ExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default);

    /// <summary><c>recentlyCreatedToken($user)</c>: the user's token is younger than the throttle.</summary>
    ValueTask<bool> RecentlyCreatedTokenAsync(ICanResetPassword user, CancellationToken ct = default);

    /// <summary><c>delete($user)</c>.</summary>
    ValueTask DeleteAsync(ICanResetPassword user, CancellationToken ct = default);

    /// <summary><c>deleteExpired()</c>: Laravel's <c>auth:clear-resets</c>.</summary>
    ValueTask DeleteExpiredAsync(CancellationToken ct = default);

    /// <summary>
    /// Not in Laravel: checks the token as <see cref="ExistsAsync"/> does and, when it is valid, spends it, in one step,
    /// so that of several concurrent resets with one token only one gets <see langword="true"/>.
    /// <see cref="PasswordBroker.ResetAsync"/> calls this instead of <see cref="ExistsAsync"/>. Both built-in
    /// repositories spend the token atomically. This default only checks it, so a repository that does not override
    /// it keeps Laravel's behaviour: the broker deletes the token after the reset callback.
    /// </summary>
    ValueTask<bool> ConsumeAsync(ICanResetPassword user, string token, CancellationToken ct = default) => ExistsAsync(user, token, ct);
}

/// <summary>The token both repositories make: <c>hash_hmac('sha256', Str::random(40), $hashKey)</c>, 64 hexadecimal digits.</summary>
public static class PasswordResetTokens
{
    /// <summary>
    /// Laravel's <c>PasswordBrokerManager</c> key: <c>app.key</c>, base64-decoded when it starts with <c>base64:</c>,
    /// else its UTF-8 bytes.
    /// </summary>
    public static byte[] HashKey(string appKey)
    {
        ArgumentNullException.ThrowIfNull(appKey);
        return appKey.StartsWith("base64:", StringComparison.Ordinal)
            ? Convert.FromBase64String(appKey[7..])
            : Encoding.UTF8.GetBytes(appKey);
    }

    /// <summary><c>createNewToken()</c>.</summary>
    public static string NewToken(byte[] hashKey) => TokenFor(hashKey, Str.Random(40));

    /// <summary><c>hash_hmac('sha256', $random, $hashKey)</c>, the token for a given random string (conformance tests).</summary>
    internal static string TokenFor(byte[] hashKey, string random)
        => Convert.ToHexStringLower(HMACSHA256.HashData(hashKey, Encoding.UTF8.GetBytes(random)));

    /// <summary>Carbon's <c>toDateTimeString()</c> (<c>Y-m-d H:i:s</c>), how Laravel writes <c>created_at</c>.</summary>
    internal static string Format(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary><c>Carbon::parse($createdAt)-&gt;addSeconds($expires)-&gt;isPast()</c>.</summary>
    internal static bool Expired(DateTime createdAt, int expiresSeconds, DateTime now) => createdAt.AddSeconds(expiresSeconds) < now;

    /// <summary><c>Carbon::parse($createdAt)-&gt;addSeconds($throttle)-&gt;isFuture()</c>, never when the throttle is 0.</summary>
    internal static bool RecentlyCreated(DateTime createdAt, int throttleSeconds, DateTime now)
        => throttleSeconds > 0 && createdAt.AddSeconds(throttleSeconds) > now;

    /// <summary>The current time to the second, as Laravel's query builder writes a Carbon (<c>Y-m-d H:i:s</c>).</summary>
    internal static DateTime Now(TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);
    }
}

/// <summary>
/// Laravel's <c>DatabaseTokenRepository</c> on a <see cref="DbDataSource"/>, with PostgreSQL SQL: one row per email in
/// the <c>password_reset_tokens</c> table, the token stored as a <see cref="IHasher"/> hash (bcrypt by default), and
/// <c>created_at</c> to the second. Laravel and LaraNet can share the table: each accepts the other's tokens when they
/// share <c>APP_KEY</c>'s hasher settings. <c>email</c> must be the table's primary key or unique, as in Laravel's
/// migration: a new token is an upsert on it.
/// </summary>
public sealed class DatabaseTokenRepository : ITokenRepository
{
    /// <summary>Laravel 12's migration for the table (<c>0001_01_01_000000_create_users_table.php</c>) on PostgreSQL.</summary>
    public const string CreateTableSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            email varchar(255) NOT NULL PRIMARY KEY,
            token varchar(255) NOT NULL,
            created_at timestamp(0) without time zone NULL
        )
        """;

    private readonly DbDataSource _dataSource;
    private readonly IHasher _hasher;
    private readonly byte[] _hashKey;
    private readonly TimeProvider _time;
    private readonly string _delete;
    private readonly string _insert;
    private readonly string _first;
    private readonly string _consume;
    private readonly string _deleteExpired;

    public DatabaseTokenRepository(DbDataSource dataSource, IHasher hasher, string table, byte[] hashKey, int expires = 3600, int throttle = 60, TimeProvider? time = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _hashKey = hashKey ?? throw new ArgumentNullException(nameof(hashKey));
        Table = SqlName(table);
        Expires = expires;
        Throttle = throttle;
        _time = time ?? TimeProvider.System;
        _delete = $"DELETE FROM {Table} WHERE email = @email";
        _insert = $"INSERT INTO {Table} (email, token, created_at) VALUES (@email, @token, @created_at) "
                  + "ON CONFLICT (email) DO UPDATE SET token = EXCLUDED.token, created_at = EXCLUDED.created_at";
        _first = $"SELECT token, created_at FROM {Table} WHERE email = @email LIMIT 1";
        _consume = $"DELETE FROM {Table} WHERE email = @email AND token = @token";
        _deleteExpired = $"DELETE FROM {Table} WHERE created_at < @expired_at";
    }

    /// <summary>The table, <c>password_reset_tokens</c> by default.</summary>
    public string Table { get; }

    /// <summary>How long a token lives, in seconds (<c>expire</c> minutes times 60).</summary>
    public int Expires { get; }

    /// <summary>The seconds before a user may ask for another token (<c>throttle</c>).</summary>
    public int Throttle { get; }

    /// <summary>The hasher that stores and checks tokens (<c>getHasher()</c>).</summary>
    public IHasher Hasher => _hasher;

    /// <summary>Creates the table when it does not exist.</summary>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(string.Format(CultureInfo.InvariantCulture, CreateTableSqlFormat, Table));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<string> CreateAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var email = user.GetEmailForPasswordReset();
        // Laravel deletes the row and inserts a new one; one upsert does the same without the window in which two
        // concurrent requests both insert and one fails on the primary key. The last writer's token is the valid one.
        var token = CreateNewToken();
        await using var command = _dataSource.CreateCommand(_insert);
        Add(command, "email", email);
        Add(command, "token", _hasher.Make(token));
        Add(command, "created_at", PasswordResetTokens.Now(_time));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return token;
    }

    public async ValueTask<bool> ExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        return await ValidRowAsync(user.GetEmailForPasswordReset(), token, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// <see cref="ExistsAsync"/>, then deletes the row only if it still holds the hash that was checked. The deleted
    /// row count decides which concurrent reset wins.
    /// </summary>
    public async ValueTask<bool> ConsumeAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var email = user.GetEmailForPasswordReset();
        if (await ValidRowAsync(email, token, ct).ConfigureAwait(false) is not { } hash)
            return false;
        await using var command = _dataSource.CreateCommand(_consume);
        Add(command, "email", email);
        Add(command, "token", hash);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    // The stored hash when the row exists, has not expired and matches the token. A NULL created_at counts as expired
    // (Laravel parses it as now, so its token never expires); only a row written by hand can have one.
    private async ValueTask<string?> ValidRowAsync(string email, string? token, CancellationToken ct)
    {
        var record = await FirstAsync(email, ct).ConfigureAwait(false);
        return record is { } r
               && !(r.CreatedAt is not { } created || PasswordResetTokens.Expired(created, Expires, PasswordResetTokens.Now(_time)))
               && token is not null && _hasher.Check(token, r.Token)
            ? r.Token
            : null;
    }

    public async ValueTask<bool> RecentlyCreatedTokenAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var record = await FirstAsync(user.GetEmailForPasswordReset(), ct).ConfigureAwait(false);
        return record is { CreatedAt: { } created } && PasswordResetTokens.RecentlyCreated(created, Throttle, PasswordResetTokens.Now(_time));
    }

    public ValueTask DeleteAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        return DeleteExistingAsync(user.GetEmailForPasswordReset(), ct);
    }

    public async ValueTask DeleteExpiredAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(_deleteExpired);
        Add(command, "expired_at", PasswordResetTokens.Now(_time).AddSeconds(-Expires));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary><c>createNewToken()</c>.</summary>
    public string CreateNewToken() => PasswordResetTokens.NewToken(_hashKey);

    private async ValueTask DeleteExistingAsync(string email, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(_delete);
        Add(command, "email", email);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask<(string Token, DateTime? CreatedAt)?> FirstAsync(string email, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(_first);
        Add(command, "email", email);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var token = reader.GetString(0);
        DateTime? created = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
        return (token, created);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string SqlName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var part in name.Split('.'))
        {
            if (part.Length == 0 || !(char.IsAsciiLetter(part[0]) || part[0] == '_') || !part.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new ArgumentException($"'{name}' is not a valid table name.", nameof(name));
        }
        return name;
    }
}

/// <summary>
/// Laravel's <c>DatabaseTokenRepository</c> over any <see cref="DbConnection"/> factory (SQLite and other non-Npgsql
/// ADO.NET providers): one row per email in <c>password_reset_tokens</c>, the token stored as an <see cref="IHasher"/>
/// hash, and <c>created_at</c> stored as UTC <c>yyyy-MM-dd HH:mm:ss</c> text.
/// </summary>
public sealed class SqliteTokenRepository : ITokenRepository
{
    /// <summary>SQLite migration DDL matching Laravel's <c>password_reset_tokens</c> table.</summary>
    public const string CreateTableSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            email TEXT NOT NULL PRIMARY KEY,
            token TEXT NOT NULL,
            created_at TEXT NULL
        )
        """;

    private readonly Func<DbConnection> _connectionFactory;
    private readonly IHasher _hasher;
    private readonly byte[] _hashKey;
    private readonly TimeProvider _time;
    private readonly string _delete;
    private readonly string _insert;
    private readonly string _first;
    private readonly string _consume;
    private readonly string _deleteExpired;

    public SqliteTokenRepository(Func<DbConnection> connectionFactory, IHasher hasher, string table, byte[] hashKey, int expires = 3600, int throttle = 60, TimeProvider? time = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _hashKey = hashKey ?? throw new ArgumentNullException(nameof(hashKey));
        Table = SqlName(table);
        Expires = expires;
        Throttle = throttle;
        _time = time ?? TimeProvider.System;
        _delete = $"DELETE FROM {Table} WHERE email = @email";
        _insert = $"INSERT INTO {Table} (email, token, created_at) VALUES (@email, @token, @created_at) "
                  + "ON CONFLICT (email) DO UPDATE SET token = excluded.token, created_at = excluded.created_at";
        _first = $"SELECT token, created_at FROM {Table} WHERE email = @email LIMIT 1";
        _consume = $"DELETE FROM {Table} WHERE email = @email AND token = @token";
        _deleteExpired = $"DELETE FROM {Table} WHERE created_at < @expired_at";
    }

    /// <summary>The table, <c>password_reset_tokens</c> by default.</summary>
    public string Table { get; }

    /// <summary>How long a token lives, in seconds (<c>expire</c> minutes times 60).</summary>
    public int Expires { get; }

    /// <summary>The seconds before a user may ask for another token (<c>throttle</c>).</summary>
    public int Throttle { get; }

    /// <summary>The hasher that stores and checks tokens.</summary>
    public IHasher Hasher => _hasher;

    /// <summary>Creates the table when it does not exist.</summary>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = string.Format(CultureInfo.InvariantCulture, CreateTableSqlFormat, Table);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<string> CreateAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var email = user.GetEmailForPasswordReset();
        var token = PasswordResetTokens.NewToken(_hashKey);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _insert;
        Add(command, "email", email);
        Add(command, "token", _hasher.Make(token));
        Add(command, "created_at", PasswordResetTokens.Format(PasswordResetTokens.Now(_time)));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return token;
    }

    public async ValueTask<bool> ExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        return await ValidRowAsync(user.GetEmailForPasswordReset(), token, ct).ConfigureAwait(false) is not null;
    }

    public async ValueTask<bool> ConsumeAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var email = user.GetEmailForPasswordReset();
        if (await ValidRowAsync(email, token, ct).ConfigureAwait(false) is not { } hash)
            return false;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _consume;
        Add(command, "email", email);
        Add(command, "token", hash);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private async ValueTask<string?> ValidRowAsync(string email, string? token, CancellationToken ct)
    {
        var record = await FirstAsync(email, ct).ConfigureAwait(false);
        return record is { } r
               && !(r.CreatedAt is not { } created || PasswordResetTokens.Expired(created, Expires, PasswordResetTokens.Now(_time)))
               && token is not null && _hasher.Check(token, r.Token)
            ? r.Token
            : null;
    }

    public async ValueTask<bool> RecentlyCreatedTokenAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var record = await FirstAsync(user.GetEmailForPasswordReset(), ct).ConfigureAwait(false);
        return record is { CreatedAt: { } created } && PasswordResetTokens.RecentlyCreated(created, Throttle, PasswordResetTokens.Now(_time));
    }

    public async ValueTask DeleteAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _delete;
        Add(command, "email", user.GetEmailForPasswordReset());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DeleteExpiredAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _deleteExpired;
        Add(command, "expired_at", PasswordResetTokens.Format(PasswordResetTokens.Now(_time).AddSeconds(-Expires)));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = _connectionFactory() ?? throw new InvalidOperationException("The token repository connection factory returned null.");
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private async ValueTask<(string Token, DateTime? CreatedAt)?> FirstAsync(string email, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _first;
        Add(command, "email", email);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var token = reader.GetString(0);
        DateTime? created = reader.IsDBNull(1) ? null : ParseCreatedAt(reader.GetValue(1));
        return (token, created);
    }

    private static DateTime? ParseCreatedAt(object value) => value switch
    {
        DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),
        DateTimeOffset dto => DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified),
        string s when DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact) => exact,
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso) => DateTime.SpecifyKind(iso.UtcDateTime, DateTimeKind.Unspecified),
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var any) => DateTime.SpecifyKind(any, DateTimeKind.Unspecified),
        _ => null,
    };

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string SqlName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var part in name.Split('.'))
        {
            if (part.Length == 0 || !(char.IsAsciiLetter(part[0]) || part[0] == '_') || !part.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new ArgumentException($"'{name}' is not a valid table name.", nameof(name));
        }
        return name;
    }
}

/// <summary>
/// Laravel's <c>CacheTokenRepository</c> (<c>'driver' =&gt; 'cache'</c>): the token's hash and creation time under
/// <c>sha256(email)</c> in an M13 cache store, for <c>expire</c> seconds.
/// </summary>
public sealed class CacheTokenRepository(CacheRepository cache, IHasher hasher, byte[] hashKey, int expires = 3600, int throttle = 60, TimeProvider? time = null) : ITokenRepository
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public int Expires => expires;

    public int Throttle => throttle;

    public async ValueTask<string> CreateAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        await DeleteAsync(user, ct).ConfigureAwait(false);
        var token = PasswordResetTokens.NewToken(hashKey);
        string[] record = [hasher.Make(token), PasswordResetTokens.Format(PasswordResetTokens.Now(_time))];
        await cache.PutAsync(CacheKey(user), record, Ttl.FromSeconds(expires), ct).ConfigureAwait(false);
        return token;
    }

    public async ValueTask<bool> ExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        var record = await cache.GetAsync<string[]>(CacheKey(user), ct).ConfigureAwait(false);
        return record is [{ Length: > 0 } hash, var createdAt]
               && Parse(createdAt) is { } created
               && !PasswordResetTokens.Expired(created, expires, PasswordResetTokens.Now(_time))
               && token is not null && hasher.Check(token, hash);
    }

    /// <summary>
    /// <see cref="ExistsAsync"/>, then claims the token with an atomic <c>add</c> of a marker keyed by its stored hash,
    /// and forgets the entry. Only the request whose <c>add</c> succeeds wins.
    /// </summary>
    public async ValueTask<bool> ConsumeAsync(ICanResetPassword user, string token, CancellationToken ct = default)
    {
        var key = CacheKey(user);
        var record = await cache.GetAsync<string[]>(key, ct).ConfigureAwait(false);
        if (record is not [{ Length: > 0 } hash, var createdAt]
            || Parse(createdAt) is not { } created
            || PasswordResetTokens.Expired(created, expires, PasswordResetTokens.Now(_time))
            || token is null || !hasher.Check(token, hash))
            return false;
        var spent = key + ":spent:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash)));
        if (!await cache.AddAsync(spent, 1, Ttl.FromSeconds(Math.Max(expires, 1)), ct).ConfigureAwait(false))
            return false;
        await cache.ForgetAsync(key, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> RecentlyCreatedTokenAsync(ICanResetPassword user, CancellationToken ct = default)
    {
        var record = await cache.GetAsync<string[]>(CacheKey(user), ct).ConfigureAwait(false);
        return record is [{ Length: > 0 }, var createdAt]
               && Parse(createdAt) is { } created
               && PasswordResetTokens.RecentlyCreated(created, throttle, PasswordResetTokens.Now(_time));
    }

    public async ValueTask DeleteAsync(ICanResetPassword user, CancellationToken ct = default)
        => await cache.ForgetAsync(CacheKey(user), ct).ConfigureAwait(false);

    /// <summary>Nothing to do: the cache entry expires with the token.</summary>
    public ValueTask DeleteExpiredAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    /// <summary><c>cacheKey($user)</c>: <c>hash('sha256', $email)</c>.</summary>
    public static string CacheKey(ICanResetPassword user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.GetEmailForPasswordReset())));
    }

    private static DateTime? Parse(string? value)
        => DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
}

/// <summary>
/// Laravel's <c>PasswordBroker</c>: sends reset links and resets passwords. The status strings are Laravel's
/// translation keys; show them with <c>request.Trans(status)</c>. Like Laravel's, both operations take at least
/// <see cref="AuthOptions.TimeboxDuration"/>; a successful reset returns as soon as it is done.
/// </summary>
public sealed class PasswordBroker
{
    /// <summary><c>RESET_LINK_SENT</c>.</summary>
    public const string ResetLinkSent = "passwords.sent";

    /// <summary><c>PASSWORD_RESET</c>.</summary>
    public const string PasswordReset = "passwords.reset";

    /// <summary><c>INVALID_USER</c>.</summary>
    public const string InvalidUser = "passwords.user";

    /// <summary><c>INVALID_TOKEN</c>.</summary>
    public const string InvalidToken = "passwords.token";

    /// <summary><c>RESET_THROTTLED</c>.</summary>
    public const string ResetThrottled = "passwords.throttled";

    private readonly IUserProvider _users;
    private readonly IServiceProvider? _services;
    private readonly TimeSpan _timebox;
    private readonly TimeProvider _time;

    public PasswordBroker(ITokenRepository tokens, IUserProvider users, IServiceProvider? services = null, TimeSpan? timeboxDuration = null, TimeProvider? time = null)
    {
        Repository = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _services = services;
        _timebox = timeboxDuration ?? TimeSpan.FromMilliseconds(200);
        _time = time ?? TimeProvider.System;
    }

    /// <summary><c>getRepository()</c>.</summary>
    public ITokenRepository Repository { get; }

    /// <summary>
    /// <c>sendResetLink($credentials, $callback)</c>: <see cref="InvalidUser"/> when no user matches,
    /// <see cref="ResetThrottled"/> when the user's token is younger than the throttle, otherwise a new token is made
    /// and mailed (or given to <paramref name="callback"/>, whose non-null result is returned) and
    /// <see cref="ResetLinkSent"/> is returned. Dispatches <see cref="PasswordResetLinkSent"/> after the mail.
    /// </summary>
    public ValueTask<string> SendResetLinkAsync(IReadOnlyDictionary<string, string?> credentials, Func<ICanResetPassword, string, ValueTask<string?>>? callback = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        return Timebox.CallAsync<string>(async _ =>
        {
            var user = await GetUserAsync(credentials, ct).ConfigureAwait(false);
            if (user is null)
                return InvalidUser;
            if (await Repository.RecentlyCreatedTokenAsync(user, ct).ConfigureAwait(false))
                return ResetThrottled;
            var token = await Repository.CreateAsync(user, ct).ConfigureAwait(false);
            if (callback is not null)
                return await callback(user, token).ConfigureAwait(false) ?? ResetLinkSent;
            await user.SendPasswordResetNotificationAsync(token, Services, ct).ConfigureAwait(false);
            await AuthEventDispatch.DispatchAsync(_services, new PasswordResetLinkSent(user), ct).ConfigureAwait(false);
            return ResetLinkSent;
        }, _timebox, _time, ct);
    }

    /// <summary>
    /// <c>reset($credentials, $callback)</c>: checks the user and the token, then calls <paramref name="callback"/>
    /// with the user and <c>credentials["password"]</c> (store the new hash there, as Breeze does), deletes the token
    /// and returns <see cref="PasswordReset"/>; otherwise <see cref="InvalidUser"/> or <see cref="InvalidToken"/>.
    /// </summary>
    public ValueTask<string> ResetAsync(IReadOnlyDictionary<string, string?> credentials, Func<ICanResetPassword, string, ValueTask> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(callback);
        return Timebox.CallAsync<string>(async timebox =>
        {
            var (user, status) = await ValidateResetAsync(credentials, ct).ConfigureAwait(false);
            if (user is null)
                return status!;
            await callback(user, credentials.TryGetValue("password", out var password) ? password ?? string.Empty : string.Empty).ConfigureAwait(false);
            await Repository.DeleteAsync(user, ct).ConfigureAwait(false);
            timebox.ReturnEarly();
            return PasswordReset;
        }, _timebox, _time, ct);
    }

    /// <summary>
    /// <c>getUser($credentials)</c>: the provider's <c>retrieveByCredentials</c> without <c>token</c> (and, as every
    /// provider does, without keys containing <c>password</c>). A user that is not <see cref="ICanResetPassword"/>
    /// throws Laravel's <c>User must implement CanResetPassword interface.</c>
    /// </summary>
    public async ValueTask<ICanResetPassword?> GetUserAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var lookup = credentials.Where(static pair => pair.Key != "token").ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        var user = await _users.RetrieveByCredentialsAsync(lookup, ct).ConfigureAwait(false);
        if (user is not null && user is not ICanResetPassword)
            throw new InvalidOperationException("User must implement CanResetPassword interface.");
        return user as ICanResetPassword;
    }

    /// <summary><c>createToken($user)</c>.</summary>
    public ValueTask<string> CreateTokenAsync(ICanResetPassword user, CancellationToken ct = default) => Repository.CreateAsync(user, ct);

    /// <summary><c>deleteToken($user)</c>.</summary>
    public ValueTask DeleteTokenAsync(ICanResetPassword user, CancellationToken ct = default) => Repository.DeleteAsync(user, ct);

    /// <summary><c>tokenExists($user, $token)</c>.</summary>
    public ValueTask<bool> TokenExistsAsync(ICanResetPassword user, string token, CancellationToken ct = default) => Repository.ExistsAsync(user, token, ct);

    private async ValueTask<(ICanResetPassword? User, string? Status)> ValidateResetAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct)
    {
        var user = await GetUserAsync(credentials, ct).ConfigureAwait(false);
        if (user is null)
            return (null, InvalidUser);
        // LaraNet spends the token here, before the callback, so a token resets the password once even under
        // concurrent requests; Laravel checks it (exists) and deletes it after the callback.
        if (!credentials.TryGetValue("token", out var token) || token is null || !await Repository.ConsumeAsync(user, token, ct).ConfigureAwait(false))
            return (null, InvalidToken);
        return (user, null);
    }

    private IServiceProvider Services => _services
        ?? throw new InvalidOperationException("This PasswordBroker has no services to send the notification with: create it through PasswordBrokerManager, or pass a callback.");
}

/// <summary>
/// Laravel's <c>PasswordBrokerManager</c> (the <c>Password</c> facade): the brokers of <c>auth.passwords</c>, built
/// once per request scope. <c>request.Passwords()</c> returns it.
/// </summary>
public sealed class PasswordBrokerManager(IServiceProvider services)
{
    private readonly Dictionary<string, PasswordBroker> _brokers = new(StringComparer.Ordinal);
    private string? _default;

    /// <summary><c>getDefaultDriver()</c> / <c>setDefaultDriver()</c>: <c>auth.defaults.passwords</c>.</summary>
    public string DefaultDriver
    {
        get => _default ?? Options.DefaultPasswords;
        set => _default = value;
    }

    /// <summary><c>broker($name)</c>: Laravel's <c>Password resetter [x] is not defined.</c> for an unknown name.</summary>
    public PasswordBroker Broker(string? name = null)
    {
        name ??= DefaultDriver;
        if (_brokers.TryGetValue(name, out var broker))
            return broker;
        if (!Options.PasswordBrokers.TryGetValue(name, out var definition))
            throw new ArgumentException($"Password resetter [{name}] is not defined."); // Laravel's message, without "(Parameter ...)"
        var provider = Options.ProviderFactory(definition.Provider)?.Invoke(services)
            ?? throw new InvalidOperationException($"Authentication user provider [{definition.Provider}] is not defined.");
        broker = new PasswordBroker(CreateTokenRepository(definition), provider, services, Options.TimeboxDuration, services.GetService<TimeProvider>());
        _brokers[name] = broker;
        return broker;
    }

    // The default broker's methods (Laravel's __call).

    /// <inheritdoc cref="PasswordBroker.SendResetLinkAsync"/>
    public ValueTask<string> SendResetLinkAsync(IReadOnlyDictionary<string, string?> credentials, Func<ICanResetPassword, string, ValueTask<string?>>? callback = null, CancellationToken ct = default)
        => Broker().SendResetLinkAsync(credentials, callback, ct);

    /// <inheritdoc cref="PasswordBroker.ResetAsync"/>
    public ValueTask<string> ResetAsync(IReadOnlyDictionary<string, string?> credentials, Func<ICanResetPassword, string, ValueTask> callback, CancellationToken ct = default)
        => Broker().ResetAsync(credentials, callback, ct);

    /// <summary><c>createTokenRepository($config)</c>.</summary>
    private ITokenRepository CreateTokenRepository(PasswordBrokerDefinition definition)
    {
        var hashKey = PasswordResetTokens.HashKey(services.GetRequiredService<AppKey>().Current);
        var hasher = services.GetRequiredService<IHasher>();
        var time = services.GetService<TimeProvider>();
        var expires = definition.Expire * 60;
        if (definition.Driver == "cache")
        {
            var cache = services.GetService<CacheManager>()
                ?? throw new InvalidOperationException("The cache password broker needs M13's cache: services.AddCache(...).");
            return new CacheTokenRepository(cache.Store(definition.Store), hasher, hashKey, expires, definition.Throttle, time);
        }
        if (definition.ConnectionFactory is { } connectionFactory)
            return new SqliteTokenRepository(() => connectionFactory(services), hasher, definition.Table, hashKey, expires, definition.Throttle, time);
        var dataSource = definition.DataSource?.Invoke(services) ?? services.GetService<DbDataSource>()
            ?? throw new InvalidOperationException($"The password broker [{definition.Name}] needs a database: register a DbDataSource, set DataSource, or set ConnectionFactory.");
        return new DatabaseTokenRepository(dataSource, hasher, definition.Table, hashKey, expires, definition.Throttle, time);
    }

    private AuthOptions Options => services.GetRequiredService<AuthOptions>();
}

/// <summary>
/// One entry of <c>auth.passwords</c>: the user provider, the token table (or cache store), <c>expire</c> in minutes
/// and <c>throttle</c> in seconds. Laravel's skeleton sets 60 and 60.
/// </summary>
public sealed record PasswordBrokerDefinition(string Name, string Provider)
{
    /// <summary><c>driver</c>: <c>database</c> (the default) or <c>cache</c>.</summary>
    public string Driver { get; init; } = "database";

    /// <summary><c>table</c>: <c>password_reset_tokens</c>.</summary>
    public string Table { get; init; } = "password_reset_tokens";

    /// <summary><c>store</c>: the cache store of the <c>cache</c> driver (null: the default store).</summary>
    public string? Store { get; init; }

    /// <summary><c>expire</c>: minutes a token is valid. 60.</summary>
    public int Expire { get; init; } = 60;

    /// <summary><c>throttle</c>: seconds before a user may ask for another token. 60.</summary>
    public int Throttle { get; init; } = 60;

    /// <summary><c>connection</c>: the database of the <c>database</c> driver (null: the registered <see cref="DbDataSource"/>).</summary>
    public Func<IServiceProvider, DbDataSource>? DataSource { get; init; }

    /// <summary>
    /// Optional <see cref="DbConnection"/> factory for SQLite (and other ADO.NET providers without a <see cref="DbDataSource"/>).
    /// When set, <see cref="SqliteTokenRepository"/> is used instead of the PostgreSQL <see cref="DatabaseTokenRepository"/>.
    /// </summary>
    public Func<IServiceProvider, DbConnection>? ConnectionFactory { get; init; }
}

public static class PasswordRequestExtensions
{
    /// <summary>The <c>Password</c> facade for this request.</summary>
    public static PasswordBrokerManager Passwords(this Request request) => request.Services.GetRequiredService<PasswordBrokerManager>();
}

/// <summary>Dispatches an authentication event to sync and class listeners, with the request's services.</summary>
internal static class AuthEventDispatch
{
    public static async ValueTask DispatchAsync<TEvent>(IServiceProvider? services, TEvent @event, CancellationToken ct) where TEvent : class
    {
        if (services?.GetService<IEventDispatcher>() is not { } events || !events.HasListeners<TEvent>())
            return;
        if (events is EventDispatcher dispatcher)
            await dispatcher.DispatchAsync(@event, services, ct).ConfigureAwait(false);
        else
            events.Dispatch(@event);
    }
}
