using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LaraNet.Notifications;

/// <summary>A row of the <c>notifications</c> table (Laravel's <c>DatabaseNotification</c> model).</summary>
public sealed record DatabaseNotification(
    string Id,
    string Type,
    string NotifiableType,
    string NotifiableId,
    JsonObject Data,
    DateTime? ReadAt,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    /// <summary><c>read()</c>.</summary>
    public bool IsRead => ReadAt is not null;

    /// <summary><c>unread()</c>.</summary>
    public bool IsUnread => ReadAt is null;
}

/// <summary>Options of the database channel's table.</summary>
public sealed class DatabaseNotificationOptions
{
    /// <summary>The table (Laravel's <c>notifications</c>).</summary>
    public string Table { get; set; } = "notifications";

    /// <summary>
    /// The SQL type of <c>notifiable_id</c>: <c>bigint</c> for Laravel's <c>morphs</c> (integer keys), <c>uuid</c> for
    /// <c>uuidMorphs</c>, <c>varchar(255)</c> for string keys.
    /// </summary>
    public string NotifiableKeyType { get; set; } = "bigint";

    /// <summary>The connection; null is the registered <see cref="DbDataSource"/>.</summary>
    public Func<IServiceProvider, DbDataSource>? DataSource { get; set; }
}

/// <summary>
/// The <c>notifications</c> table on a <see cref="DbDataSource"/> (PostgreSQL SQL): what the database channel writes
/// and what Laravel's <c>$user->notifications</c>, <c>unreadNotifications</c> and <c>markAsRead()</c> read and change.
/// </summary>
public sealed class DatabaseNotifications
{
    private readonly DbDataSource _dataSource;
    private readonly DatabaseNotificationOptions _options;
    private readonly TimeProvider _time;

    public DatabaseNotifications(DbDataSource dataSource, DatabaseNotificationOptions? options = null, TimeProvider? time = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _options = options ?? new DatabaseNotificationOptions();
        _time = time ?? TimeProvider.System;
        if (!IsIdentifier(_options.Table))
            throw new ArgumentException($"Invalid notifications table name [{_options.Table}].", nameof(options));
        if (_options.NotifiableKeyType is not ("bigint" or "integer" or "uuid" or "text") && !_options.NotifiableKeyType.StartsWith("varchar(", StringComparison.Ordinal))
            throw new ArgumentException($"Unsupported notifiable key type [{_options.NotifiableKeyType}].", nameof(options));
    }

    private string Table => _options.Table;

    private string Key => $"CAST($2 AS {_options.NotifiableKeyType})";

    /// <summary>The SQL of Laravel's <c>make:notifications-table</c> migration.</summary>
    public string CreateTableSql => $"""
        CREATE TABLE IF NOT EXISTS {Table} (
            id uuid PRIMARY KEY,
            type varchar(255) NOT NULL,
            notifiable_type varchar(255) NOT NULL,
            notifiable_id {_options.NotifiableKeyType} NOT NULL,
            data text NOT NULL,
            read_at timestamp(0) without time zone NULL,
            created_at timestamp(0) without time zone NULL,
            updated_at timestamp(0) without time zone NULL
        );
        CREATE INDEX IF NOT EXISTS {Table}_notifiable_type_notifiable_id_index ON {Table} (notifiable_type, notifiable_id);
        """;

