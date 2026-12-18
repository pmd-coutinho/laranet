using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>The recording's <c>items</c> table: 47 rows, <c>title</c> "Item n", <c>score</c> (n * 7) % 5.</summary>
public sealed class M23Item
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("score")] public int Score { get; set; }
}

/// <summary>The recording's <c>empty_items</c> table.</summary>
public sealed class M23EmptyItem
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("score")] public int Score { get; set; }
}

/// <summary><c>select(['id', 'title'])</c>.</summary>
public sealed record M23ItemRow([property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("title")] string Title);

public sealed class M23ItemsContext(DbContextOptions<M23ItemsContext> options) : DbContext(options)
{
    public DbSet<M23Item> Items => Set<M23Item>();
    public DbSet<M23EmptyItem> EmptyItems => Set<M23EmptyItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<M23Item>(e =>
        {
            e.ToTable("items");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Title).HasColumnName("title");
            e.Property(x => x.Score).HasColumnName("score");
        });
        modelBuilder.Entity<M23EmptyItem>(e =>
        {
            e.ToTable("empty_items");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Title).HasColumnName("title");
            e.Property(x => x.Score).HasColumnName("score");
        });
    }
}

/// <summary>Counts the SQL commands a context sends (queries only: reader and scalar commands).</summary>
public sealed class M23CommandCounter : DbCommandInterceptor
{
    private readonly List<string> _commands = [];

    public IReadOnlyList<string> Commands
    {
        get { lock (_commands) return [.. _commands]; }
    }

    public void Reset()
    {
        lock (_commands) _commands.Clear();
    }

    private void Record(DbCommand command)
    {
        lock (_commands) _commands.Add(command.CommandText);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }
}

/// <summary>An in-memory SQLite database with the recording's tables, shared by a test class.</summary>
public sealed class M23ItemsDatabase : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public M23ItemsDatabase()
    {
        _connection.Open();
        using var db = Create();
        db.Database.EnsureCreated();
        for (var i = 1; i <= 47; i++)
            db.Items.Add(new M23Item { Id = i, Title = "Item " + i, Score = i * 7 % 5 });
        db.SaveChanges();
    }

    public M23ItemsContext Create(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<M23ItemsContext>().UseSqlite(_connection);
        if (interceptors.Length > 0)
            options.AddInterceptors(interceptors);
        return new M23ItemsContext(options.Options);
    }

    public void Dispose() => _connection.Dispose();
}

internal static class M23Http
{
    public static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    /// <summary>A request for an absolute URI, with the query string exactly as written.</summary>
    public static Request RequestFor(string uri, string? accept = null)
    {
        var schemeEnd = uri.IndexOf("://", StringComparison.Ordinal);
        var rest = uri[(schemeEnd + 3)..];
        var pathStart = rest.IndexOfAny(['/', '?']);
        var host = pathStart < 0 ? rest : rest[..pathStart];
        var target = pathStart < 0 ? "/" : rest[pathStart..];
        var queryStart = target.IndexOf('?');
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = uri[..schemeEnd];
        context.Request.Host = new HostString(host);
        context.Request.Path = PathString.FromUriComponent(queryStart < 0 ? target : target[..queryStart] is { Length: > 0 } p ? p : "/");
        if (queryStart >= 0)
            context.Request.QueryString = new QueryString(target[queryStart..]);
        if (accept is not null)
            context.Request.Headers.Accept = accept;
        return new Request(context.Request);
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    /// <summary>The JSON with PHP's escapes undone and the key order kept: equal only when the documents are the same.</summary>
    public static string Normalize(string json) => JsonNode.Parse(json)!.ToJsonString();

    public static void AssertSameJson(string expected, string actual, string? because = null)
    {
        var left = Normalize(expected);
        var right = Normalize(actual);
        if (left != right)
            Assert.Fail($"{because}\nexpected: {left}\nactual:   {right}");
    }

    /// <summary>A PHP array as <c>json_encode</c> writes it: a list when its keys are 0..n-1, else an object.</summary>
    public static JsonNode? ToJson(object? value)
    {
        switch (value)
        {
            case null: return null;
            case string s: return JsonValue.Create(s);
            case bool b: return JsonValue.Create(b);
            case long l: return JsonValue.Create(l);
            case double d: return JsonValue.Create(d);
            case PhpArray array:
                var index = 0L;
                var list = true;
                foreach (var (key, _) in array)
                {
                    if (key is not long k || k != index++)
                    {
                        list = false;
                        break;
                    }
                }
                if (list)
                {
                    var result = new JsonArray();
                    foreach (var (_, item) in array)
                        result.Add(ToJson(item));
                    return result;
                }
                var obj = new JsonObject();
                foreach (var (key, item) in array)
                    obj[Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture)!] = ToJson(item);
                return obj;
            default: throw new InvalidOperationException(value.GetType().Name);
        }
    }

    /// <summary>A recorded JSON value as the .NET value a C# caller passes: objects as pairs, lists as arrays.</summary>
    public static object? FromJson(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => obj.Select(static p => new KeyValuePair<string, object?>(p.Key, FromJson(p.Value))).ToList(),
        JsonArray array => array.Select(FromJson).ToArray(),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => (string)value!,
        JsonValue value when value.GetValueKind() is JsonValueKind.True or JsonValueKind.False => (bool)value,
        JsonValue value => value.ToJsonString().Contains('.') ? (object)(double)value : (long)value,
        _ => throw new InvalidOperationException(node.GetType().Name),
    };
}
