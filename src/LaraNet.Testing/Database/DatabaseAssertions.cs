// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Testing\Constraints\HasInDatabase and CountInDatabase (their failure messages).
// See THIRD-PARTY-NOTICES.md.
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace LaraNet.Testing.Database;

/// <summary>
/// Laravel's database assertions (<c>assertDatabaseHas</c>, <c>assertDatabaseMissing</c>, <c>assertDatabaseCount</c>,
/// <c>assertDatabaseEmpty</c>) through plain ADO.NET, so they see what the application committed, whatever data access
/// it uses. Table and column names are quoted identifiers (<c>"posts"</c>, <c>"author_id"</c>); a <c>schema.table</c>
/// name is split on the dot. A null value matches <c>IS NULL</c>.
/// </summary>
public sealed class DatabaseAssertions(DbProviderFactory provider, string connectionString)
{
    /// <summary>Asserts that a row of <paramref name="table"/> has every column value (Laravel's <c>assertDatabaseHas</c>).</summary>
    public async Task AssertDatabaseHas(string table, params (string Column, object? Value)[] values)
    {
        var found = await CountAsync(table, values).ConfigureAwait(false);
        if (found > 0)
            return;
        throw new AssertionFailedException(
            $"Failed asserting that a row in the table [{table}] matches the attributes {Show(values)}.\n\n{await SimilarAsync(table, values).ConfigureAwait(false)}");
    }

    /// <summary>Asserts that no row of <paramref name="table"/> has every column value (Laravel's <c>assertDatabaseMissing</c>).</summary>
    public async Task AssertDatabaseMissing(string table, params (string Column, object? Value)[] values)
    {
        var found = await CountAsync(table, values).ConfigureAwait(false);
        if (found == 0)
            return;
        throw new AssertionFailedException($"Failed asserting that no row in the table [{table}] matches the attributes {Show(values)}: {found} do.");
    }

    /// <summary>Asserts the number of rows in <paramref name="table"/> (Laravel's <c>assertDatabaseCount</c>).</summary>
    public async Task AssertDatabaseCount(string table, long count)
    {
        var actual = await CountAsync(table, []).ConfigureAwait(false);
        if (actual != count)
            throw new AssertionFailedException($"Failed asserting that table [{table}] matches expected entries count of {count}. Entries found: {actual}.");
    }

    /// <summary>Asserts that <paramref name="table"/> has no rows (Laravel's <c>assertDatabaseEmpty</c>).</summary>
    public Task AssertDatabaseEmpty(string table) => AssertDatabaseCount(table, 0);

    /// <summary>The number of rows with every column value.</summary>
    public async Task<long> CountAsync(string table, params (string Column, object? Value)[] values)
    {
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {QuoteTable(table)}{Where(command, values)}";
        return Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task<string> SimilarAsync(string table, (string Column, object? Value)[] values)
    {
        if (values.Length == 0)
            return string.Empty;
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {string.Join(", ", values.Select(v => RefreshDatabase.Quote(v.Column)))} FROM {QuoteTable(table)} LIMIT 10";
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            var cells = new List<string>();
            for (var i = 0; i < reader.FieldCount; i++)
                cells.Add($"\"{reader.GetName(i)}\": {Format(reader.IsDBNull(i) ? null : reader.GetValue(i))}");
            rows.Add("{" + string.Join(", ", cells) + "}");
        }
        return rows.Count == 0 ? "The table is empty." : "Found similar results:\n" + string.Join("\n", rows);
    }

    private async Task<DbConnection> OpenAsync()
    {
        var connection = provider.CreateConnection() ?? throw new InvalidOperationException("The provider cannot create connections.");
        connection.ConnectionString = connectionString;
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static string Where(DbCommand command, (string Column, object? Value)[] values)
    {
        if (values.Length == 0)
            return string.Empty;
        var clauses = new List<string>(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var (column, value) = values[i];
            if (value is null)
            {
                clauses.Add($"{RefreshDatabase.Quote(column)} IS NULL");
                continue;
            }
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"p{i}";
            parameter.Value = value;
            command.Parameters.Add(parameter);
            clauses.Add($"{RefreshDatabase.Quote(column)} = @p{i}");
        }
        return " WHERE " + string.Join(" AND ", clauses);
    }

    private static string QuoteTable(string table) => string.Join(".", table.Split('.').Select(RefreshDatabase.Quote));

    private static string Show((string Column, object? Value)[] values)
        => "{" + string.Join(", ", values.Select(static v => $"\"{v.Column}\": {Format(v.Value)}")) + "}";

    private static string Format(object? value) => value switch
    {
        null => "null",
        string text => $"\"{text}\"",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