    /// <summary>Creates the table when missing.</summary>
    public async Task EnsureTableAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand(CreateTableSql);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts a notification (the database channel). A row with the same id for the same notifiable is left as it
    /// is, so a retried send stores it once; a row with the same id for another notifiable is an error, as Laravel's
    /// duplicate primary key is, never a silent skip.
    /// </summary>
    public async Task<DatabaseNotification> CreateAsync(DatabaseNotification notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var now = Now();
        await using var command = _dataSource.CreateCommand($"""
            INSERT INTO {Table} (id, notifiable_id, type, notifiable_type, data, read_at, created_at, updated_at)
            VALUES (CAST($1 AS uuid), {Key}, $3, $4, $5, $6, $7, $7)
            ON CONFLICT (id) DO UPDATE SET id = EXCLUDED.id
            WHERE {Table}.notifiable_type = EXCLUDED.notifiable_type AND {Table}.notifiable_id = EXCLUDED.notifiable_id AND {Table}.type = EXCLUDED.type
            """);
        Add(command, notification.Id);
        Add(command, notification.NotifiableId);
        Add(command, notification.Type);
        Add(command, notification.NotifiableType);
        Add(command, PhpJson.Encode(notification.Data));
        Add<DateTime?>(command, notification.ReadAt is { } read ? Unspecified(read) : null);
        Add(command, now);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new InvalidOperationException(
                $"A notification with id {notification.Id} is already stored for another notifiable or another notification type; each needs its own id.");
        }
        return notification with { CreatedAt = now, UpdatedAt = now };
    }

    /// <summary><c>$notifiable->notifications</c>: newest first.</summary>
    public Task<IReadOnlyList<DatabaseNotification>> ForAsync(INotifiable notifiable, CancellationToken cancellationToken = default)
        => ListAsync(notifiable, null, cancellationToken);

    /// <summary><c>$notifiable->unreadNotifications</c>.</summary>
    public Task<IReadOnlyList<DatabaseNotification>> UnreadAsync(INotifiable notifiable, CancellationToken cancellationToken = default)
        => ListAsync(notifiable, "read_at IS NULL", cancellationToken);

    /// <summary><c>$notifiable->readNotifications</c>.</summary>
    public Task<IReadOnlyList<DatabaseNotification>> ReadAsync(INotifiable notifiable, CancellationToken cancellationToken = default)
        => ListAsync(notifiable, "read_at IS NOT NULL", cancellationToken);

    /// <summary>One notification by id.</summary>
    public async Task<DatabaseNotification?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(id, out var guid))
            return null;
        await using var command = _dataSource.CreateCommand($"SELECT {Columns} FROM {Table} WHERE id = $1");
        Add(command, guid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary><c>markAsRead()</c>: sets <c>read_at</c> when it is not set.</summary>
    public Task<int> MarkAsReadAsync(string id, CancellationToken cancellationToken = default)
        => UpdateByIdAsync(id, "read_at = $2, updated_at = $2", "read_at IS NULL", cancellationToken);

    /// <summary><c>markAsUnread()</c>.</summary>
    public Task<int> MarkAsUnreadAsync(string id, CancellationToken cancellationToken = default)
        => UpdateByIdAsync(id, "read_at = NULL, updated_at = $2", "read_at IS NOT NULL", cancellationToken);

    /// <summary><c>$notifiable->unreadNotifications->markAsRead()</c>.</summary>
    public async Task<int> MarkAllAsReadAsync(INotifiable notifiable, CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand(
            $"UPDATE {Table} SET read_at = $3, updated_at = $3 WHERE notifiable_type = $1 AND notifiable_id = {Key} AND read_at IS NULL");
        Add(command, notifiable.NotifiableType);
        Add(command, KeyOf(notifiable));
        Add(command, Now());
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one notification.</summary>
    public async Task<int> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(id, out var guid))
            return 0;
        await using var command = _dataSource.CreateCommand($"DELETE FROM {Table} WHERE id = $1");
        Add(command, guid);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every notification of <paramref name="notifiable"/> (<c>$user->notifications()->delete()</c>).</summary>
    public async Task<int> DeleteAllAsync(INotifiable notifiable, CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {Table} WHERE notifiable_type = $1 AND notifiable_id = {Key}");
        Add(command, notifiable.NotifiableType);
        Add(command, KeyOf(notifiable));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string Columns = "id::text, type, notifiable_type, notifiable_id::text, data, read_at, created_at, updated_at";

    private async Task<IReadOnlyList<DatabaseNotification>> ListAsync(INotifiable notifiable, string? where, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notifiable);
        // Laravel's notifications() relation: latest() orders by created_at desc.
        await using var command = _dataSource.CreateCommand(
            $"SELECT {Columns} FROM {Table} WHERE notifiable_type = $1 AND notifiable_id = {Key}{(where is null ? string.Empty : " AND " + where)} ORDER BY created_at DESC");
        Add(command, notifiable.NotifiableType);
        Add(command, KeyOf(notifiable));
        var list = new List<DatabaseNotification>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(Read(reader));
        return list;
    }

    private async Task<int> UpdateByIdAsync(string id, string set, string condition, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
            return 0;
        await using var command = _dataSource.CreateCommand($"UPDATE {Table} SET {set} WHERE id = $1 AND {condition}");
        Add(command, guid);
        Add(command, Now());
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DatabaseNotification Read(DbDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        JsonNode.Parse(reader.GetString(4)) as JsonObject ?? [],
        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? default : reader.GetDateTime(6),
        reader.IsDBNull(7) ? default : reader.GetDateTime(7));

    private static string KeyOf(INotifiable notifiable)
        => notifiable.NotifiableKey ?? throw new InvalidOperationException($"{notifiable.GetType().Name} has no key.");

    /// <summary>Now in UTC, to the second (Laravel's <c>timestamp</c> columns), as PostgreSQL's <c>timestamp without time zone</c>.</summary>
    private DateTime Now()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return Unspecified(new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc));
    }

    private static DateTime Unspecified(DateTime value) => DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Unspecified);

    private static void Add<T>(DbCommand command, T value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static bool IsIdentifier(string name)
        => name.Length > 0 && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.') && !char.IsAsciiDigit(name[0]);
}

