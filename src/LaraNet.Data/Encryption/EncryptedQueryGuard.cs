using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Encryption;

/// <summary>
/// Refuses a query that filters, sorts, groups or joins on an encrypted property (<c>IsEncrypted</c>,
/// <c>IsEncryptedJson</c>). Each payload has a random IV, so EF would compare the column with a fresh encryption of the
/// constant, or sort and group by ciphertext, and the query would quietly return nothing or the wrong order. This guard
/// throws <see cref="InvalidOperationException"/> when the query is compiled instead. Reading (a projection, or loading
/// the entity) is unaffected. <c>AddLaraNetInterceptors</c> adds it; or add it alone with
/// <see cref="EncryptedQueryGuardExtensions.AddEncryptedColumnGuard"/>.
/// </summary>
public sealed class EncryptedQueryGuard : IQueryExpressionInterceptor
{
    /// <summary>The annotation <c>IsEncrypted</c> and <c>IsEncryptedJson</c> put on a property.</summary>
    public const string Annotation = "LaraNet:Encrypted";

    /// <summary>The shared instance (stateless).</summary>
    public static readonly EncryptedQueryGuard Instance = new();

    // Per model: the encrypted properties by CLR type and member name.
    private static readonly ConditionalWeakTable<IModel, HashSet<(Type, string)>> s_encrypted = new();

    // The operators whose lambdas decide which rows, in which order or in which groups: a predicate, a sort key, a
    // grouping key or a join key. A Select is not here: reading an encrypted value decrypts it, which is correct.
    // ExecuteUpdate is not either: its setters write values through the converter, which encrypts them.
    private static readonly HashSet<string> s_checked = new(StringComparer.Ordinal)
    {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "GroupBy", "Join", "GroupJoin", "LeftJoin", "RightJoin",
        "Any", "All", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
        "SkipWhile", "TakeWhile", "Min", "Max", "DistinctBy", "MinBy", "MaxBy",
    };

    private EncryptedQueryGuard()
    {
    }

