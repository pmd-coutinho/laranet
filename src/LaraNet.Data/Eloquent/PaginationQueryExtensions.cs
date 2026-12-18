using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using LaraNet.Core.Http;
using LaraNet.Core.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Laravel's query builder pagination on EF Core queries (M23): <c>paginate()</c>, <c>simplePaginate()</c> and
/// <c>cursorPaginate()</c>. Each reads the page (or cursor), the path and the query string from the request, and
/// returns a paginator whose JSON and links are Laravel's.
/// </summary>
public static class PaginationQueryExtensions
{
    /// <summary>
    /// One page and the total (Laravel's <c>paginate()</c>): one <c>COUNT</c> query, then one query for the page
    /// (<c>OFFSET</c>/<c>LIMIT</c>), which is skipped when the total is zero. Order the query, with a unique column
    /// last, or pages can overlap. <paramref name="page"/> defaults to the request's <paramref name="pageName"/>
    /// query value; <paramref name="total"/>, when given, replaces the count query.
    /// </summary>
    public static async Task<LengthAwarePaginator<T>> PaginateAsync<T>(
        this IQueryable<T> query,
        Request? request,
        int? perPage = null,
        string pageName = "page",
        int? page = null,
        long? total = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var size = PerPage(perPage);
        var current = Page(request, pageName, page);
        var count = total ?? await query.LongCountAsync(ct).ConfigureAwait(false);
        IReadOnlyList<T> items = count > 0
            ? await Window(query, current, size, size).ToListAsync(ct).ConfigureAwait(false)
            : [];
        return new LengthAwarePaginator<T>(items, count, size, current, PaginatorOptions.For(request, pageName));
    }

    /// <summary>
    /// One page without the total (Laravel's <c>simplePaginate()</c>): a single query that reads one item more than
    /// <paramref name="perPage"/> to know whether there is a next page.
    /// </summary>
    public static async Task<Paginator<T>> SimplePaginateAsync<T>(
        this IQueryable<T> query,
        Request? request,
        int? perPage = null,
        string pageName = "page",
        int? page = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var size = PerPage(perPage);
        var current = Page(request, pageName, page);
        var items = await Window(query, current, size, OneMore(size)).ToListAsync(ct).ConfigureAwait(false);
        return new Paginator<T>(items, size, current, PaginatorOptions.For(request, pageName));
    }

    /// <summary>
    /// One page after (or before) a cursor (Laravel's <c>cursorPaginate()</c>): a single query with a keyset condition
    /// on the query's own <c>OrderBy</c>/<c>ThenBy</c> columns, ordered by them and limited to one item more than
    /// <paramref name="perPage"/>. Without an order the query is ordered by the primary key, and the cursor names it
    /// <c>{table}.{column}</c>, as Laravel's does.
    /// </summary>
    /// <remarks>
    /// The cursor is user input. A value that is not a cursor, or a cursor without a value for one of the order
    /// columns, or with a value of the wrong type, throws <see cref="InvalidCursorException"/>, a 400. Only the order
    /// columns are read from it, and their values are SQL parameters, so a cursor can neither name a column nor add SQL.
    /// The order must be the last operator of the query (<c>query.Where(...).OrderBy(...)</c>) and order by properties
    /// (<c>x =&gt; x.Score</c>).
    /// </remarks>
    public static async Task<CursorPaginator<T>> CursorPaginateAsync<T>(
        this IQueryable<T> query,
        Request? request,
        int? perPage = null,
        string cursorName = "cursor",
        Cursor? cursor = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cursorName);
        var size = PerPage(perPage);
        cursor ??= Paginator.ResolveCurrentCursor(request, cursorName);
        var plan = CursorPlan<T>.For(query);
        var page = plan.Build(query, cursor).Take(OneMore(size));
        var items = await page.ToListAsync(ct).ConfigureAwait(false);
        return new CursorPaginator<T>(items, size, cursor, plan.ParameterNames, plan.ReadParameter, PaginatorOptions.For(request, cursorName));
    }

    private static int PerPage(int? perPage)
    {
        var size = perPage ?? Paginator.DefaultPerPage;
        if (size < 1)
            throw new ArgumentOutOfRangeException(nameof(perPage), perPage, "A page holds at least one item.");
        return size;
    }

    // perPage + 1 rows tell whether there is a next page; int.MaxValue + 1 would overflow to a negative LIMIT, which
    // SQLite reads as no limit.
    private static int OneMore(int size) => size == int.MaxValue ? size : size + 1;

    private static int Page(Request? request, string pageName, int? page)
    {
        ArgumentNullException.ThrowIfNull(pageName);
        // Laravel's paginate($perPage, $columns, $pageName, $page): an explicit page wins, then the request's.
        var current = page is > 0 ? page.Value : Paginator.ResolveCurrentPage(request, pageName);
        return current < 1 ? 1 : current;
    }

    // Laravel's forPage($page, $perPage): OFFSET ($page - 1) * $perPage, LIMIT $take.
    private static IQueryable<T> Window<T>(IQueryable<T> query, int page, int perPage, int take)
    {
        var offset = (long)(page - 1) * perPage;
        if (offset > int.MaxValue)
            return query.Take(0);
        return offset == 0 ? query.Take(take) : query.Skip((int)offset).Take(take);
    }
}

