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
internal readonly struct CursorPlan<T>
{
    private sealed class Order
    {
        public Order(MemberInfo member, Type type, bool descending, string name, LambdaExpression key, ParameterExpression sharedParam, bool utc = false, bool nullable = false)
        {
            Member = member;
            Type = type;
            Descending = descending;
            Name = name;
            Key = key;
            QuotedKey = Expression.Quote(key);
            Column = Expression.MakeMemberAccess(sharedParam, member);
            Utc = utc;
            Nullable = nullable;
            OrderByAsc = s_orderByDef.MakeGenericMethod(typeof(T), type);
            OrderByDesc = s_orderByDescDef.MakeGenericMethod(typeof(T), type);
            ThenByAsc = s_thenByDef.MakeGenericMethod(typeof(T), type);
            ThenByDesc = s_thenByDescDef.MakeGenericMethod(typeof(T), type);
        }

        public MemberInfo Member { get; }
        public Type Type { get; }
        public bool Descending { get; }
        public string Name { get; }
        public LambdaExpression Key { get; }
        public UnaryExpression QuotedKey { get; }
        public MemberExpression Column { get; }
        public bool Utc { get; }
        public bool Nullable { get; }
        public MethodInfo OrderByAsc { get; }
        public MethodInfo OrderByDesc { get; }
        public MethodInfo ThenByAsc { get; }
        public MethodInfo ThenByDesc { get; }
    }

    private sealed class CachedPlan
    {
        public CachedPlan(Order[] orders, ParameterExpression parameter, bool fromDefaultPrimaryKey)
        {
            Orders = orders;
            Parameter = parameter;
            FromDefaultPrimaryKey = fromDefaultPrimaryKey;
            Getters = new Func<T, object?>[orders.Length];
            var names = new string[orders.Length];
            for (var i = 0; i < orders.Length; i++)
            {
                Getters[i] = CursorPlan<T>.Getters.GetOrAdd(orders[i].Member, static (_, key) => Compile(key), orders[i].Key);
                names[i] = orders[i].Name;
            }
            ParameterNames = names;
            ReadParameter = ReadParameterCore;
        }

        public Order[] Orders { get; }
        public ParameterExpression Parameter { get; }
        public bool FromDefaultPrimaryKey { get; }
        public Func<T, object?>[] Getters { get; }
        public IReadOnlyList<string> ParameterNames { get; }
        public Func<T, string, object?> ReadParameter { get; }

        private object? ReadParameterCore(T item, string name)
        {
            var orders = Orders;
            for (var i = 0; i < orders.Length; i++)
            {
                if (orders[i].Name == name)
                    return Getters[i](item);
            }
            return null;
        }
    }

    private readonly record struct PlanShapeKey(MemberInfo? M0, bool D0, MemberInfo? M1, bool D1);

    private static readonly ConcurrentDictionary<MemberInfo, Func<T, object?>> Getters = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IEntityType, ConcurrentDictionary<PlanShapeKey, CachedPlan>> EntityPlans = new();
    private static readonly ConcurrentDictionary<PlanShapeKey, CachedPlan> NullEntityPlans = new();

    private static ConcurrentDictionary<PlanShapeKey, CachedPlan> GetPlanCache(IEntityType? entity)
        => entity is null ? NullEntityPlans : EntityPlans.GetOrCreateValue(entity);

    private static readonly MethodInfo s_whereMethod = typeof(Queryable).GetMethods()
        .First(static m => m.Name == nameof(Queryable.Where) && m.GetParameters().Length == 2
            && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2)
        .MakeGenericMethod(typeof(T));

    private static readonly MethodInfo s_orderByDef = typeof(Queryable).GetMethods()
        .First(static m => m.Name == nameof(Queryable.OrderBy) && m.GetParameters().Length == 2);
    private static readonly MethodInfo s_orderByDescDef = typeof(Queryable).GetMethods()
        .First(static m => m.Name == nameof(Queryable.OrderByDescending) && m.GetParameters().Length == 2);
    private static readonly MethodInfo s_thenByDef = typeof(Queryable).GetMethods()
        .First(static m => m.Name == nameof(Queryable.ThenBy) && m.GetParameters().Length == 2);
    private static readonly MethodInfo s_thenByDescDef = typeof(Queryable).GetMethods()
        .First(static m => m.Name == nameof(Queryable.ThenByDescending) && m.GetParameters().Length == 2);

    private static readonly ConstantExpression s_zero = Expression.Constant(0);

    private readonly CachedPlan _plan;
    private readonly Expression _source;

    private CursorPlan(CachedPlan plan, Expression source)
    {
        _plan = plan;
        _source = source;
    }

    public IReadOnlyList<string> ParameterNames => _plan.ParameterNames;

    public Func<T, string, object?> ReadParameter => _plan.ReadParameter;

    public static CursorPlan<T> For(IQueryable<T> query)
    {
        var expression = query.Expression;
        var entity = EntityTypes.Find(expression, typeof(T));

        // Fast zero-allocation walk for 0, 1, or 2 order columns (covers almost all cursor queries).
        MemberInfo? m0 = null, m1 = null;
        bool d0 = false, d1 = false;
        LambdaExpression? k0 = null, k1 = null;
        Type? t0 = null, t1 = null;
        int count = 0;
        List<(MemberInfo Member, Type Type, bool Descending, LambdaExpression Key)>? extra = null;

        while (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable)
               && call.Method.Name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
        {
            var key = (LambdaExpression)StripQuotes(call.Arguments[1]);
            var body = key.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : key.Body;
            if (body is not MemberExpression { Member: PropertyInfo or FieldInfo } member || member.Expression != key.Parameters[0])
                throw new CursorPaginationException($"Cursor pagination orders by properties of {typeof(T).Name} only; '{key}' is an expression.");
            var descending = call.Method.Name.EndsWith("Descending", StringComparison.Ordinal);

            if (extra is not null)
            {
                extra.Insert(0, (member.Member, member.Type, descending, key));
            }
            else if (count == 0)
            {
                m0 = member.Member; t0 = member.Type; d0 = descending; k0 = key;
                count = 1;
            }
            else if (count == 1)
            {
                // Prepend: current becomes m0, previous becomes m1.
                m1 = m0; t1 = t0; d1 = d0; k1 = k0;
                m0 = member.Member; t0 = member.Type; d0 = descending; k0 = key;
                count = 2;
            }
            else
            {
                extra = new List<(MemberInfo, Type, bool, LambdaExpression)>(4)
                {
                    (member.Member, member.Type, descending, key),
                    (m0!, t0!, d0, k0!),
                    (m1!, t1!, d1, k1!),
                };
            }

            expression = call.Arguments[0];
            if (call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                break;
        }

        if (extra is null)
        {
            var planCache = GetPlanCache(entity);
            if (count == 0)
            {
                if (ContainsOrdering(expression))
                    throw new CursorPaginationException("Cursor pagination reads the order of the query: call OrderBy and ThenBy last, after Where and Include.");
                var pkShape = new PlanShapeKey(null, false, null, false);
                if (planCache.TryGetValue(pkShape, out var cachedPk))
                    return new CursorPlan<T>(cachedPk, expression);

                // Laravel's ensureOrderForCursorPagination: no order is the qualified primary key, ascending.
                var key = entity?.FindPrimaryKey() is { Properties.Count: 1 } primary ? primary.Properties[0] : null;
                if (entity is null || key?.PropertyInfo is not { } property)
                    throw new CursorPaginationException($"Cursor pagination needs an order: {typeof(T).Name} has no single-column primary key to order by.");
                var parameter = Expression.Parameter(typeof(T), "e");
                var lambda = Expression.Lambda(Expression.Property(parameter, property), parameter);
                var table = entity.GetTableName() ?? entity.ClrType.Name;
                var pkOrder = new Order(property, property.PropertyType, false, table + "." + (key.GetColumnName() ?? property.Name), lambda, parameter, IsUtc(key));
                var plan = new CachedPlan([pkOrder], parameter, fromDefaultPrimaryKey: true);
                planCache.TryAdd(pkShape, plan);
                return new CursorPlan<T>(plan, expression);
            }

            var shape = new PlanShapeKey(m0, d0, m1, d1);
            if (planCache.TryGetValue(shape, out var cached))
                return new CursorPlan<T>(cached, expression);

            var sharedParam = Expression.Parameter(typeof(T), "e");
            var prop0 = entity?.FindProperty(m0!);
            var o0 = new Order(m0!, t0!, d0, ColumnName(entity, m0!), k0!, sharedParam, IsUtc(prop0), prop0?.IsNullable ?? IsNullableType(t0!));
            Order[] orderArray;
            if (count == 1)
            {
                orderArray = [o0];
            }
            else
            {
                var prop1 = entity?.FindProperty(m1!);
                var o1 = new Order(m1!, t1!, d1, ColumnName(entity, m1!), k1!, sharedParam, IsUtc(prop1), prop1?.IsNullable ?? IsNullableType(t1!));
                if (o0.Name == o1.Name)
                    throw new CursorPaginationException($"Cursor pagination cannot order by '{o1.Name}' twice.");
                orderArray = [o0, o1];
            }
            var newPlan = new CachedPlan(orderArray, sharedParam, fromDefaultPrimaryKey: false);
            planCache.TryAdd(shape, newPlan);
            return new CursorPlan<T>(newPlan, expression);
        }

        // 3+ order columns: build directly (rare).
        var param = Expression.Parameter(typeof(T), "e");
        var orders = new Order[extra.Count];
        for (var i = 0; i < extra.Count; i++)
        {
            var (member, type, descending, key) = extra[i];
            var property = entity?.FindProperty(member);
            orders[i] = new Order(member, type, descending, ColumnName(entity, member), key, param, IsUtc(property), property?.IsNullable ?? IsNullableType(type));
            for (var j = 0; j < i; j++)
            {
                if (orders[j].Name == orders[i].Name)
                    throw new CursorPaginationException($"Cursor pagination cannot order by '{orders[i].Name}' twice.");
            }
        }
        return new CursorPlan<T>(new CachedPlan(orders, param, fromDefaultPrimaryKey: false), expression);
    }

    /// <summary>The query without its order, with the keyset condition of <paramref name="cursor"/>, ordered again.</summary>
    public IQueryable<T> Build(IQueryable<T> query, Cursor? cursor)
    {
        if (cursor is null && !_plan.FromDefaultPrimaryKey)
            return query;

        var provider = query.Provider;
        var current = _source;
        if (cursor is not null)
            current = Expression.Call(null, s_whereMethod, current, Expression.Quote(Condition(cursor)));

        var reverse = cursor is { PointsToPreviousItems: true };
        var orders = _plan.Orders;
        for (var i = 0; i < orders.Length; i++)
        {
            var order = orders[i];
            var descending = order.Descending != reverse;
            var method = (i == 0, descending) switch
            {
                (true, false) => order.OrderByAsc,
                (true, true) => order.OrderByDesc,
                (false, false) => order.ThenByAsc,
                (false, true) => order.ThenByDesc,
            };
            current = Expression.Call(null, method, current, order.QuotedKey);
        }
        return provider.CreateQuery<T>(current);
    }

    // Laravel's addCursorConditions: (c0 > v0) OR (c0 = v0 AND ((c1 > v1) OR (c1 = v1 AND ...))), '<' for a
    // descending column; the directions are reversed for a cursor that points to previous items.
    private Expression<Func<T, bool>> Condition(Cursor cursor)
    {
        var orders = _plan.Orders;
        var reverse = cursor.PointsToPreviousItems;
        Expression? condition = null;
        for (var i = orders.Length - 1; i >= 0; i--)
        {
            var order = orders[i];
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
            var column = order.Column;
            var constant = CursorValues.Parameter(value, order.Type);
            var after = Compare(column, constant, (order.Descending != reverse) ? ExpressionType.LessThan : ExpressionType.GreaterThan);
            condition = condition is null
                ? after
                : Expression.OrElse(after, Expression.AndAlso(Expression.Equal(column, constant), condition));
        }
        return Expression.Lambda<Func<T, bool>>(condition!, _plan.Parameter);
    }

    private static readonly MethodInfo StringCompare = typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    private static Expression Compare(Expression column, Expression value, ExpressionType comparison)
    {
        if (column.Type == typeof(string))
        {
            var compare = Expression.Call(StringCompare, column, value);
            return Expression.MakeBinary(comparison, compare, s_zero);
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
        // Fast zero-allocation walk along the primary query chain before falling back to ExpressionVisitor.
        var node = expression;
        while (node is MethodCallExpression call && call.Arguments.Count > 0)
            node = call.Arguments[0];
        if (node is Microsoft.EntityFrameworkCore.Query.EntityQueryRootExpression root && root.EntityType.ClrType == clrType)
            return root.EntityType;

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
