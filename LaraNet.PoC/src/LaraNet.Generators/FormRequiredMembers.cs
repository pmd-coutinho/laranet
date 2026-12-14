using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LaraNet.Generators;

/// <summary>
/// A public instance property of an IFormRequest body that is a non-nullable reference type and that
/// System.Text.Json can set. JsonName is the [JsonPropertyName] value, or null to use the naming policy.
/// </summary>
internal readonly record struct FormRequiredMember(string ClrName, string? JsonName);

/// <summary>An array with value equality, so incremental models that hold one still compare equal.</summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>> where T : IEquatable<T>
{
    private readonly T[]? _items;

    public EquatableArray(T[] items) => _items = items;

    public int Length => _items?.Length ?? 0;

    public T this[int index] => _items![index];

    public IEnumerable<T> AsEnumerable() => _items ?? Enumerable.Empty<T>();

    public bool Equals(EquatableArray<T> other)
    {
        if (Length != other.Length)
            return false;
        for (var i = 0; i < Length; i++)
        {
            if (!_items![i].Equals(other._items![i]))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = 17;
        for (var i = 0; i < Length; i++)
            hash = unchecked(hash * 31 + _items![i].GetHashCode());
        return hash;
    }
}

internal static class FormRequiredMembers
{
    private const string JsonPropertyNameAttributeFqn = "global::System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string JsonIgnoreAttributeFqn = "global::System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonExtensionDataAttributeFqn = "global::System.Text.Json.Serialization.JsonExtensionDataAttribute";

    /// <summary>
    /// The members the dispatcher checks for null after Validate(), base type first, in declaration order.
    /// Skipped: nullable or oblivious annotations, value types, members JSON never sets (no public setter and
    /// no matching constructor parameter, [JsonIgnore], [JsonExtensionData]) and indexers.
    /// </summary>
    public static EquatableArray<FormRequiredMember> Collect(ITypeSymbol formType)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var t = formType as INamedTypeSymbol; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            chain.Insert(0, t);

        var members = new List<FormRequiredMember>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in chain)
        {
            var ctorParameters = new HashSet<string>(
                type.InstanceConstructors
                    .Where(static c => c.DeclaredAccessibility == Accessibility.Public)
                    .SelectMany(static c => c.Parameters)
                    .Select(static p => p.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (var member in type.GetMembers())
            {
                if (member is not IPropertySymbol prop ||
                    prop.IsStatic || prop.IsIndexer || prop.IsOverride ||
                    prop.DeclaredAccessibility != Accessibility.Public ||
                    prop.GetMethod is not { DeclaredAccessibility: Accessibility.Public } ||
                    !prop.Type.IsReferenceType ||
                    prop.NullableAnnotation != NullableAnnotation.NotAnnotated)
                    continue;

                var settable = prop.SetMethod is { DeclaredAccessibility: Accessibility.Public } || ctorParameters.Contains(prop.Name);
                if (!settable || IsIgnored(prop) || !seen.Add(prop.Name))
                    continue;

                members.Add(new FormRequiredMember(prop.Name, JsonPropertyName(prop)));
            }
        }

        return new EquatableArray<FormRequiredMember>(members.ToArray());
    }

    /// <summary>The member access for generated code, escaped when the name is a keyword.</summary>
    public static string Identifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string? JsonPropertyName(IPropertySymbol prop)
    {
        foreach (var attr in prop.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == JsonPropertyNameAttributeFqn &&
                attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is string name)
                return name;
        }
        return null;
    }

    private static bool IsIgnored(IPropertySymbol prop)
    {
        foreach (var attr in prop.GetAttributes())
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
}