/// <summary>PHP's <c>json_encode</c> with no flags, which Laravel's <c>array</c> cast stores the <c>data</c> column with.</summary>
public static class PhpJson
{
    /// <summary>Encodes as PHP does: <c>/</c> as <c>\/</c>, every non-ASCII character as <c>\uXXXX</c>, an empty object as <c>[]</c>.</summary>
    public static string Encode(JsonNode? node)
    {
        var builder = new StringBuilder();
        Write(builder, node);
        return builder.ToString();
    }

    private static void Write(StringBuilder b, JsonNode? node)
    {
        switch (node)
        {
            case null:
                b.Append("null");
                break;
            case JsonObject obj:
                // A PHP array with no keys is a list: [] (Laravel's toArray() returning [] stores "[]").
                if (obj.Count == 0)
                {
                    b.Append("[]");
                    break;
                }
                b.Append('{');
                var first = true;
                foreach (var (key, value) in obj)
                {
                    if (!first)
                        b.Append(',');
                    first = false;
                    WriteString(b, key);
                    b.Append(':');
                    Write(b, value);
                }
                b.Append('}');
                break;
            case JsonArray array:
                b.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                        b.Append(',');
                    Write(b, array[i]);
                }
                b.Append(']');
                break;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        WriteString(b, value.GetValue<string>());
                        break;
                    case JsonValueKind.True:
                        b.Append("true");
                        break;
                    case JsonValueKind.False:
                        b.Append("false");
                        break;
                    case JsonValueKind.Null:
                        b.Append("null");
                        break;
                    default:
                        b.Append(Number(value));
                        break;
                }
                break;
        }
    }

    /// <summary>A number: integers as they are, floats with PHP's shortest form, which keeps <c>.0</c> on whole floats.</summary>
    private static string Number(JsonValue value)
    {
        if (value.TryGetValue<double>(out var d) && !value.TryGetValue<long>(out _) && !value.TryGetValue<JsonElement>(out _))
            return Double(d);
        if (value.TryGetValue<float>(out var f) && !value.TryGetValue<long>(out _) && !value.TryGetValue<JsonElement>(out _))
            return Double(f);
        return value.ToJsonString();
    }

    private static string Double(double d)
    {
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        return double.IsInteger(d) && !text.Contains('E', StringComparison.Ordinal) ? text + ".0" : text;
    }

    private static void WriteString(StringBuilder b, string s)
    {
        b.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': b.Append("\\\""); break;
                case '\\': b.Append("\\\\"); break;
                case '/': b.Append("\\/"); break;
                case '\b': b.Append("\\b"); break;
                case '\f': b.Append("\\f"); break;
                case '\n': b.Append("\\n"); break;
                case '\r': b.Append("\\r"); break;
                case '\t': b.Append("\\t"); break;
                default:
                    if (c < 0x20 || c > 0x7F)
                        b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        b.Append(c);
                    break;
            }
        }
        b.Append('"');
    }
}