    /// <inheritdoc/>
    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(queryExpression);
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context?.Model is not { } model)
            return queryExpression;
        var encrypted = s_encrypted.GetValue(model, static m => Find(m));
        if (encrypted.Count > 0)
            new Visitor(encrypted).Visit(queryExpression);
        return queryExpression;
    }

    private static HashSet<(Type, string)> Find(IModel model)
    {
        var result = new HashSet<(Type, string)>();
        foreach (var entity in model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                if (property.FindAnnotation(Annotation)?.Value is true)
                    result.Add((entity.ClrType, property.Name));
            }
        }
        return result;
    }

    // The operators that compare, sort or group the elements themselves, without a lambda: on a projected encrypted
    // value (Select(r => r.Secret).Contains(x), .Distinct(), .Max(), .Union(...)) they would work on ciphertext.
    // Concat is not here: it appends (UNION ALL) and compares nothing.
    private static readonly HashSet<string> s_elementwise = new(StringComparer.Ordinal)
    {
        "Contains", "Distinct", "Min", "Max", "Union", "Intersect", "Except", "SequenceEqual",
    };

    // The operators whose element is their source's element: a projection seen before them is still what they yield.
    private static readonly HashSet<string> s_passThrough = new(StringComparer.Ordinal)
    {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Take", "Skip", "TakeWhile", "SkipWhile",
        "Distinct", "DistinctBy", "Reverse", "DefaultIfEmpty", "Union", "Concat", "Intersect", "Except", "UnionBy",
        "IntersectBy", "ExceptBy", "AsNoTracking", "AsNoTrackingWithIdentityResolution", "AsTracking", "TagWith",
        "TagWithCallSite", "IgnoreQueryFilters", "IgnoreAutoIncludes", "AsSplitQuery", "AsSingleQuery", "Cast", "OfType",
    };

    /// <summary>What a query's elements carry after a projection: the element is an encrypted value, or has encrypted members.</summary>
    private sealed record Projection(string? Scalar, Dictionary<string, string> Members);

    private sealed class Visitor(HashSet<(Type, string)> encrypted) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (IsQueryOperator(node.Method.DeclaringType))
            {
                var name = node.Method.Name;
                var projection = node.Arguments.Count > 0 ? Projected(node.Arguments[0]) : null;
                for (var i = 1; i < node.Arguments.Count; i++)
                {
                    var argument = StripQuotes(node.Arguments[i]);
                    if (argument is LambdaExpression lambda)
                    {
                        if (!s_checked.Contains(name))
                            continue;
                        // A member of an entity, or (after a projection) the projected value or one of its members.
                        var found = new Finder(encrypted).Find(lambda.Body)
                            ?? (projection is not null && lambda.Parameters.Count > 0 ? new ProjectedFinder(lambda.Parameters[0], projection).Find(lambda.Body) : null);
                        if (found is not null)
                            throw Refused(found, name);
                    }
                    else if (s_elementwise.Contains(name) && Projected(argument) is { } other && Describe(other, name) is { } second)
                    {
                        throw Refused(second, name);
                    }
                }
                if (s_elementwise.Contains(name) && projection is not null && Describe(projection, name) is { } first
                    && !(name is "Min" or "Max" && node.Arguments.Count > 1))
                {
                    throw Refused(first, name);
                }
            }
            return base.VisitMethodCall(node);
        }

        // Contains, Min, Max and SequenceEqual compare whole elements: a scalar encrypted element. Distinct and the set
        // operators compare every member: an element with an encrypted member too.
        private static string? Describe(Projection projection, string name)
            => projection.Scalar ?? (name is "Distinct" or "Union" or "Intersect" or "Except" && projection.Members.Count > 0
                ? projection.Members.Values.First()
                : null);

        private Projection? Projected(Expression source)
        {
            source = StripQuotes(source);
            if (source is not MethodCallExpression { Arguments.Count: > 0 } call || !IsQueryOperator(call.Method.DeclaringType))
                return null;
            var name = call.Method.Name;
            if (name == "Select" && call.Arguments.Count == 2 && StripQuotes(call.Arguments[1]) is LambdaExpression { Parameters.Count: 1 } select)
                return Analyze(select.Body, select.Parameters[0], Projected(call.Arguments[0]));
            return s_passThrough.Contains(name) ? Projected(call.Arguments[0]) : null;
        }

        // The projection a Select body makes, given what its parameter carries.
        private Projection? Analyze(Expression body, ParameterExpression parameter, Projection? input)
        {
            if (Encrypted(body, parameter, input) is { } scalar)
                return new Projection(scalar, []);
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            switch (StripConvert(body))
            {
                case NewExpression { Members: { } names } created:
                    for (var i = 0; i < created.Arguments.Count; i++)
                    {
                        if (Encrypted(created.Arguments[i], parameter, input) is { } label)
                            members[names[i].Name] = label;
                    }
                    break;
                case MemberInitExpression init:
                    foreach (var binding in init.Bindings)
                    {
                        if (binding is MemberAssignment assignment && Encrypted(assignment.Expression, parameter, input) is { } label)
                            members[binding.Member.Name] = label;
                    }
                    break;
            }
            return members.Count > 0 ? new Projection(null, members) : null;
        }

        // The label of an encrypted value this expression reads as it is: an entity's encrypted member, EF.Property, or
        // what an earlier projection carries.
        private string? Encrypted(Expression expression, ParameterExpression parameter, Projection? input)
        {
            expression = StripConvert(expression);
            switch (expression)
            {
                case MemberExpression { Expression: { } target } member:
                    if (Finder.IsEncrypted(encrypted, target.Type, member.Member.Name))
                        return target.Type.Name + "." + member.Member.Name;
                    if (input is not null && StripConvert(target) == parameter && input.Members.TryGetValue(member.Member.Name, out var label))
                        return label;
                    return null;
                case MethodCallExpression call when call.Method.DeclaringType == typeof(EF) && call.Method.Name == nameof(EF.Property)
                                                    && call.Arguments is [var target, ConstantExpression { Value: string name }]
                                                    && Finder.IsEncrypted(encrypted, target.Type, name):
                    return target.Type.Name + "." + name;
                case ParameterExpression p when p == parameter && input?.Scalar is { } scalar:
                    return scalar;
                default:
                    return null;
            }
        }

        private static bool IsQueryOperator(Type? declaring)
            => declaring == typeof(Queryable) || declaring == typeof(Enumerable) || declaring?.Name == "RelationalQueryableExtensions"
                || declaring?.Name == "EntityFrameworkQueryableExtensions";

        private static InvalidOperationException Refused(string member, string operation)
            => new($"The query uses the encrypted property {member} in {operation}. An encrypted column holds a payload with a random IV, so " +
                   "the database cannot compare, sort or group it by value (Laravel's encrypted casts cannot either). Load the rows and " +
                   "filter them in memory, or keep a separate searchable column (a keyed hash of the value) for lookups.");

        private static Expression StripConvert(Expression expression)
        {
            while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } convert)
                expression = convert.Operand;
            return expression;
        }
    }

    private static Expression StripQuotes(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            expression = quote.Operand;
        return expression;
    }

    // Finds, in a lambda over a projection's elements, the projected encrypted value itself or one of its encrypted
    // members. A null check is allowed, as for entities.
    private sealed class ProjectedFinder(ParameterExpression parameter, Projection projection) : ExpressionVisitor
    {
        private string? _found;

        public string? Find(Expression expression)
        {
            Visit(expression);
            return _found;
        }

        public override Expression? Visit(Expression? node) => _found is null ? base.Visit(node) : node;

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && (Finder.IsNull(node.Left) || Finder.IsNull(node.Right)))
                return node;
            return base.VisitBinary(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == parameter && projection.Members.TryGetValue(node.Member.Name, out var label))
            {
                _found = label;
                return node;
            }
            return base.VisitMember(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == parameter && projection.Scalar is { } scalar)
                _found = scalar;
            return node;
        }
    }

    private sealed class Finder(HashSet<(Type, string)> encrypted) : ExpressionVisitor
    {
        private string? _found;

        public string? Find(Expression expression)
        {
            Visit(expression);
            return _found;
        }

        public override Expression? Visit(Expression? node) => _found is null ? base.Visit(node) : node;

        protected override Expression VisitBinary(BinaryExpression node)
        {
            // A null check is correct: a null is stored as NULL, not encrypted (Laravel's whereNull works the same way).
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && (IsNull(node.Left) || IsNull(node.Right)))
                return node;
            return base.VisitBinary(node);
        }

        internal static bool IsNull(Expression expression)
        {
            while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
                expression = convert.Operand;
            return expression is ConstantExpression { Value: null };
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is { } target && IsEncrypted(target.Type, node.Member.Name))
                _found = target.Type.Name + "." + node.Member.Name;
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // EF.Property<T>(entity, "Name")
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Property)
                && node.Arguments is [var target, ConstantExpression { Value: string name }]
                && IsEncrypted(target.Type, name))
            {
                _found = target.Type.Name + "." + name;
            }
            return base.VisitMethodCall(node);
        }

        private bool IsEncrypted(Type type, string name) => IsEncrypted(encrypted, type, name);

        internal static bool IsEncrypted(HashSet<(Type, string)> encrypted, Type type, string name)
        {
            for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            {
                if (encrypted.Contains((current, name)))
                    return true;
            }
            return false;
        }
    }
}

/// <summary>Adds <see cref="EncryptedQueryGuard"/> to a context.</summary>
public static class EncryptedQueryGuardExtensions
{
    /// <summary>Refuses queries that filter, sort, group or join on an encrypted property (see <see cref="EncryptedQueryGuard"/>).</summary>
    public static DbContextOptionsBuilder AddEncryptedColumnGuard(this DbContextOptionsBuilder options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AddInterceptors(EncryptedQueryGuard.Instance);
    }
}