/// <summary>Thrown when a query cannot be cursor paginated: its order is not the last operator, or orders by an expression.</summary>
public sealed class CursorPaginationException(string message) : InvalidOperationException(message);

/// <summary>
/// The cursor columns of a query and how to read them: the outermost <c>OrderBy</c>/<c>ThenBy</c> chain, each
/// a property of the item, named by its column (EF Core metadata) as Laravel names an order-by column.
/// </summary>
internal sealed class CursorPlan<T>
{
    private sealed record Order(MemberInfo Member, Type Type, bool Descending, string Name, LambdaExpression Key, bool Utc = false, bool Nullable = false);

    private static readonly ConcurrentDictionary<MemberInfo, Func<T, object?>> Getters = new();

    private readonly Order[] _orders;
    private readonly Expression _source;
    private readonly Func<T, object?>[] _getters;

    private CursorPlan(Order[] orders, Expression source)
    {
        _orders = orders;
        _source = source;
        _getters = new Func<T, object?>[orders.Length];
        for (var i = 0; i < orders.Length; i++)
            _getters[i] = Getters.GetOrAdd(orders[i].Member, static (member, key) => Compile(key), orders[i].Key);
        ParameterNames = [.. orders.Select(static o => o.Name)];
    }

    public IReadOnlyList<string> ParameterNames { get; }

    public object? ReadParameter(T item, string name)
    {
        for (var i = 0; i < _orders.Length; i++)
        {
            if (_orders[i].Name == name)
                return _getters[i](item);
        }
        return null;
    }

    public static CursorPlan<T> For(IQueryable<T> query)
    {
        var orders = new List<Order>();
        var expression = query.Expression;
        var entity = EntityTypes.Find(expression, typeof(T));
        while (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable)
               && call.Method.Name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
        {
            var key = (LambdaExpression)StripQuotes(call.Arguments[1]);
            var body = key.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : key.Body;
            if (body is not MemberExpression { Member: PropertyInfo or FieldInfo } member || member.Expression != key.Parameters[0])
                throw new CursorPaginationException($"Cursor pagination orders by properties of {typeof(T).Name} only; '{key}' is an expression.");
            var descending = call.Method.Name.EndsWith("Descending", StringComparison.Ordinal);
            var property = entity?.FindProperty(member.Member);
            orders.Insert(0, new Order(member.Member, member.Type, descending, ColumnName(entity, member.Member), key, IsUtc(property), property?.IsNullable ?? IsNullableType(member.Type)));
            expression = call.Arguments[0];
            if (call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                break;
        }
        if (orders.Count == 0)
        {
            if (ContainsOrdering(expression))
                throw new CursorPaginationException("Cursor pagination reads the order of the query: call OrderBy and ThenBy last, after Where and Include.");
            // Laravel's ensureOrderForCursorPagination: no order is the qualified primary key, ascending.
            var key = entity?.FindPrimaryKey() is { Properties.Count: 1 } primary ? primary.Properties[0] : null;
            if (entity is null || key?.PropertyInfo is not { } property)
                throw new CursorPaginationException($"Cursor pagination needs an order: {typeof(T).Name} has no single-column primary key to order by.");
            var parameter = Expression.Parameter(typeof(T), "e");
            var lambda = Expression.Lambda(Expression.Property(parameter, property), parameter);
            var table = entity.GetTableName() ?? entity.ClrType.Name;
            orders.Add(new Order(property, property.PropertyType, false, table + "." + (key!.GetColumnName() ?? property.Name), lambda, IsUtc(key)));
        }
        else
        {
            for (var i = 0; i < orders.Count; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if (orders[j].Name == orders[i].Name)
                        throw new CursorPaginationException($"Cursor pagination cannot order by '{orders[i].Name}' twice.");
                }
            }
        }
        return new CursorPlan<T>([.. orders], expression);
    }

