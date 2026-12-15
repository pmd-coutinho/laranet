using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using LaraNet.Core.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Validation;

/// <summary>
/// M15: Laravel's <c>DatabasePresenceVerifier</c> for the <c>unique</c> and <c>exists</c> rules, over an EF Core
/// context's connection (PostgreSQL in LaraNet's apps). It counts rows with one parameterized SQL statement; table and
/// column names are quoted as identifiers, never pasted. A table may be the table name (<c>users</c>,
/// <c>auth.users</c>) or an entity's CLR name (<c>Rule.Unique&lt;User&gt;()</c>), and a column a column or property
/// name: mapped ones are read from the EF model, and the value is converted to the property's type, as PostgreSQL
/// casts Laravel's string parameters.
/// </summary>
/// <remarks>
/// Differences from Laravel: a value that cannot be converted to a mapped column's type counts no rows (Laravel on
/// PostgreSQL throws a <c>QueryException</c>). One verifier serves one context: a prefix in the rule
/// (<c>unique:other.users</c>) is the connection when it is <see cref="ConnectionName"/>, and a schema otherwise, as
/// Laravel reads a prefix that names no configured connection.
/// </remarks>
public sealed class EfPresenceVerifier : IPresenceVerifier
{
    private readonly DbContext _context;

    public EfPresenceVerifier(DbContext context, string? connectionName = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        ConnectionName = connectionName;
    }

    /// <summary>The connection name rules may give (<c>unique:{name}.users</c>); any other prefix is a schema.</summary>
    public string? ConnectionName { get; }

    public long GetCount(string? connection, string table, string column, object? value, object? excludeId, string? idColumn, IReadOnlyList<PresenceCondition> extra)
    {
        var query = new Query(this, connection, table);
        query.Where(column, value is null ? PresenceOperator.Null : PresenceOperator.Equal, value);
        if (excludeId is not null && !Equals(excludeId, "NULL"))
            query.Where(string.IsNullOrEmpty(idColumn) ? "id" : idColumn!, PresenceOperator.NotEqual, excludeId);
        foreach (var condition in extra)
            query.Where(condition.Column, condition.Operator, condition.Value);
        return query.Count("COUNT(*)");
    }

    public long GetMultiCount(string? connection, string table, string column, IReadOnlyList<object?> values, IReadOnlyList<PresenceCondition> extra)
    {
        var query = new Query(this, connection, table);
        query.Where(column, PresenceOperator.In, values);
        foreach (var condition in extra)
            query.Where(condition.Column, condition.Operator, condition.Value);
        return query.Count("COUNT(DISTINCT " + query.Column(column) + ")");
    }

