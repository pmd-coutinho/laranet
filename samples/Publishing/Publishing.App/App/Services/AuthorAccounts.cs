using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using Npgsql;
using Publishing.App.App.Models;
using Publishing.Data;

namespace Publishing.App.App.Services;

/// <summary>
/// M17 phase 2: the user provider over the <c>authors</c> table (Laravel's <c>EloquentUserProvider</c> for
/// <c>App\Models\User</c>), used when the app has PostgreSQL. Without a database the app keeps
/// <see cref="SessionAuthors"/>. Emails match case-insensitively after trimming, as the sign-in always did; new
/// addresses are stored in lower case (the <c>lowercase</c> rule of the forms).
/// </summary>
/// <remarks>
/// It serves <see cref="AuthenticatedAuthor"/>, the user every page reads, and loads each one as an
/// <see cref="AuthorAccount"/>. A plain <see cref="AuthenticatedAuthor"/> (a test's <c>ActingAs</c>) still has an
/// identifier; it has no password or remember token, and cannot be saved.
/// </remarks>
public sealed class AuthorAccounts(IHasher hasher, NpgsqlDataSource dataSource) : UserProvider<AuthenticatedAuthor>(hasher)
{
    private const string Columns = "id, name, email, password, remember_token, email_verified_at";

    public override async ValueTask<AuthenticatedAuthor?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
    {
        if (!int.TryParse(identifier, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM authors WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = id });
        return await ReadOneAsync(command, ct).ConfigureAwait(false);
    }

    public override async ValueTask<AuthenticatedAuthor?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        if (!credentials.TryGetValue("email", out var email) || email is null)
            return null;
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM authors WHERE lower(email) = lower($1) ORDER BY id LIMIT 1");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = email.Trim() });
        return await ReadOneAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Registers an author (<c>User::create</c>) with an already hashed password; unverified.</summary>
    public async ValueTask<AuthorAccount> CreateAsync(string name, string email, string passwordHash, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"INSERT INTO authors (name, email, password) VALUES ($1, $2, $3) RETURNING {Columns}");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = email });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = passwordHash });
        return await ReadOneAsync(command, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The author was not created.");
    }

    /// <summary>Deletes the author and their posts (<c>$user-&gt;delete()</c>; the posts' events and notifications cascade).</summary>
    public async ValueTask DeleteAsync(AuthorAccount account, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var sql in new[] { "DELETE FROM posts WHERE author_id = $1", "DELETE FROM authors WHERE id = $1" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = account.Id });
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Eloquent's <c>save()</c>: the name, email and account columns.</summary>
    protected override async ValueTask SaveAsync(AuthenticatedAuthor author, CancellationToken ct)
    {
        var user = Account(author);
        await using var command = dataSource.CreateCommand(
            "UPDATE authors SET name = $2, email = $3, password = $4, remember_token = $5, email_verified_at = $6 WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = user.Id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = user.NewName });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = user.NewEmail });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)user.PasswordHash ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)user.RememberToken ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)user.EmailVerifiedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override string GetAuthIdentifier(AuthenticatedAuthor user) => user.IdText;

    public override string? GetAuthPassword(AuthenticatedAuthor user) => (user as AuthorAccount)?.PasswordHash;

    public override void SetAuthPassword(AuthenticatedAuthor user, string hash) => Account(user).PasswordHash = hash;

    public override string? GetRememberToken(AuthenticatedAuthor user) => (user as AuthorAccount)?.RememberToken;

    public override void SetRememberToken(AuthenticatedAuthor user, string? token) => Account(user).RememberToken = token;

    private static AuthorAccount Account(AuthenticatedAuthor user)
        => user as AuthorAccount ?? throw new InvalidOperationException($"Author {user.IdText} was not loaded by this provider, so it has no account columns.");

    private static async ValueTask<AuthorAccount?> ReadOneAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        return new AuthorAccount(reader.GetInt32(0), reader.GetString(1), reader.GetString(2))
        {
            PasswordHash = reader.IsDBNull(3) ? null : reader.GetString(3),
            RememberToken = reader.IsDBNull(4) ? null : reader.GetString(4),
            EmailVerifiedAt = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        };
    }
}