    /// <summary>The query without its order, with the keyset condition of <paramref name="cursor"/>, ordered again.</summary>
    public IQueryable<T> Build(IQueryable<T> query, Cursor? cursor)
    {
        var source = query.Provider.CreateQuery<T>(_source);
        if (cursor is not null)
            source = source.Where(Condition(cursor));
        var reverse = cursor is { PointsToPreviousItems: true };
        IOrderedQueryable<T>? ordered = null;
        for (var i = 0; i < _orders.Length; i++)
        {
            var order = _orders[i];
            var descending = order.Descending != reverse;
            var method = (i == 0, descending) switch
            {
                (true, false) => nameof(Queryable.OrderBy),
                (true, true) => nameof(Queryable.OrderByDescending),
                (false, false) => nameof(Queryable.ThenBy),
                (false, true) => nameof(Queryable.ThenByDescending),
            };
            var target = i == 0 ? source.Expression : ordered!.Expression;
            var call = Expression.Call(typeof(Queryable), method, [typeof(T), order.Type], target, Expression.Quote(order.Key));
            ordered = (IOrderedQueryable<T>)source.Provider.CreateQuery<T>(call);
        }
        return ordered!;
    }

    // Laravel's addCursorConditions: (c0 > v0) OR (c0 = v0 AND ((c1 > v1) OR (c1 = v1 AND ...))), '<' for a
    // descending column; the directions are reversed for a cursor that points to previous items.
    private Expression<Func<T, bool>> Condition(Cursor cursor)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var reverse = cursor.PointsToPreviousItems;
        Expression? condition = null;
        for (var i = _orders.Length - 1; i >= 0; i--)
        {
            var order = _orders[i];
            if (!cursor.HasParameter(order.Name))
                throw new InvalidCursorException($"The cursor has no value for [{order.Name}].");
            var value = CursorValues.Convert(cursor.Parameter(order.Name), order.Type, order.Name, order.Utc);
            if (value is null)
            {
                // Laravel's where(column, '>', null) throws "Illegal operator and value combination."; a keyset
                // comparison with null is never true, so paging on would skip every row after the nulls.
                if (!order.Nullable)
                    throw new InvalidCursorException($"The cursor value for [{order.Name}] is not valid.");
                throw new CursorPaginationException(
                    $"The cursor's value for [{order.Name}] is null: cursor pagination cannot page past a null in an order column, because a comparison with null is never true and the rows after it would be skipped. Order by columns that are not nullable, and end the order with the key.");
            }
            var column = Expression.MakeMemberAccess(parameter, order.Member);
            var constant = CursorValues.Parameter(value, order.Type);
            var after = Compare(column, constant, (order.Descending != reverse) ? ExpressionType.LessThan : ExpressionType.GreaterThan);
            condition = condition is null
                ? after
                : Expression.OrElse(after, Expression.AndAlso(Expression.Equal(column, constant), condition));
        }
        return Expression.Lambda<Func<T, bool>>(condition!, parameter);
    }

    private static readonly MethodInfo StringCompare = typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    private static Expression Compare(Expression column, Expression value, ExpressionType comparison)
    {
        if (column.Type == typeof(string))
        {
            var compare = Expression.Call(StringCompare, column, value);
            return Expression.MakeBinary(comparison, compare, Expression.Constant(0));
        }
        return Expression.MakeBinary(comparison, column, value);
    }

    private static bool IsNullableType(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

    private static Func<T, object?> Compile(LambdaExpression key)
    {
        var parameter = key.Parameters[0];
        var body = Expression.Convert(key.Body is UnaryExpression { NodeType: ExpressionType.Convert } c ? c.Operand : key.Body, typeof(object));
        return Expression.Lambda<Func<T, object?>>(body, parameter).Compile(preferInterpretation: !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported);
    }

    // A DateTime read from a cursor has no offset: it is UTC for a timestamptz column (Npgsql writes only UTC values
    // to one), else unspecified, as the column holds it.
    private static bool IsUtc(IProperty? property)
        => property?.GetColumnType() is { } type
           && (type.Contains("with time zone", StringComparison.OrdinalIgnoreCase) || type.Equals("timestamptz", StringComparison.OrdinalIgnoreCase));

    private static string ColumnName(IEntityType? entity, MemberInfo member)
    {
        if (entity?.FindProperty(member) is { } property && property.GetColumnName() is { } column)
            return column;
        return member.Name;
    }

    private static Expression StripQuotes(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            expression = quote.Operand;
        return expression;
    }

    private static bool ContainsOrdering(Expression expression)
    {
        while (expression is MethodCallExpression call)
        {
            if (call.Method.DeclaringType == typeof(Queryable) && call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                return true;
            if (call.Arguments.Count == 0)
                return false;
            expression = call.Arguments[0];
        }
        return false;
    }
}

/// <summary>Cursor values: read from the decoded JSON and turned into the column's type, then passed as SQL parameters.</summary>
internal static class CursorValues
{
    private sealed class Holder(object? value)
    {
        public readonly object? Value = value;
    }

    private static readonly FieldInfo ValueField = typeof(Holder).GetField(nameof(Holder.Value))!;

    // A field of a closure object: EF Core's funcletizer evaluates it, so the value becomes a SQL parameter.
    public static Expression Parameter(object? value, Type type)
        => Expression.Convert(Expression.Field(Expression.Constant(new Holder(value)), ValueField), type);

    public static object? Convert(object? value, Type type, string name, bool utc = false)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null)
        {
            if (!type.IsValueType || Nullable.GetUnderlyingType(type) is not null)
                return null;
            throw Invalid(name);
        }
        try
        {
            if (target.IsEnum)
            {
                return value is long enumValue ? Enum.ToObject(target, enumValue) : throw Invalid(name);
            }
            switch (Type.GetTypeCode(target))
            {
                case TypeCode.String:
                    return value as string ?? throw Invalid(name);
                case TypeCode.Boolean:
                    return value is bool b ? b : value is long l && l is 0 or 1 ? l == 1 : throw Invalid(name);
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                    if (value is long integer)
                        return System.Convert.ChangeType(integer, target, CultureInfo.InvariantCulture);
                    if (value is string text && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                        return System.Convert.ChangeType(parsed, target, CultureInfo.InvariantCulture);
                    throw Invalid(name);
                case TypeCode.Single:
                case TypeCode.Double:
                case TypeCode.Decimal:
                    return value switch
                    {
                        long n => System.Convert.ChangeType(n, target, CultureInfo.InvariantCulture),
                        double d when double.IsFinite(d) => System.Convert.ChangeType(d, target, CultureInfo.InvariantCulture),
                        string s when decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec) => System.Convert.ChangeType(dec, target, CultureInfo.InvariantCulture),
                        _ => throw Invalid(name),
                    };
                case TypeCode.DateTime:
                    if (value is string dateText && DateTime.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date))
                        return DateTime.SpecifyKind(date, utc ? DateTimeKind.Utc : DateTimeKind.Unspecified);
                    throw Invalid(name);
            }
            if (value is string str)
            {
                if (target == typeof(Guid) && Guid.TryParse(str, out var guid))
                    return guid;
                if (target == typeof(DateTimeOffset) && DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var offset))
                    return offset.ToUniversalTime();
                if (target == typeof(DateOnly) && DateOnly.TryParse(str, CultureInfo.InvariantCulture, out var dateOnly))
                    return dateOnly;
                if (target == typeof(TimeOnly) && TimeOnly.TryParse(str, CultureInfo.InvariantCulture, out var timeOnly))
                    return timeOnly;
            }
        }
        catch (Exception error) when (error is OverflowException or InvalidCastException or FormatException or ArgumentException)
        {
            throw Invalid(name);
        }
        throw Invalid(name);
    }

    private static InvalidCursorException Invalid(string name) => new($"The cursor value for [{name}] is not valid.");
}

/// <summary>Finds the EF Core entity type of a query.</summary>
internal static class EntityTypes
{
    public static IEntityType? Find(Expression expression, Type clrType)
    {
        var finder = new Finder(clrType, exact: true);
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>
    /// The entity type the query reads <paramref name="clrType"/> from: its own type, or the base type of a query
    /// narrowed with <c>OfType</c>, or a derived one.
    /// </summary>
    public static IEntityType? FindRoot(Expression expression, Type clrType)
    {
        var finder = new Finder(clrType, exact: false);
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class Finder(Type clrType, bool exact) : ExpressionVisitor
    {
        public IEntityType? Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found is not null || node is null)
                return node;
            if (node is Microsoft.EntityFrameworkCore.Query.EntityQueryRootExpression root)
            {
                var type = root.EntityType.ClrType;
                if (type == clrType || !exact && (type.IsAssignableFrom(clrType) || clrType.IsAssignableFrom(type)))
                    Found = root.EntityType;
                return node;
            }
            return base.Visit(node);
        }
    }
}
