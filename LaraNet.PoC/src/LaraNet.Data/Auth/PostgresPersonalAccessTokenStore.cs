using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Data.Auth;

/// <summary>
/// Sanctum's <c>personal_access_tokens</c> table in PostgreSQL. The <c>token</c> column holds the SHA-256 of the
/// token (64 hex characters, unique); the plain token exists only in <see cref="NewAccessToken"/>, shown once.
/// <c>abilities</c> is a JSON array, as in Laravel. Plain SQL on the application's <see cref="DbDataSource"/>, like
/// <see cref="PostgresSessionStore"/>, so recording <c>last_used_at</c> never flushes the request's tracked entities.
/// </summary>
public sealed class PostgresPersonalAccessTokenStore : IPersonalAccessTokenStore
{
    /// <summary>The DDL (Sanctum's migration). <c>{0}</c> is the table name.</summary>
    public const string CreateTableSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            id bigserial PRIMARY KEY,
            tokenable_type varchar(255) NOT NULL,
            tokenable_id varchar(255) NOT NULL,
            name text NOT NULL,
            token varchar(64) NOT NULL UNIQUE,
            abilities text NULL,
            last_used_at timestamptz NULL,
            expires_at timestamptz NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_{0}_tokenable ON {0} (tokenable_type, tokenable_id);
        CREATE INDEX IF NOT EXISTS ix_{0}_expires_at ON {0} (expires_at);
        """;

    private const string Columns = "id, tokenable_type, tokenable_id, name, token, abilities, last_used_at, expires_at, created_at, updated_at";
    private readonly DbDataSource _dataSource;

    /// <param name="table">Default <c>personal_access_tokens</c>. Letters, digits and underscores only.</param>
    public PostgresPersonalAccessTokenStore(DbDataSource dataSource, string table = "personal_access_tokens")
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (string.IsNullOrEmpty(table) || !table.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("The table name may contain only ASCII letters, digits and underscores.", nameof(table));
        _dataSource = dataSource;
        Table = table;
    }

    public string Table { get; }

    /// <summary>Creates the table when it does not exist. Prefer a migration in production.</summary>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(string.Format(CultureInfo.InvariantCulture, CreateTableSqlFormat, Table));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<PersonalAccessToken> CreateAsync(PersonalAccessToken token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = _dataSource.CreateCommand(
            $"INSERT INTO {Table} (tokenable_type, tokenable_id, name, token, abilities, last_used_at, expires_at, created_at, updated_at) " +
            "VALUES (@type, @id, @name, @token, @abilities, @last, @expires, @created, @updated) RETURNING id");
        Add(command, "type", token.TokenableType);
        Add(command, "id", token.TokenableId);
        Add(command, "name", token.Name);
        Add(command, "token", token.Token);
        Add(command, "abilities", AbilitiesJson(token.Abilities));
        Add(command, "last", token.LastUsedAt?.UtcDateTime);
        Add(command, "expires", token.ExpiresAt?.UtcDateTime);
        Add(command, "created", token.CreatedAt.UtcDateTime);
        Add(command, "updated", token.UpdatedAt.UtcDateTime);
        token.Id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return token;
    }

    public async ValueTask<PersonalAccessToken?> FindAsync(long id, CancellationToken ct = default)
        => (await QueryAsync($"SELECT {Columns} FROM {Table} WHERE id = @id", ct, ("id", id)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<PersonalAccessToken?> FindByHashAsync(string hash, CancellationToken ct = default)
        => (await QueryAsync($"SELECT {Columns} FROM {Table} WHERE token = @token", ct, ("token", hash)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask UpdateLastUsedAtAsync(long id, DateTimeOffset at, CancellationToken ct = default)
        => await ExecuteAsync($"UPDATE {Table} SET last_used_at = @at, updated_at = @at WHERE id = @id", ct, ("at", at.UtcDateTime), ("id", id)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PersonalAccessToken>> ForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default)
        => await QueryAsync($"SELECT {Columns} FROM {Table} WHERE tokenable_type = @type AND tokenable_id = @id ORDER BY id", ct,
            ("type", tokenableType), ("id", tokenableId)).ConfigureAwait(false);

    public async ValueTask<bool> DeleteAsync(long id, CancellationToken ct = default)
        => await ExecuteAsync($"DELETE FROM {Table} WHERE id = @id", ct, ("id", id)).ConfigureAwait(false) > 0;

    public async ValueTask<int> DeleteForTokenableAsync(string tokenableType, string tokenableId, CancellationToken ct = default)
        => await ExecuteAsync($"DELETE FROM {Table} WHERE tokenable_type = @type AND tokenable_id = @id", ct,
            ("type", tokenableType), ("id", tokenableId)).ConfigureAwait(false);

    public async ValueTask<int> PruneExpiredAsync(DateTimeOffset before, CancellationToken ct = default)
        => await ExecuteAsync($"DELETE FROM {Table} WHERE expires_at < @before", ct, ("before", before.UtcDateTime)).ConfigureAwait(false);

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = _dataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
            Add(command, name, value);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<PersonalAccessToken>> QueryAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = _dataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
            Add(command, name, value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var tokens = new List<PersonalAccessToken>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            tokens.Add(new PersonalAccessToken
            {
                Id = reader.GetInt64(0),
                TokenableType = reader.GetString(1),
                TokenableId = reader.GetString(2),
                Name = reader.GetString(3),
                Token = reader.GetString(4),
                Abilities = reader.IsDBNull(5) ? [] : ParseAbilities(reader.GetString(5)),
                LastUsedAt = reader.IsDBNull(6) ? null : Utc(reader.GetDateTime(6)),
                ExpiresAt = reader.IsDBNull(7) ? null : Utc(reader.GetDateTime(7)),
                CreatedAt = Utc(reader.GetDateTime(8)),
                UpdatedAt = Utc(reader.GetDateTime(9)),
            });
        }
        return tokens;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    internal static string AbilitiesJson(IReadOnlyList<string> abilities)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var ability in abilities)
                writer.WriteStringValue(ability);
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string[] ParseAbilities(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.String).Select(static e => e.GetString()!).ToArray()
            : [];
    }

    private static void Add(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
            parameter.DbType = name is "abilities" ? System.Data.DbType.String : System.Data.DbType.DateTime;
        command.Parameters.Add(parameter);
    }
}

public static class PostgresPersonalAccessTokenServiceCollectionExtensions
{
    /// <summary>Keeps Sanctum tokens in PostgreSQL through the registered <see cref="DbDataSource"/>. Call before or after <c>AddSanctum</c>.</summary>
    public static IServiceCollection AddPostgresPersonalAccessTokens(
        this IServiceCollection services,
        Func<IServiceProvider, DbDataSource>? dataSource = null,
        string table = "personal_access_tokens")
    {
        services.RemoveAll<IPersonalAccessTokenStore>();
        services.AddSingleton<IPersonalAccessTokenStore>(sp => new PostgresPersonalAccessTokenStore(
            dataSource?.Invoke(sp) ?? sp.GetRequiredService<DbDataSource>(), table));
        return services;
    }
}
