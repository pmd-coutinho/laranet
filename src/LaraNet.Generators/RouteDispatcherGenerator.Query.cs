using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LaraNet.Generators;

// [FromQuery] binding: the action parameter is a class or record built from the query string. Everything is decided
// here at build time; the dispatcher reads each key once, parses it with QueryBinding and calls the constructor.
public sealed partial class RouteDispatcherGenerator
{
    private const string FromQueryAttributeName = "global::LaraNet.Core.Routing.FromQueryAttribute";
    private const string QueryBindingFqn = "global::LaraNet.Core.Http.QueryBinding";
    private const string ErrorsTypeFqn = "global::System.Collections.Generic.Dictionary<string, string[]>";

    private static readonly DiagnosticDescriptor InvalidFromQueryParameterDiagnostic = new(
        id: "LN014",
        title: "Invalid [FromQuery] parameter",
        messageFormat: "Parameter '{0}' of type '{1}' on '{2}.{3}' is marked [FromQuery]. {4}.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor NoQueryConstructorDiagnostic = new(
        id: "LN015",
        title: "Query type has no usable constructor",
        messageFormat: "'{0}' cannot be bound from the query string for parameter '{1}' of '{2}.{3}': {4}. Give it exactly one public constructor: a positional record, or a class with a parameterless constructor and settable properties.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedQueryMemberDiagnostic = new(
        id: "LN016",
        title: "Query member type is not supported",
        messageFormat: "Member '{0}' of type '{1}' in '{2}', bound from the query string for '{3}.{4}', has a type the query binder does not support. Use string, bool, int, long, decimal, double, Guid, DateOnly, DateTimeOffset or an enum, or the nullable form of one{5}.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateQueryKeyDiagnostic = new(
        id: "LN017",
        title: "Two query members read the same key",
        messageFormat: "Members '{0}' and '{1}' of '{2}' both read the query key '{3}' (bound for '{4}'). Give one of them another key with [FromQuery(Name = \"...\")].",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidQueryMemberAttributeDiagnostic = new(
        id: "LN018",
        title: "[FromQuery] on a query member has an empty argument",
        messageFormat: "[FromQuery] on member '{0}' of '{1}' has an empty {2}. Remove it to use {3}, or pass a non-empty value.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor OverwrittenQueryInitializerDiagnostic = new(
        id: "LN019",
        title: "Query binding overwrites an init property's initializer",
        messageFormat: "Property '{0}' of '{1}' is init-only and has an initializer, but the query binder always sets an init property, so a missing '{2}' gives it default instead of the initializer's value. Declare it {{ get; set; }} (a settable property is assigned only when the key is present), or move the default to a constructor parameter.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>How a member is assigned: a constructor argument, in the object initializer, or after construction.</summary>
    private enum QueryAssign : byte { Constructor, Init, Set }

    private enum QueryKind : byte
    {
        String, Boolean, Int32, Int64, Decimal, Double, Guid, DateOnly, DateTimeOffset, Enum,
        FormFile, ValidationFile,
        FormFileArray, FormFileList, FormFileCollection,
        ValidationFileArray, ValidationFileList
    }

    private static bool IsFileKind(QueryKind kind) => kind is
        QueryKind.FormFile or QueryKind.ValidationFile or
        QueryKind.FormFileArray or QueryKind.FormFileList or QueryKind.FormFileCollection or
        QueryKind.ValidationFileArray or QueryKind.ValidationFileList;

    /// <summary>One bound member: a constructor parameter or a settable property.</summary>
    private readonly record struct QueryMember(
        string Name,
        string Key,
        QueryKind Kind,
        string TypeFqn,
        bool IsNullableValue,
        QueryAssign Assign,
        string DefaultValue,
        bool IsNonNullableString,
        string? RequiredProperty,
        string InvalidMessage,
        string RepeatedMessage,
        EquatableArray<string> EnumNames);

    /// <summary>
    /// The [FromQuery] type: built once per action parameter, so every route attribute shares it. Value equality
    /// throughout (EquatableArray), so an unchanged query type compares equal between incremental runs.
    /// </summary>
    private sealed record QueryObject(string TypeFqn, bool IsForm, EquatableArray<QueryMember> Members, bool HasFileMember = false);

    private static DiagnosticDescriptor? QueryDiagnosticDescriptor(DiagnosticKind kind) => kind switch
    {
        DiagnosticKind.InvalidFromQueryParameter => InvalidFromQueryParameterDiagnostic,
        DiagnosticKind.NoQueryConstructor => NoQueryConstructorDiagnostic,
        DiagnosticKind.UnsupportedQueryMember => UnsupportedQueryMemberDiagnostic,
        DiagnosticKind.DuplicateQueryKey => DuplicateQueryKeyDiagnostic,
        DiagnosticKind.InvalidQueryMemberAttribute => InvalidQueryMemberAttributeDiagnostic,
        DiagnosticKind.OverwrittenQueryInitializer => OverwrittenQueryInitializerDiagnostic,
        _ => null
    };

    /// <summary>
    /// Reports a [FromQuery] diagnostic. LN015-LN019 describe the query type, not the action, so a type used by
    /// several actions reports each of them once, naming the first action. Returns false for other diagnostics.
    /// </summary>
    private static bool ReportQueryDiagnostic(SourceProductionContext spc, DiagnosticInfo d, HashSet<string> reported)
    {
        if (QueryDiagnosticDescriptor(d.Kind) is not { } descriptor)
            return false;

        var span = d.Location.GetLineSpan();
        if (d.Kind == DiagnosticKind.InvalidFromQueryParameter ||
            reported.Add($"{d.Kind}|{span.Path}|{d.Location.SourceSpan}|{d.Arg0}"))
        {
            spc.ReportDiagnostic(Diagnostic.Create(descriptor, d.Location, d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4, d.Arg5));
        }
        return true;
    }

    /// <summary>
    /// Analyses every [FromQuery] parameter of the action. The value is null, after reporting LN014-LN018,
    /// when the parameter cannot be bound.
    /// </summary>
    private static Dictionary<int, QueryObject?> ExtractQueryObjects(
        IMethodSymbol method,
        MethodDeclarationSyntax methodSyntax,
        string controllerShortName,
        string methodName,
        INamedTypeSymbol? fromBodyAttrDef,
        INamedTypeSymbol? formRequest,
        List<DiagnosticInfo> diagnostics)
    {
        var result = new Dictionary<int, QueryObject?>();
        foreach (var param in method.Parameters)
        {
            var attr = FindAttribute(param, FromQueryAttributeName);
            if (attr is null)
                continue;

            var location = param.Locations.FirstOrDefault() ?? methodSyntax.Identifier.GetLocation();
            var problem = FromQueryParameterProblem(param, attr, fromBodyAttrDef);
            if (problem is not null)
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.InvalidFromQueryParameter, location,
                    param.Name, param.Type.ToDisplayString(), controllerShortName, methodName, problem));
                result[param.Ordinal] = null;
                continue;
            }

            result[param.Ordinal] = ExtractQueryObject(
                (INamedTypeSymbol)param.Type, param, location, $"{controllerShortName}.{methodName}", controllerShortName, methodName,
                formRequest, diagnostics);
        }
        return result;
    }

    private static string? FromQueryParameterProblem(IParameterSymbol param, AttributeData attr, INamedTypeSymbol? fromBodyAttrDef)
    {
        var type = param.Type;
        var typeFqn = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (typeFqn is RequestFqn or CancellationTokenFqn)
            return $"It is the {DisplayType(typeFqn)}, which is bound already. Remove [FromQuery]";
        if (fromBodyAttrDef is not null && param.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, fromBodyAttrDef)))
            return "It is also [FromBody]. A parameter has one source; remove one of the attributes";
        if (HasAttribute(param, CurrentUserAttributeName))
            return "It is also [CurrentUser]. A parameter has one source; remove one of the attributes";
        if (attr.NamedArguments.Any(static a => a.Key is "Name" or "InvalidMessage"))
            return "Name and InvalidMessage apply to members of the query type, not to the action parameter. Move them to the member they describe";
        if (type.SpecialType == SpecialType.System_String || type.TypeKind == TypeKind.Enum ||
            type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || ClassifyQueryKind(type, out _, out _) is not null)
            return "[FromQuery] binds a class or record, not a single value. Declare one with a property per query value, for example 'public sealed record ListQuery(int? Limit);', and take that";
        if (type.TypeKind == TypeKind.Struct)
            return "It is a struct. Declare the query type as a class or record";
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false })
            return "Its type cannot be constructed. Declare a concrete class or record";
        return null;
    }

    private static QueryObject? ExtractQueryObject(
        INamedTypeSymbol type,
        IParameterSymbol param,
        Location paramLocation,
        string actionName,
        string controllerShortName,
        string methodName,
        INamedTypeSymbol? formRequest,
        List<DiagnosticInfo> diagnostics,
        bool allowFiles = false)
    {
        var typeFqn = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var typeName = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        // The record copy constructor is not a way to build the type from a query string.
        var constructors = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .Where(c => !(type.IsRecord && c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .ToList();
        if (constructors.Count != 1)
        {
            // At the type when it is in source, so a type used by several actions reports it once.
            diagnostics.Add(new DiagnosticInfo(DiagnosticKind.NoQueryConstructor, type.Locations.FirstOrDefault(static l => l.IsInSource) ?? paramLocation,
                typeName, param.Name, controllerShortName, methodName,
                constructors.Count == 0 ? "it has no public constructor" : $"it has {constructors.Count} public constructors, so the binder cannot choose"));
            return null;
        }

        var constructor = constructors[0];
        // Declaration order, the most derived type first; an override or a `new` property hides the base one of the
        // same name. Names that differ only in case are different properties: both are bound, and LN017 reports
        // that they read the same key.
        var properties = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        var propertyOrder = new List<IPropertySymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                // A hidden base property is unsafe to emit: q.Name could assign a non-public
                // derived member even though the base declaration has a public setter.
                if (!seen.Add(member.Name) || member is not IPropertySymbol
                    { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } property)
                    continue;
                properties[property.Name] = property;
                propertyOrder.Add(property);
            }
        }

        var valid = true;
        var members = new List<QueryMember>();
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(ISymbol symbol, ITypeSymbol memberType, QueryAssign assign, AttributeData? memberAttr, IPropertySymbol? propertyToCheck)
        {
            var location = symbol.Locations.FirstOrDefault(static l => l.IsInSource) ?? paramLocation;
            var kind = ClassifyQueryKind(memberType, out var underlying, out var isNullableValue, allowFiles);
            if (kind is null)
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.UnsupportedQueryMember, location,
                    symbol.Name, memberType.ToDisplayString(), typeName, controllerShortName, methodName,
                    assign == QueryAssign.Constructor ? string.Empty : ", or make the property get-only so it is not bound"));
                valid = false;
                return;
            }

            var defaultKey = CamelCase(symbol.Name);
            string? name = null, invalidMessage = null;
            foreach (var named in memberAttr?.NamedArguments ?? ImmutableArray<KeyValuePair<string, TypedConstant>>.Empty)
            {
                var value = named.Value.Value as string;
                if (named.Key is not ("Name" or "InvalidMessage"))
                    continue;
                if (string.IsNullOrWhiteSpace(value))
                {
                    diagnostics.Add(new DiagnosticInfo(DiagnosticKind.InvalidQueryMemberAttribute, location,
                        symbol.Name, typeName, named.Key,
                        named.Key == "Name" ? $"the default key '{defaultKey}'" : "the default message", string.Empty));
                    valid = false;
                    return;
                }
                if (named.Key == "Name")
                    name = value;
                else
                    invalidMessage = value;
            }

            var key = name ?? defaultKey;
            if (keys.TryGetValue(key, out var other))
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.DuplicateQueryKey, location,
                    other, symbol.Name, typeName, key, actionName));
                valid = false;
                return;
            }
            keys[key] = symbol.Name;

            if (assign == QueryAssign.Init && symbol is IPropertySymbol { SetMethod.IsInitOnly: true } initProperty && HasInitializer(initProperty))
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.OverwrittenQueryInitializer, location, symbol.Name, typeName, key, string.Empty, string.Empty));

            // Names match case-insensitively, so of names that differ only in case the first declared wins.
            var enumNames = new EquatableArray<string>(kind == QueryKind.Enum
                ? underlying.GetMembers().OfType<IFieldSymbol>().Where(static f => f.IsConst).Select(static f => f.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>());
            members.Add(new QueryMember(
                symbol.Name,
                key,
                kind.Value,
                underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                isNullableValue,
                assign,
                symbol is IParameterSymbol { HasExplicitDefaultValue: true } optional
                    ? DefaultValueExpression(optional.ExplicitDefaultValue, underlying, kind.Value)
                    : "default",
                (kind == QueryKind.String || IsFileKind(kind.Value)) && memberType.NullableAnnotation != NullableAnnotation.Annotated,
                propertyToCheck is { NullableAnnotation: NullableAnnotation.NotAnnotated, GetMethod.DeclaredAccessibility: Accessibility.Public } &&
                    (kind == QueryKind.String || IsFileKind(kind.Value)) ? propertyToCheck.Name : null,
                invalidMessage ?? DefaultInvalidMessage(kind.Value, key, enumNames),
                invalidMessage ?? $"The {key} field may only be given once.",
                enumNames));
        }

        foreach (var ctorParam in constructor.Parameters)
        {
            // A positional record's property has the parameter's name; a class may differ in case (page / Page).
            var matching = properties.TryGetValue(ctorParam.Name, out var exact)
                ? exact
                : propertyOrder.FirstOrDefault(p => properties.ContainsKey(p.Name) && string.Equals(p.Name, ctorParam.Name, StringComparison.OrdinalIgnoreCase));
            var memberAttr = FindAttribute(ctorParam, FromQueryAttributeName) ?? (matching is null ? null : FindAttribute(matching, FromQueryAttributeName));
            Add(ctorParam, ctorParam.Type, QueryAssign.Constructor, memberAttr, matching);
            if (matching is not null)
                properties.Remove(matching.Name);
        }

        // Settable properties the constructor does not cover. A get-only property is computed, not bound.
        foreach (var property in propertyOrder)
        {
            if (!properties.ContainsKey(property.Name))
                continue;
            if (property.SetMethod is not { DeclaredAccessibility: Accessibility.Public })
                continue;
            // A required property must be set in the object initializer (CS9035), so it is bound like an init one.
            var assign = property.SetMethod.IsInitOnly || property.IsRequired ? QueryAssign.Init : QueryAssign.Set;
            Add(property, property.Type, assign, FindAttribute(property, FromQueryAttributeName), property);
        }

        if (!valid)
            return null;

        var isForm = formRequest is not null && type.AllInterfaces.Contains(formRequest, SymbolEqualityComparer.Default);
        var hasFile = members.Any(static m => IsFileKind(m.Kind));
        return new QueryObject(typeFqn, isForm, new EquatableArray<QueryMember>(members.ToArray()), hasFile);
    }

    private static bool HasInitializer(IPropertySymbol property)
        => property.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null });

    /// <summary>A constructor parameter's default value as a C# expression, so a missing key keeps it.</summary>
    private static string DefaultValueExpression(object? value, ITypeSymbol underlying, QueryKind kind)
    {
        var fqn = underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return value switch
        {
            null => "default",
            string text => SymbolDisplay.FormatLiteral(text, true),
            _ when kind == QueryKind.Enum => $"({fqn})({SymbolDisplay.FormatPrimitive(value, quoteStrings: false, useHexadecimalNumbers: false)})",
            bool flag => flag ? "true" : "false",
            double number when double.IsNaN(number) => "double.NaN",
            double number when double.IsPositiveInfinity(number) => "double.PositiveInfinity",
            double number when double.IsNegativeInfinity(number) => "double.NegativeInfinity",
            double number => $"{number.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}d",
            decimal number => $"{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}m",
            int number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long number => $"{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}L",
            _ => $"({fqn})({SymbolDisplay.FormatPrimitive(value, quoteStrings: false, useHexadecimalNumbers: false)})"
        };
    }

    private static AttributeData? FindAttribute(ISymbol symbol, string attributeName)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass is { } cls &&
            cls.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == attributeName);

    private static QueryKind? ClassifyQueryKind(ITypeSymbol type, out ITypeSymbol underlying, out bool isNullableValue, bool allowFiles = false)
    {
        isNullableValue = false;
        underlying = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            isNullableValue = true;
            underlying = nullable.TypeArguments[0];
        }

        switch (underlying.SpecialType)
        {
            case SpecialType.System_String: return isNullableValue ? null : QueryKind.String;
            case SpecialType.System_Boolean: return QueryKind.Boolean;
            case SpecialType.System_Int32: return QueryKind.Int32;
            case SpecialType.System_Int64: return QueryKind.Int64;
            case SpecialType.System_Decimal: return QueryKind.Decimal;
            case SpecialType.System_Double: return QueryKind.Double;
        }

        if (underlying.TypeKind == TypeKind.Enum)
            return QueryKind.Enum;

        var fqn = underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (allowFiles && !isNullableValue)
        {
            if (fqn == "global::Microsoft.AspNetCore.Http.IFormFile")
                return QueryKind.FormFile;
            if (fqn == "global::LaraNet.Core.Validation.ValidationFile")
                return QueryKind.ValidationFile;
            if (fqn == "global::Microsoft.AspNetCore.Http.IFormFileCollection")
                return QueryKind.FormFileCollection;
            if (underlying is IArrayTypeSymbol { IsSZArray: true } array &&
                array.ElementType.NullableAnnotation != NullableAnnotation.Annotated)
            {
                var elemFqn = array.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (elemFqn == "global::Microsoft.AspNetCore.Http.IFormFile")
                    return QueryKind.FormFileArray;
                if (elemFqn == "global::LaraNet.Core.Validation.ValidationFile")
                    return QueryKind.ValidationFileArray;
            }
            if (underlying is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } generic &&
                generic.TypeArguments[0].NullableAnnotation != NullableAnnotation.Annotated)
            {
                var defFqn = generic.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var elemFqn = generic.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (defFqn is "global::System.Collections.Generic.IReadOnlyList<T>"
                    or "global::System.Collections.Generic.IReadOnlyCollection<T>"
                    or "global::System.Collections.Generic.IEnumerable<T>")
                {
                    if (elemFqn == "global::Microsoft.AspNetCore.Http.IFormFile")
                        return QueryKind.FormFileArray;
                    if (elemFqn == "global::LaraNet.Core.Validation.ValidationFile")
                        return QueryKind.ValidationFileArray;
                }
                else if (defFqn is "global::System.Collections.Generic.List<T>"
                    or "global::System.Collections.Generic.IList<T>"
                    or "global::System.Collections.Generic.ICollection<T>")
                {
                    if (elemFqn == "global::Microsoft.AspNetCore.Http.IFormFile")
                        return QueryKind.FormFileList;
                    if (elemFqn == "global::LaraNet.Core.Validation.ValidationFile")
                        return QueryKind.ValidationFileList;
                }
            }
        }

        return fqn switch
        {
            "global::System.Guid" => QueryKind.Guid,
            "global::System.DateOnly" => QueryKind.DateOnly,
            "global::System.DateTimeOffset" => QueryKind.DateTimeOffset,
            _ => null
        };
    }

    /// <summary>M14: the dispatchers' helper for validation messages in the request's locale.</summary>
    private const string LocalizedValidationFqn = "global::LaraNet.Core.Localization.LocalizedValidation";

    /// <summary>
    /// M14: the expression of a binding message. A default message is read from validation.json in the request's
    /// locale (Laravel's rule line where its English text is the same, else a LaraNet <c>validation.binding</c>
    /// line), with the literal English as the text when no translator is registered; an InvalidMessage given in
    /// code stays a literal.
    /// </summary>
    private static string InvalidMessageExpression(QueryMember m)
    {
        var english = SymbolDisplay.FormatLiteral(m.InvalidMessage, true);
        if (m.InvalidMessage != DefaultInvalidMessage(m.Kind, m.Key, m.EnumNames))
            return english;
        var (rule, line, replaceName, replaceValue) = m.Kind switch
        {
            QueryKind.Boolean => ("boolean", null, null, null),
            QueryKind.Int32 or QueryKind.Int64 => ("integer", "validation.binding.integer", null, null),
            QueryKind.Decimal or QueryKind.Double => ("numeric", null, null, null),
            QueryKind.Guid => ("uuid", "validation.binding.uuid", null, null),
            QueryKind.DateOnly => ("date_format", "validation.binding.date_format", "format", "yyyy-MM-dd"),
            QueryKind.DateTimeOffset => ("date_format", "validation.binding.date_time_format", "format", "yyyy-MM-ddTHH:mm:ssZ"),
            QueryKind.Enum => ("enum", "validation.binding.enum", "values", string.Join(", ", m.EnumNames.AsEnumerable().Select(static n => CamelCase(n)))),
            _ => ("invalid", (string?)"validation.binding.invalid", (string?)null, (string?)null),
        };
        string Literal(string? value) => value is null ? "null" : SymbolDisplay.FormatLiteral(value, true);
        return $"{LocalizedValidationFqn}.Message(request, {english}, {Literal(rule)}, {Literal(line)}, {SymbolDisplay.FormatLiteral(m.Key, true)}, {Literal(replaceName)}, {Literal(replaceValue)})";
    }

    private static string DefaultInvalidMessage(QueryKind kind, string key, EquatableArray<string> enumNames) => kind switch
    {
        QueryKind.Boolean => $"The {key} field must be true or false.",
        QueryKind.Int32 or QueryKind.Int64 => $"The {key} field must be a whole number.",
        QueryKind.Decimal or QueryKind.Double => $"The {key} field must be a number.",
        QueryKind.Guid => $"The {key} field must be a GUID.",
        QueryKind.DateOnly => $"The {key} field must be a date (yyyy-MM-dd).",
        QueryKind.DateTimeOffset => $"The {key} field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).",
        QueryKind.Enum => $"The {key} field must be one of: {string.Join(", ", enumNames.AsEnumerable().Select(static n => CamelCase(n)))}.",
        _ => $"The {key} field is invalid."
    };

    /// <summary>The camelCase rule of System.Text.Json's JsonNamingPolicy.CamelCase: "URLValue" becomes "urlValue".</summary>
    private static string CamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
            return name;

        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
                break;

            var hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (chars[i + 1] == ' ')
                    chars[i] = char.ToLowerInvariant(chars[i]);
                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }

    private static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    /// <summary>
    /// Emits the binding of one [FromQuery] parameter into <paramref name="localVar"/>. A binding error leaves the
    /// member at its default; the 422 (merged with Validate() for an IFormRequest) is returned once every member is read.
    /// </summary>
    private static void EmitQueryBinding(StringBuilder sb, string localVar, QueryObject query, Func<string, string> returnStatement, string? form = null)
    {
        var errors = $"{localVar}Errors";
        sb.AppendLine($"        {ErrorsTypeFqn}? {errors} = null;");

        // Constructor and init members are read into locals first; a settable property is assigned after
        // construction, and only when its key is present, so its initializer is kept otherwise.
        for (var j = 0; j < query.Members.Length; j++)
        {
            var m = query.Members[j];
            if (m.Assign == QueryAssign.Set)
                continue;
            var localType = m.Kind switch
            {
                QueryKind.String => "string?",
                QueryKind.FormFile => "global::Microsoft.AspNetCore.Http.IFormFile?",
                QueryKind.ValidationFile => "global::LaraNet.Core.Validation.ValidationFile?",
                QueryKind.FormFileArray => "global::Microsoft.AspNetCore.Http.IFormFile[]?",
                QueryKind.FormFileList => "global::System.Collections.Generic.List<global::Microsoft.AspNetCore.Http.IFormFile>?",
                QueryKind.FormFileCollection => "global::Microsoft.AspNetCore.Http.IFormFileCollection?",
                QueryKind.ValidationFileArray => "global::LaraNet.Core.Validation.ValidationFile[]?",
                QueryKind.ValidationFileList => "global::System.Collections.Generic.List<global::LaraNet.Core.Validation.ValidationFile>?",
                _ => m.IsNullableValue ? m.TypeFqn + "?" : m.TypeFqn
            };
            sb.AppendLine($"        {localType} {localVar}m{j} = {m.DefaultValue};");
            EmitQueryMember(sb, localVar, j, m, errors, $"{localVar}m{j}", form);
        }

        // A missing string reaches a non-nullable member as null. For an IFormRequest the check after Validate()
        // below turns that into a 422; otherwise declare the member string?.
        string Arg(int j) => query.Members[j].IsNonNullableString ? $"{localVar}m{j}!" : $"{localVar}m{j}";
        var ctorArgs = Enumerable.Range(0, query.Members.Length).Where(j => query.Members[j].Assign == QueryAssign.Constructor).Select(Arg);
        var initializers = Enumerable.Range(0, query.Members.Length).Where(j => query.Members[j].Assign == QueryAssign.Init)
            .Select(j => $"{EscapeIdentifier(query.Members[j].Name)} = {Arg(j)}")
            .ToList();
        var construct = $"new {query.TypeFqn}({string.Join(", ", ctorArgs)})";
        if (initializers.Count > 0)
            construct += " { " + string.Join(", ", initializers) + " }";
        sb.AppendLine($"        var {localVar} = {construct};");

        for (var j = 0; j < query.Members.Length; j++)
        {
            var m = query.Members[j];
            if (m.Assign == QueryAssign.Set)
                EmitQueryMember(sb, localVar, j, m, errors, $"{localVar}.{EscapeIdentifier(m.Name)}", form);
        }

        if (query.IsForm)
        {
            if (!EmitQueryRequiredMemberCheck(sb, localVar, query, errors, returnStatement))
                sb.AppendLine($"        if ({LocalizedValidationFqn}.ValidateQuery({localVar}, request, {errors}) is {{ }} {localVar}Error) " + returnStatement($"{localVar}Error"));
        }
        else
            sb.AppendLine($"        if ({errors} is not null) " + returnStatement($"{QueryBindingFqn}.Failed({errors})"));
    }

    // Validate may normalize values or supply defaults. Check the instance the action will receive.
    // For constructor parameters without a readable property, only the input is observable.
    private static bool EmitQueryRequiredMemberCheck(StringBuilder sb, string localVar, QueryObject query, string errors, Func<string, string> returnStatement)
    {
        var tests = new List<(string Value, QueryMember Member)>();
        for (var j = 0; j < query.Members.Length; j++)
        {
            var m = query.Members[j];
            if (m.RequiredProperty is { } property)
                tests.Add(($"{localVar}.{EscapeIdentifier(property)}", m));
            else if (m.IsNonNullableString && m.Assign == QueryAssign.Constructor)
                tests.Add(($"{localVar}m{j}", m));
        }
        if (tests.Count == 0)
            return false;

        var missing = $"{localVar}Missing";
        sb.AppendLine($"        var {missing} = {LocalizedValidationFqn}.ValidateAndMerge({localVar}, request, {errors});");
        sb.AppendLine($"        if ({string.Join(" || ", tests.Select(static t => t.Value + " is null"))})");
        sb.AppendLine("        {");
        // Validate may return a shared dictionary. Copy only on the required-error path.
        sb.AppendLine($"            if ({missing} is not null) {missing} = new({missing}, global::System.StringComparer.Ordinal);");
        foreach (var (value, m) in tests)
        {
            sb.AppendLine($"            if ({value} is null) {QueryBindingFqn}.AddError(ref {missing}, {SymbolDisplay.FormatLiteral(m.Key, true)}, " +
                $"{LocalizedValidationFqn}.Message(request, {SymbolDisplay.FormatLiteral($"The {m.Key} field is required.", true)}, \"required\", null, {SymbolDisplay.FormatLiteral(m.Key, true)}));");
        }
        sb.AppendLine("        }");
        sb.AppendLine($"        if ({missing} is not null) " + returnStatement($"{QueryBindingFqn}.Failed({missing})"));
        return true;
    }

    /// <summary>
    /// Reads one member. <paramref name="form"/> is null for the query string, or the expression of an
    /// <c>IFormCollection</c> when an M9 web form is bound with the same rules.
    /// </summary>
    private static void EmitQueryMember(StringBuilder sb, string localVar, int j, QueryMember m, string errors, string target, string? form = null)
    {
        var raw = $"{localVar}v{j}";
        var parsed = $"{localVar}t{j}";
        var key = SymbolDisplay.FormatLiteral(m.Key, true);
        if (m.Kind is QueryKind.FormFile or QueryKind.ValidationFile)
        {
            var fileMethod = m.Kind == QueryKind.FormFile ? "TryGetFile" : "TryGetValidationFile";
            // A repeated plain key keeps the last file, as PHP does; the message is for files sent as an array
            // (avatar[]), Laravel's "file" rule line unless the member sets its own InvalidMessage.
            var notAFile = m.RepeatedMessage == $"The {m.Key} field may only be given once."
                ? $"{LocalizedValidationFqn}.Message(request, {SymbolDisplay.FormatLiteral($"The {m.Key} field must be a file.", true)}, \"file\", null, {key})"
                : SymbolDisplay.FormatLiteral(m.RepeatedMessage, true);
            sb.AppendLine($"        if (global::LaraNet.Core.Web.FormBinding.{fileMethod}({form}, {key}, {notAFile}, ref {errors}, out var {raw}))");
            sb.AppendLine($"            {target} = {raw};");
            return;
        }
        if (IsFileKind(m.Kind))
        {
            var filesMethod = m.Kind switch
            {
                QueryKind.FormFileArray => "TryGetFiles",
                QueryKind.FormFileList => "TryGetFileList",
                QueryKind.FormFileCollection => "TryGetFileCollection",
                QueryKind.ValidationFileArray => "TryGetValidationFiles",
                QueryKind.ValidationFileList => "TryGetValidationFileList",
                _ => throw new InvalidOperationException()
            };
            sb.AppendLine($"        if (global::LaraNet.Core.Web.FormBinding.{filesMethod}({form}, {key}, ref {errors}, out var {raw}))");
            sb.AppendLine($"            {target} = {raw};");
            return;
        }
        var addError = $"{QueryBindingFqn}.AddError(ref {errors}, {key}, {InvalidMessageExpression(m)});";

        // M14: the default repeated-key message is localized (and read only when the key is repeated).
        var localizedRepeat = m.RepeatedMessage == $"The {m.Key} field may only be given once.";
        var read = (form is null, localizedRepeat) switch
        {
            (true, true) => $"{LocalizedValidationFqn}.TryGetQuery(request, ",
            (false, true) => $"{LocalizedValidationFqn}.TryGetForm(request, {form}, ",
            (true, false) => $"{QueryBindingFqn}.TryGet(request, ",
            _ => $"global::LaraNet.Core.Web.FormBinding.TryGet({form}, ",
        };
        sb.AppendLine($"        if ({read}{key}, {SymbolDisplay.FormatLiteral(m.RepeatedMessage, true)}, ref {errors}, out var {raw}))");
        sb.AppendLine("        {");
        switch (m.Kind)
        {
            case QueryKind.String:
                sb.AppendLine($"            {target} = {raw};");
                break;
            case QueryKind.Enum:
                // Names only, case-insensitive. Enum.TryParse would also accept numbers and comma lists.
                var prefix = "if";
                foreach (var name in m.EnumNames.AsEnumerable())
                {
                    sb.AppendLine($"            {prefix} (string.Equals({raw}, {SymbolDisplay.FormatLiteral(name, true)}, global::System.StringComparison.OrdinalIgnoreCase)) {target} = {m.TypeFqn}.{EscapeIdentifier(name)};");
                    prefix = "else if";
                }
                sb.AppendLine(m.EnumNames.Length == 0 ? $"            {addError}" : $"            else {addError}");
                break;
            default:
                sb.AppendLine($"            if ({QueryBindingFqn}.TryParse{m.Kind}({raw}, out var {parsed})) {target} = {parsed};");
                sb.AppendLine($"            else {addError}");
                break;
        }
        sb.AppendLine("        }");
    }
}
