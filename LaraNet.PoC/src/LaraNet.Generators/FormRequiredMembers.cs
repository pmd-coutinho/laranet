using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LaraNet.Generators;

/// <summary>
/// A public instance property of an IFormRequest body that is a non-nullable reference type and that
/// System.Text.Json can set. JsonName is the [JsonPropertyName] value, or null to use the naming policy.
/// </summary>
internal readonly record struct FormRequiredMember(string ClrName, string? JsonName);

internal static class FormRequiredMembers
{
    private const string JsonPropertyNameAttributeFqn = "global::System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string JsonIgnoreAttributeFqn = "global::System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonIncludeAttributeFqn = "global::System.Text.Json.Serialization.JsonIncludeAttribute";
    private const string JsonConstructorAttributeFqn = "global::System.Text.Json.Serialization.JsonConstructorAttribute";
    private const string JsonExtensionDataAttributeFqn = "global::System.Text.Json.Serialization.JsonExtensionDataAttribute";

    /// <summary>
    /// The members the dispatcher checks for null after Validate(): every property or field of the body type that
    /// System.Text.Json can set, that the generated code can read, and whose deciding declaration is a
    /// non-nullable reference type. Base type first, then declaration order.
    /// JSON can set a member when it is
    /// - a public property with a public setter or init accessor, or a property with any setter and [JsonInclude];
    /// - a [JsonInclude] field that is not readonly (plain public fields are skipped: IncludeFields is off by default);
    /// - a public or [JsonInclude] property, or a [JsonInclude] field, matched by a parameter of the constructor JSON
    ///   uses: the [JsonConstructor] one at any accessibility; otherwise the public parameterless one (no parameters
    ///   bind); otherwise the only public one; otherwise none.
    /// Skipped: nullable or oblivious annotations, value types, [JsonIgnore] (Always), [JsonExtensionData],
    /// indexers and statics.
    /// The deciding declaration of a name is the first one JSON sees walking from the most-derived type (public or
    /// [JsonInclude]): an override that tightens a nullable base member is required, a `new string? Name` hiding a
    /// required one is not, and a `private new` member leaves the base property in play.
    /// </summary>
    public static EquatableArray<FormRequiredMember> Collect(ITypeSymbol formType, IAssemblySymbol within)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var t = formType as INamedTypeSymbol; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            chain.Add(t);
        if (chain.Count == 0)
            return default;

        var ctorParameters = ConstructorParameters(chain[0]);

        // The deciding declaration of each name, the most-derived type first.
        var deciding = new Dictionary<string, ISymbol>(StringComparer.Ordinal);
        foreach (var type in chain)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is not (IPropertySymbol or IFieldSymbol) || member.IsStatic || member.IsImplicitlyDeclared ||
                    member is IPropertySymbol { IsIndexer: true } || deciding.ContainsKey(member.Name))
                    continue;
                // JSON does not see a non-public declaration without [JsonInclude]; it binds the next one of that
                // name (a `private new` member leaves the public base property in play).
                if (member.DeclaredAccessibility != Accessibility.Public && !HasAttribute(member, JsonIncludeAttributeFqn))
                    continue;
                deciding[member.Name] = member;
            }
        }

        // Output order: base type first, each name where it is first declared.
        var members = new List<FormRequiredMember>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            foreach (var member in chain[i].GetMembers())
            {
                if (!deciding.TryGetValue(member.Name, out var symbol) || !emitted.Add(member.Name))
                    continue;
                if (IsRequired(symbol, ctorParameters, within))
                    members.Add(new FormRequiredMember(symbol.Name, JsonPropertyName(symbol)));
            }
        }

        return new EquatableArray<FormRequiredMember>(members.ToArray());
    }

    private static bool IsRequired(ISymbol symbol, HashSet<string> ctorParameters, IAssemblySymbol within)
    {
        var include = HasAttribute(symbol, JsonIncludeAttributeFqn);
        if (IsIgnored(symbol) || (symbol.DeclaredAccessibility != Accessibility.Public && !include))
            return false;

        var byConstructor = ctorParameters.Contains(symbol.Name);
        switch (symbol)
        {
            case IPropertySymbol prop:
                if (!prop.Type.IsReferenceType || prop.NullableAnnotation != NullableAnnotation.NotAnnotated ||
                    prop.GetMethod is not { } getter || !IsAccessible(getter, within))
                    return false;
                return byConstructor ||
                       prop.SetMethod is { DeclaredAccessibility: Accessibility.Public } ||
                       (include && prop.SetMethod is not null);
            case IFieldSymbol field:
                if (field.IsConst || !field.Type.IsReferenceType || field.NullableAnnotation != NullableAnnotation.NotAnnotated ||
                    !IsAccessible(field, within))
                    return false;
                // System.Text.Json reads a field only with [JsonInclude] (or IncludeFields, which is not checked).
                return include && (byConstructor || !field.IsReadOnly);
            default:
                return false;
        }
    }

    // A member the generated code (in the compilation's assembly) can read; a private [JsonInclude] member
    // is set by JSON but the action cannot see it either.
    private static bool IsAccessible(ISymbol symbol, IAssemblySymbol within)
        => symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => true,
            Accessibility.Internal or Accessibility.ProtectedOrInternal => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, within) ||
                                                                           symbol.ContainingAssembly.GivesAccessTo(within),
            _ => false
        };

    // System.Text.Json binds parameters to members by name, ignoring case.
    // The constructor System.Text.Json uses: the [JsonConstructor] one at any accessibility; otherwise the public
    // parameterless one (then no parameters bind); otherwise the only public one; otherwise none.
    private static HashSet<string> ConstructorParameters(INamedTypeSymbol type)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var marked = type.InstanceConstructors.Where(static c => HasAttribute(c, JsonConstructorAttributeFqn)).ToList();
        IMethodSymbol? constructor = null;
        if (marked.Count == 1)
            constructor = marked[0];
        else if (marked.Count == 0)
        {
            var publicConstructors = type.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
            constructor = publicConstructors.FirstOrDefault(static c => c.Parameters.Length == 0)
                          ?? (publicConstructors.Count == 1 ? publicConstructors[0] : null);
        }

        foreach (var parameter in constructor?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty)
            names.Add(parameter.Name);
        return names;
    }

    /// <summary>The member access for generated code, escaped when the name is a keyword.</summary>
    public static string Identifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string? JsonPropertyName(ISymbol symbol)
    {
        foreach (var attr in Attributes(symbol))
        {
            if (attr.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == JsonPropertyNameAttributeFqn &&
                attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is string name)
                return name;
        }
        return null;
    }

    private static bool IsIgnored(ISymbol symbol)
    {
        foreach (var attr in Attributes(symbol))
        {
            var name = attr.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (name == JsonExtensionDataAttributeFqn)
                return true;
            if (name != JsonIgnoreAttributeFqn)
                continue;
            // JsonIgnoreCondition.Always (the default) is 1; the other conditions only affect writing.
            var condition = attr.NamedArguments.FirstOrDefault(static a => a.Key == "Condition").Value;
            if (condition.Value is null || condition.Value is int and 1)
                return true;
        }
        return false;
    }

    private static bool HasAttribute(ISymbol symbol, string fqn)
        => Attributes(symbol).Any(a => a.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == fqn);

    // Reflection reads a property's attributes with inheritance, so an override keeps its base declaration's.
    private static IEnumerable<AttributeData> Attributes(ISymbol symbol)
    {
        for (var current = symbol; current is not null; current = (current as IPropertySymbol)?.OverriddenProperty)
        {
            foreach (var attr in current.GetAttributes())
                yield return attr;
        }
    }
}