    /// <summary>A double-quoted SQL identifier; a dotted name is quoted part by part (<c>"auth"."users"</c>).</summary>
    public static string QuoteIdentifier(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var builder = new StringBuilder(name.Length + 4);
        foreach (var part in name.Split('.'))
        {
            if (part.Length == 0 || part.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException($"'{name}' is not a valid table or column name.", nameof(name));
            if (builder.Length > 0)
                builder.Append('.');
            builder.Append('"').Append(part.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        return builder.ToString();
    }

    private sealed class Query
    {
        private readonly EfPresenceVerifier _owner;
        private readonly IEntityType? _entity;
        private readonly StoreObjectIdentifier? _store;
        private readonly string _table;
        private readonly List<string> _where = [];
        private readonly List<object?> _parameters = [];
        private bool _never;

        public Query(EfPresenceVerifier owner, string? connection, string table)
        {
            // Laravel reads "a.users" as connection a only when a connection of that name is configured, and as the
            // schema-qualified table otherwise.
            if (connection is not null && !string.Equals(connection, owner.ConnectionName, StringComparison.Ordinal))
                table = connection + "." + table;
            _owner = owner;
            _entity = FindEntity(owner._context.Model, table);
            if (_entity?.GetTableName() is { } tableName)
            {
                _store = StoreObjectIdentifier.Table(tableName, _entity.GetSchema());
                _table = _entity.GetSchema() is { } schema ? QuoteIdentifier(schema) + "." + QuoteIdentifier(tableName) : QuoteIdentifier(tableName);
            }
            else
            {
                _table = QuoteIdentifier(table);
            }
        }

        private static IEntityType? FindEntity(IModel model, string table)
        {
            IEntityType? byTable = null;
            foreach (var entity in model.GetEntityTypes())
            {
                if (entity.ClrType.Name == table)
                    return entity;
                var name = entity.GetTableName();
                if (name is not null && (name == table || entity.GetSchema() is { } schema && schema + "." + name == table))
                    byTable ??= entity;
            }
            return byTable;
        }

        private IProperty? FindProperty(string column)
        {
            if (_entity is null)
                return null;
            if (_entity.FindProperty(column) is { } byName)
                return byName;
            return _entity.GetProperties().FirstOrDefault(p => _store is { } store && p.GetColumnName(store) == column);
        }

        public string Column(string column)
        {
            var property = FindProperty(column);
            return property is not null && _store is { } store && property.GetColumnName(store) is { } name
                ? QuoteIdentifier(name)
                : QuoteIdentifier(column);
        }

        public void Where(string column, PresenceOperator op, object? value)
        {
            var sql = Column(column);
            var property = FindProperty(column);
            switch (op)
            {
                case PresenceOperator.Null:
                    _where.Add(sql + " IS NULL");
                    return;
                case PresenceOperator.NotNull:
                    _where.Add(sql + " IS NOT NULL");
                    return;
                case PresenceOperator.In:
                case PresenceOperator.NotIn:
                {
                    var names = new List<string>();
                    foreach (var item in value as IEnumerable<object?> ?? [value])
                    {
                        if (TryConvert(property, item, out var converted))
                            names.Add(Parameter(converted));
                    }
                    if (names.Count == 0)
                    {
                        // whereIn with no values matches nothing; whereNotIn with none matches everything.
                        if (op == PresenceOperator.In)
                            _never = true;
                        return;
                    }
                    _where.Add(sql + (op == PresenceOperator.In ? " IN (" : " NOT IN (") + string.Join(", ", names) + ")");
                    return;
                }
                default:
                {
                    if (!TryConvert(property, value, out var converted))
                    {
                        if (op == PresenceOperator.Equal)
                            _never = true;
                        return;
                    }
                    _where.Add(sql + (op == PresenceOperator.Equal ? " = " : " <> ") + Parameter(converted));
                    return;
                }
            }
        }

        private string Parameter(object? value)
        {
            _parameters.Add(value);
            return "@p" + (_parameters.Count - 1).ToString(CultureInfo.InvariantCulture);
        }

        public long Count(string aggregate)
        {
            if (_never)
                return 0;
            var database = _owner._context.Database;
            var connection = database.GetDbConnection();
            var opened = false;
            try
            {
                if (connection.State != ConnectionState.Open)
                {
                    database.OpenConnection();
                    opened = true;
                }
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT " + aggregate + " FROM " + _table + (_where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", _where));
                command.Transaction = database.CurrentTransaction?.GetDbTransaction();
                for (var i = 0; i < _parameters.Count; i++)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@p" + i.ToString(CultureInfo.InvariantCulture);
                    parameter.Value = _parameters[i] ?? DBNull.Value;
                    command.Parameters.Add(parameter);
                }
                return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            finally
            {
                if (opened)
                    database.CloseConnection();
            }
        }

        // The value as the mapped property's provider type; false when it cannot be one (no row can match).
        private static bool TryConvert(IProperty? property, object? value, out object? converted)
        {
            converted = value;
            // An array or a file is never a column value (the validator flattens arrays as Laravel's query builder does).
            if (value is ValidationArray or ValidationFile)
            {
                converted = null;
                return false;
            }
            if (property is null || value is null)
                return true;
            var target = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (!TryChangeType(value, target, out converted))
                return false;
            if (property.GetValueConverter() is { } valueConverter)
                converted = valueConverter.ConvertToProvider(converted);
            return true;
        }

        private static bool TryChangeType(object value, Type target, out object? converted)
        {
            converted = value;
            if (target.IsInstanceOfType(value))
                return true;
            var text = value switch
            {
                string s => s,
                bool b => b ? "1" : "0",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty,
            };
            converted = Parse(text, target, value);
            return converted is not null;
        }

        private static object? Parse(string text, Type target, object value)
        {
            const NumberStyles integer = NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
            const NumberStyles number = NumberStyles.Float;
            var invariant = CultureInfo.InvariantCulture;
            if (target == typeof(string))
                return text;
            if (target == typeof(int))
                return int.TryParse(text, integer, invariant, out var i) ? i : null;
            if (target == typeof(long))
                return long.TryParse(text, integer, invariant, out var l) ? l : null;
            if (target == typeof(short))
                return short.TryParse(text, integer, invariant, out var s) ? s : null;
            if (target == typeof(decimal))
                return decimal.TryParse(text, number, invariant, out var m) ? m : null;
            if (target == typeof(double))
                return double.TryParse(text, number, invariant, out var d) ? d : null;
            if (target == typeof(float))
                return float.TryParse(text, number, invariant, out var f) ? f : null;
            if (target == typeof(Guid))
                return Guid.TryParse(text, out var g) ? g : null;
            if (target == typeof(bool))
                return text switch { "1" or "true" => true, "0" or "false" or "" => false, _ => null };
            if (target == typeof(DateTime))
                return DateTime.TryParse(text, invariant, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;
            if (target == typeof(DateTimeOffset))
                return DateTimeOffset.TryParse(text, invariant, DateTimeStyles.AssumeUniversal, out var dto) ? dto.ToUniversalTime() : null;
            if (target == typeof(DateOnly))
                return DateOnly.TryParse(text, invariant, out var date) ? date : null;
            return value;
        }
    }
}

/// <summary>Registers <see cref="EfPresenceVerifier"/> for the <c>unique</c> and <c>exists</c> rules.</summary>
public static class PresenceVerifierServiceCollectionExtensions
{
    /// <summary>The verifier over <typeparamref name="TContext"/>, one per request scope.</summary>
    public static IServiceCollection AddLaraNetPresenceVerifier<TContext>(this IServiceCollection services, string? connectionName = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IPresenceVerifier>(sp => new EfPresenceVerifier(sp.GetRequiredService<TContext>(), connectionName));
        return services;
    }
}
