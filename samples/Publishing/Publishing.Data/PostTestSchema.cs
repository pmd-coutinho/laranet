using Npgsql;

namespace Publishing.Data;

/// <summary>Isolates destructive benchmark resets and lock probes from application tables.</summary>
public sealed class PostTestSchema : IAsyncDisposable
{
    private readonly string _name = $"laranet_test_{Guid.NewGuid():N}";
    public string ConnectionString { get; }

    private PostTestSchema(string connectionString)
    {
        // Only this generated schema is visible. Never fall back to public.posts.
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = _name,
            // Do not retain an administrative pool for every unique schema. The hosts
            // enable pooling separately when they configure their own NpgsqlDataSource.
            Pooling = false
        }.ConnectionString;
    }

    public static async Task<PostTestSchema> CreateAsync(string connectionString)
    {
        var schema = new PostTestSchema(connectionString);
        await schema.ExecuteAsync($"CREATE SCHEMA {schema._name}");
        return schema;
    }

    public async ValueTask DisposeAsync()
    {
        await ExecuteAsync($"DROP SCHEMA {_name} CASCADE");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
