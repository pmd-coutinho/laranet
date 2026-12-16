using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using LaraNet.Generators.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Inertia;

/// <summary>
/// M11: implements <c>IInertiaPage</c> / <c>IInertiaProps</c> for classes marked <c>[InertiaPage("Name")]</c>,
/// <c>[InertiaProps]</c> or <c>[InertiaSharedProps]</c>, and writes the TypeScript types of their props. The
/// TypeScript is embedded in the assembly (<c>AssemblyMetadata("LaraNet.Inertia.TypeScript", ...)</c> and
/// <c>LaraNet.Generated.InertiaTypeScript.Source</c>); the <c>LaraNetInertiaTypesOutput</c> MSBuild target writes it
/// to a <c>.d.ts</c> file after the build, so a Vue page that reads a renamed prop fails <c>vue-tsc</c>.
/// </summary>
[Generator]
public sealed class InertiaPageGenerator : IIncrementalGenerator
{
    public const string TypeScriptMetadataKey = "LaraNet.Inertia.TypeScript";
    public const string BeginMarker = "// <laranet-inertia-types>";
    public const string EndMarker = "// </laranet-inertia-types>";

    private const string Ns = "LaraNet.Core.Inertia";

    private static readonly DiagnosticDescriptor NotPartial = Descriptor("LN120", "Inertia page model must be partial",
        "'{0}' is marked [{1}] and must be declared partial, so the generator can implement its props");
    private static readonly DiagnosticDescriptor DuplicateComponent = Descriptor("LN121", "Two Inertia pages render the same component",
        "The component '{0}' is rendered by both '{1}' and '{2}'");
    private static readonly DiagnosticDescriptor Unsupported = Descriptor("LN122", "Unsupported Inertia page model",
        "'{0}' cannot be an Inertia page or props model: {1}");
    private static readonly DiagnosticDescriptor DuplicateShared = Descriptor("LN123", "More than one shared props or flash type",
        "Only one class may be marked [{0}]; found '{1}' and '{2}'");

    private static DiagnosticDescriptor Descriptor(string id, string title, string format)
        => new(id, title, format, "LaraNet.Inertia", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var pages = Collect(context, Ns + ".InertiaPageAttribute", "page");
        var groups = Collect(context, Ns + ".InertiaPropsAttribute", "props");
        var shared = Collect(context, Ns + ".InertiaSharedPropsAttribute", "shared");
        var flash = Collect(context, Ns + ".InertiaFlashDataAttribute", "flash");

        var all = pages.Collect()
            .Combine(groups.Collect())
            .Combine(shared.Collect())
            .Combine(flash.Collect())
            .Select(static (pair, _) => new EquatableArray<TypeModel>(
                pair.Left.Left.Left.Concat(pair.Left.Left.Right).Concat(pair.Left.Right).Concat(pair.Right)
                    .OrderBy(static m => m.Kind, StringComparer.Ordinal).ThenBy(static m => m.Key, StringComparer.Ordinal).ToArray()));

        // M14: the translation files, for the TranslationKey union of a [ShareTranslations] shared prop.
        var langOptions = context.AnalyzerConfigOptionsProvider.Select(static (provider, _) =>
        {
            provider.GlobalOptions.TryGetValue("build_property.LaraNetLangRoot", out var langRoot);
            provider.GlobalOptions.TryGetValue("build_property.LaraNetFallbackLocale", out var fallback);
            return (Root: langRoot?.Trim() ?? string.Empty, Fallback: string.IsNullOrWhiteSpace(fallback) ? "en" : fallback!.Trim());
        });
        var translations = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Combine(langOptions)
            .Select(static (pair, ct) => TranslationFile.Create(pair.Left.Path, pair.Left.GetText(ct)?.ToString() ?? string.Empty, pair.Right.Root))
            .Where(static file => file is not null && file.Error is null)
            .Select(static (file, _) => file!)
            .Collect()
            .Combine(langOptions)
            .Select(static (pair, _) => new TranslationSet(pair.Right.Fallback, pair.Left.OrderBy(static f => f.Path, StringComparer.Ordinal).ToEquatableArray()));

        context.RegisterSourceOutput(all.Combine(translations), static (spc, pair) => Emit(spc, pair.Left, pair.Right));
    }

    private static IncrementalValuesProvider<TypeModel> Collect(IncrementalGeneratorInitializationContext context, string attribute, string kind)
        => context.SyntaxProvider.ForAttributeWithMetadataName(
            attribute,
            static (node, _) => node is TypeDeclarationSyntax,
            (ctx, ct) => TypeModel.Create(ctx, kind, ct));

    // ------------------------------------------------------------------------------------------------ output

    private static void Emit(SourceProductionContext spc, EquatableArray<TypeModel> models, TranslationSet translations)
    {
        var components = new Dictionary<string, TypeModel>(StringComparer.Ordinal);
        TypeModel? sharedType = null;
        TypeModel? flashType = null;
        foreach (var model in models)
        {
            if (model.Error is { } error)
            {
                spc.ReportDiagnostic(Diagnostic.Create(error.Partial ? NotPartial : Unsupported, model.Location?.ToLocation(), model.Display, error.Message));
                continue;
            }
            if (model.Kind == "page")
            {
                if (components.TryGetValue(model.Component, out var other))
                    spc.ReportDiagnostic(Diagnostic.Create(DuplicateComponent, model.Location?.ToLocation(), model.Component, other.Display, model.Display));
                else
                    components[model.Component] = model;
            }
            else if (model.Kind == "shared")
            {
                if (sharedType is not null)
                    spc.ReportDiagnostic(Diagnostic.Create(DuplicateShared, model.Location?.ToLocation(), "InertiaSharedProps", sharedType.Display, model.Display));
                sharedType ??= model;
            }
            else if (model.Kind == "flash")
            {
                if (flashType is not null)
                    spc.ReportDiagnostic(Diagnostic.Create(DuplicateShared, model.Location?.ToLocation(), "InertiaFlashData", flashType.Display, model.Display));
                flashType ??= model;
            }

            if (model.Kind != "flash")
                spc.AddSource(model.HintName, model.Source);
        }

        var valid = models.Where(static m => m.Error is null).ToList();
        if (valid.Count == 0)
            return;
        var typescript = TypeScript(valid, sharedType, flashType, translations);
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine($"[assembly: global::System.Reflection.AssemblyMetadata({Literal(TypeScriptMetadataKey)}, {Literal(typescript)})]");
        source.AppendLine("namespace LaraNet.Generated");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>The TypeScript types of the Inertia page models in this assembly.</summary>");
        source.AppendLine("    internal static class InertiaTypeScript");
        source.AppendLine("    {");
        source.AppendLine($"        public const string Source = {Literal(typescript)};");
        source.AppendLine("    }");
        source.AppendLine("}");
        spc.AddSource("LaraNet.Inertia.TypeScript.g.cs", source.ToString());
    }

    private static string TypeScript(List<TypeModel> models, TypeModel? shared, TypeModel? flash, TranslationSet translations)
    {
        // Every interface any model needs, once, named by its C# name (qualified only when two share it).
        var interfaces = new Dictionary<string, TsInterface>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            foreach (var declared in model.Interfaces)
            {
                if (!interfaces.ContainsKey(declared.Key))
                    interfaces[declared.Key] = declared;
            }
        }
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in interfaces.Values.GroupBy(static i => i.Name, StringComparer.Ordinal))
        {
            var members = group.OrderBy(static i => i.Key, StringComparer.Ordinal).ToList();
            if (members.Count == 1)
            {
                names[members[0].Key] = members[0].Name;
                continue;
            }
            for (var i = 0; i < members.Count; i++)
                names[members[i].Key] = members[i].Qualifier + members[i].Name + (i == 0 ? string.Empty : i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        string Resolve(string text)
        {
            var builder = new StringBuilder(text.Length);
            var i = 0;
            while (i < text.Length)
            {
                var start = text.IndexOf(TsInterface.RefStart, i);
                if (start < 0)
                {
                    builder.Append(text, i, text.Length - i);
                    break;
                }
                builder.Append(text, i, start - i);
                var end = text.IndexOf(TsInterface.RefEnd, start + 1);
                var key = text.Substring(start + 1, end - start - 1);
                builder.Append(names.TryGetValue(key, out var name) ? name : "unknown");
                i = end + 1;
            }
            return builder.ToString();
        }

        var ts = new StringBuilder();
        ts.Append(BeginMarker).Append('\n');
        ts.Append("// Generated by LaraNet from the C# Inertia models ([InertiaPage], [InertiaProps], [InertiaSharedProps],\n");
        ts.Append("// [InertiaFlashData]). Do not edit: change the C# types and rebuild.\n");
        ts.Append("import '@inertiajs/core'\n");
        foreach (var declared in interfaces.Values.OrderBy(i => names[i.Key], StringComparer.Ordinal))
        {
            ts.Append('\n');
            if (declared.Comment is { Length: > 0 } comment)
                ts.Append("/** ").Append(comment).Append(" */\n");
            ts.Append("export interface ").Append(names[declared.Key]).Append(" {\n");
            ts.Append(Resolve(declared.Body));
            ts.Append("}\n");
        }

        ts.Append("\n/** Each page component and the type of its props. */\n");
        ts.Append("export interface InertiaPages {\n");
        foreach (var page in models.Where(static m => m.Kind == "page").GroupBy(static m => m.Component).Select(static g => g.First()).OrderBy(static m => m.Component, StringComparer.Ordinal))
            ts.Append("  '").Append(page.Component.Replace("\\", "\\\\").Replace("'", "\\'")).Append("': ").Append(names[page.Key]).Append('\n');
        ts.Append("}\n");

        // M14: the keys of the lines a [ShareTranslations] prop sends, from the fallback locale, so that trans() with
        // a key that has no line fails vue-tsc as LN111 fails the build for a Blade view.
        if (shared is { TranslationGroups.Length: > 0 } withLines)
        {
            var keys = translations.LineKeys(translations.Fallback, withLines.TranslationGroups).ToList();
            ts.Append("\n/** The keys of the lines shared with the pages ([ShareTranslations]: ")
                .Append(string.Join(", ", withLines.TranslationGroups)).Append("), from the fallback locale '").Append(translations.Fallback).Append("'. */\n");
            ts.Append("export type TranslationKey =");
            if (keys.Count == 0)
                ts.Append(" never");
            foreach (var translationKey in keys)
                ts.Append("\n  | '").Append(translationKey.Replace("\\", "\\\\").Replace("'", "\\'")).Append('\'');
            ts.Append('\n');
        }

        if (shared is not null || flash is not null)
        {
            ts.Append("\ndeclare module '@inertiajs/core' {\n");
            ts.Append("  export interface InertiaConfig {\n");
            if (shared is not null)
                ts.Append("    sharedPageProps: ").Append(names[shared.Key]).Append('\n');
            if (flash is not null)
                ts.Append("    flashDataType: ").Append(names[flash.Key]).Append('\n');
            ts.Append("  }\n");
            ts.Append("}\n");
        }
        ts.Append(EndMarker).Append('\n');
        return ts.ToString();
    }

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    // ------------------------------------------------------------------------------------------------ models

    internal sealed record ModelError(string Message, bool Partial);

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);
    }

    /// <summary>One TypeScript interface. References to other interfaces are \u0001key\u0002, resolved to names at the end.</summary>
    internal sealed record TsInterface(string Key, string Name, string Qualifier, string Body, string? Comment)
    {
        public const char RefStart = '\u0001';
        public const char RefEnd = '\u0002';
    }

    internal sealed record TypeModel(
        string Kind,
        string Key,
        string Display,
        string Component,
        string HintName,
        string Source,
        EquatableArray<TsInterface> Interfaces,
        ModelError? Error,
        LocationInfo? Location,
        EquatableArray<string> TranslationGroups = default)
    {
        public static TypeModel Create(GeneratorAttributeSyntaxContext context, string kind, CancellationToken ct)
        {
            var type = (INamedTypeSymbol)context.TargetSymbol;
            var syntax = (TypeDeclarationSyntax)context.TargetNode;
            var key = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var display = type.ToDisplayString();
            var location = syntax.Identifier.GetLocation() is { SourceTree: not null } loc
                ? new LocationInfo(loc.SourceTree.FilePath, loc.SourceSpan, loc.GetLineSpan().Span)
                : null;
            var attributeName = kind switch
            {
                "page" => "InertiaPage",
                "props" => "InertiaProps",
                "shared" => "InertiaSharedProps",
                _ => "InertiaFlashData",
            };
            var component = kind == "page" && context.Attributes.Length > 0
                && context.Attributes[0].ConstructorArguments.Length == 1
                && context.Attributes[0].ConstructorArguments[0].Value is string name
                ? name
                : string.Empty;

            TypeModel Fail(string message, bool partial = false)
                => new(kind, key, display, component, string.Empty, string.Empty, EquatableArray<TsInterface>.Empty,
                    new ModelError(partial ? attributeName : message, partial), location);

            if (kind == "page" && component.Length == 0)
                return Fail("[InertiaPage] needs the component name, for example [InertiaPage(\"Posts/Index\")]");
            if (type.ContainingType is not null)
                return Fail("it is nested inside another type; declare it at namespace level");
            if (type.IsGenericType)
                return Fail("it is generic; page and props models must be closed types");
            if (kind != "flash" && !syntax.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
                return Fail(attributeName, partial: true);

            var builder = new TsBuilder(ct);
            // Flash data is sent only when something was flashed, so each of its keys may be missing.
            builder.Declare(type, isPropsModel: true, allOptional: kind == "flash");
            var props = TsBuilder.Members(type).ToList();

            // M14: [ShareTranslations("messages")] on a shared prop: the groups whose lines it sends.
            var translationGroups = new List<string>();
            if (kind == "shared")
            {
                foreach (var (property, _) in props)
                {
                    foreach (var attribute in property.GetAttributes())
                    {
                        if (attribute.AttributeClass?.ToDisplayString() != Ns + ".ShareTranslationsAttribute")
                            continue;
                        if (translationGroups.Count > 0)
                            return Fail("only one property may be marked [ShareTranslations]");
                        foreach (var argument in attribute.ConstructorArguments)
                        {
                            if (argument.Kind == TypedConstantKind.Array)
                                translationGroups.AddRange(argument.Values.Select(static v => v.Value as string).Where(static v => !string.IsNullOrEmpty(v))!);
                            else if (argument.Value is string single && single.Length > 0)
                                translationGroups.Add(single);
                        }
                        if (translationGroups.Count == 0)
                            return Fail("[ShareTranslations] needs at least one group, for example [ShareTranslations(\"messages\")]");
                    }
                }
            }

            var source = new StringBuilder();
            source.AppendLine("// <auto-generated/>");
            source.AppendLine("#nullable enable");
            var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : null;
            if (ns is not null)
            {
                source.AppendLine($"namespace {ns}");
                source.AppendLine("{");
            }
            var keyword = syntax switch
            {
                RecordDeclarationSyntax record when record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
                RecordDeclarationSyntax => "record",
                StructDeclarationSyntax => "struct",
                _ => "class",
            };
            var iface = kind == "page" ? "global::LaraNet.Core.Inertia.IInertiaPage" : "global::LaraNet.Core.Inertia.IInertiaProps";
            source.AppendLine($"    partial {keyword} {type.Name} : {iface}");
            source.AppendLine("    {");
            if (kind == "page")
                source.AppendLine($"        string global::LaraNet.Core.Inertia.IInertiaPage.InertiaComponent => {Literal(component)};");
            source.AppendLine();
            source.AppendLine("        void global::LaraNet.Core.Inertia.IInertiaProps.AddInertiaProps(global::LaraNet.Core.Inertia.InertiaProps props)");
            source.AppendLine("        {");
            foreach (var (property, jsonName) in props)
                source.AppendLine($"            props.Add({Literal(jsonName)}, this.{EscapeIdentifier(property.Name)});");
            source.AppendLine("        }");
            if (translationGroups.Count > 0)
            {
                source.AppendLine();
                source.AppendLine("        /// <summary>The groups of lines the [ShareTranslations] prop sends: pass them to <c>InertiaTranslations.Share</c>.</summary>");
                source.AppendLine($"        public static global::System.Collections.Generic.IReadOnlyList<string> TranslationGroups {{ get; }} = new string[] {{ {string.Join(", ", translationGroups.Select(Literal))} }};");
            }
            source.AppendLine("    }");
            if (ns is not null)
                source.AppendLine("}");

            var hint = key.Replace("global::", string.Empty).Replace('<', '_').Replace('>', '_') + ".Inertia.g.cs";
            return new TypeModel(kind, key, display, component, hint, source.ToString(), new EquatableArray<TsInterface>(builder.Interfaces), null, location,
                translationGroups.ToEquatableArray());
        }

        private static string EscapeIdentifier(string name)
            => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

        // Equality ignores the location, so moving a declaration does not re-run the output.
        public bool Equals(TypeModel? other)
            => other is not null && Kind == other.Kind && Key == other.Key && Display == other.Display && Component == other.Component
               && Source == other.Source && Interfaces.Equals(other.Interfaces) && Equals(Error, other.Error)
               && TranslationGroups.Equals(other.TranslationGroups);

        public override int GetHashCode() => (Kind, Key, Component, Source.Length).GetHashCode();
    }

    // ------------------------------------------------------------------------------------------------ TypeScript mapping

    /// <summary>Maps C# types to TypeScript as System.Text.Json writes them with web defaults (camelCase names).</summary>
    private sealed class TsBuilder(CancellationToken ct)
    {
        private readonly Dictionary<string, TsInterface?> _declared = new(StringComparer.Ordinal);

        public TsInterface[] Interfaces => _declared.Values.Where(static i => i is not null).Select(static i => i!).ToArray();

        public void Declare(INamedTypeSymbol type, bool isPropsModel, bool allOptional = false)
        {
            ct.ThrowIfCancellationRequested();
            var key = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (_declared.ContainsKey(key))
                return;
            _declared[key] = null; // reserve: cycles reference the name
            var body = new StringBuilder();
            foreach (var (property, jsonName) in Members(type))
            {
                var (ts, optional) = MapMember(property.Type, property.NullableAnnotation);
                body.Append("  ").Append(PropertyName(jsonName)).Append(optional || allOptional ? "?: " : ": ").Append(ts).Append('\n');
            }
            var qualifier = type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.Name : string.Empty;
            var comment = isPropsModel && HasAttribute(type, "InertiaPageAttribute", out var page) && page!.ConstructorArguments.FirstOrDefault().Value is string component
                ? $"The props of the '{component}' page."
                : null;
            _declared[key] = new TsInterface(key, InterfaceName(type), qualifier, body.ToString(), comment);
        }

        /// <summary>The serialized properties: public, readable, instance, not indexers, not [JsonIgnore]; base types first.</summary>
        public static IEnumerable<(IPropertySymbol Property, string JsonName)> Members(INamedTypeSymbol type)
        {
            var chain = new List<INamedTypeSymbol>();
            for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object && current.SpecialType != SpecialType.System_ValueType; current = current.BaseType)
                chain.Insert(0, current);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declaring in chain)
            {
                foreach (var member in declaring.GetMembers().OfType<IPropertySymbol>())
                {
                    if (member.IsStatic || member.IsIndexer || member.DeclaredAccessibility != Accessibility.Public
                        || member.GetMethod is not { DeclaredAccessibility: Accessibility.Public }
                        || member.IsImplicitlyDeclared || member.Name == "EqualityContract")
                        continue;
                    if (member.ExplicitInterfaceImplementations.Length > 0)
                        continue;
                    if (IsIgnored(member))
                        continue;
                    if (!seen.Add(member.Name))
                        continue;
                    yield return (member, JsonName(member));
                }
            }
        }

        private (string Type, bool Optional) MapMember(ITypeSymbol type, NullableAnnotation annotation)
        {
            if (type is INamedTypeSymbol { IsGenericType: true } named && IsInertiaNamespace(named))
            {
                var inner = named.TypeArguments[0];
                var optional = named.Name is "DeferProp" or "OptionalProp";
                return (Map(inner, inner.NullableAnnotation), optional);
            }
            return (Map(type, annotation), false);
        }

        private string Map(ITypeSymbol type, NullableAnnotation annotation)
        {
            ct.ThrowIfCancellationRequested();
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                return Union(Map(nullable.TypeArguments[0], NullableAnnotation.NotAnnotated));
            var core = MapCore(type);
            return annotation == NullableAnnotation.Annotated && type.IsReferenceType ? Union(core) : core;
        }

        private static string Union(string ts) => ts.EndsWith(" | null", StringComparison.Ordinal) ? ts : (ts.Contains(' ') && !ts.StartsWith("Record<", StringComparison.Ordinal) ? "(" + ts + ")" : ts) + " | null";

        private string MapCore(ITypeSymbol type)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Char:
                case SpecialType.System_DateTime:
                    return "string";
                case SpecialType.System_Boolean:
                    return "boolean";
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return "number";
                case SpecialType.System_Object:
                    return "unknown";
            }

            var full = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            switch (full)
            {
                case "global::System.Guid":
                case "global::System.DateTimeOffset":
                case "global::System.DateOnly":
                case "global::System.TimeOnly":
                case "global::System.TimeSpan":
                case "global::System.Uri":
                    return "string";
                case "global::System.Text.Json.JsonElement":
                case "global::System.Text.Json.Nodes.JsonNode":
                case "global::System.Text.Json.Nodes.JsonValue":
                    return "unknown";
                case "global::System.Text.Json.Nodes.JsonObject":
                case "global::LaraNet.Core.Inertia.InertiaProps":
                    return "Record<string, unknown>";
                case "global::System.Text.Json.Nodes.JsonArray":
                    return "unknown[]";
            }

            if (type is IArrayTypeSymbol array)
                return array.ElementType.SpecialType == SpecialType.System_Byte ? "string" : Element(Map(array.ElementType, array.ElementNullableAnnotation)) + "[]";

            if (type.TypeKind == TypeKind.Enum)
                return MapEnum((INamedTypeSymbol)type);

            if (type is ITypeParameterSymbol || type.TypeKind == TypeKind.Error || type.TypeKind == TypeKind.Dynamic)
                return "unknown";

            if (type is INamedTypeSymbol named)
            {
                if (IsInertiaNamespace(named) && named.IsGenericType)
                    return Map(named.TypeArguments[0], named.TypeArguments[0].NullableAnnotation);
                if (Dictionary(named) is { } value)
                    return "Record<string, " + Map(value, value.NullableAnnotation) + ">";
                if (Enumerable(named) is { } element)
                    return Element(Map(element, element.NullableAnnotation)) + "[]";
                if (named.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
                {
                    Declare(named, isPropsModel: false);
                    return TsInterface.RefStart + named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + TsInterface.RefEnd;
                }
            }
            return "unknown";
        }

        private static string Element(string ts) => ts.Contains(' ') ? "(" + ts + ")" : ts;

        private static string MapEnum(INamedTypeSymbol type)
        {
            var asString = type.GetAttributes().Any(static a =>
                a.AttributeClass?.Name.StartsWith("JsonConverterAttribute", StringComparison.Ordinal) == true
                && a.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol converter
                && converter.Name.StartsWith("JsonStringEnumConverter", StringComparison.Ordinal));
            if (!asString)
                return "number";
            var names = type.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue).Select(static f =>
            {
                var custom = f.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.Name == "JsonStringEnumMemberNameAttribute");
                return custom?.ConstructorArguments.FirstOrDefault().Value as string ?? f.Name;
            });
            var union = string.Join(" | ", names.Select(static n => "'" + n.Replace("\\", "\\\\").Replace("'", "\\'") + "'"));
            return union.Length == 0 ? "string" : union;
        }

        private static ITypeSymbol? Dictionary(INamedTypeSymbol type)
        {
            foreach (var candidate in new[] { type }.Concat(type.AllInterfaces))
            {
                var definition = candidate.OriginalDefinition.ToDisplayString();
                if (definition is "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"
                    or "System.Collections.Generic.Dictionary<TKey, TValue>")
                    return candidate.TypeArguments[1];
            }
            return null;
        }

        private static ITypeSymbol? Enumerable(INamedTypeSymbol type)
        {
            if (type.SpecialType == SpecialType.System_String)
                return null;
            if (type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                return type.TypeArguments[0];
            return type.AllInterfaces.FirstOrDefault(static i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0];
        }

        private static bool IsInertiaNamespace(INamedTypeSymbol type)
            => type.ContainingNamespace?.ToDisplayString() == Ns && type.Name is "InertiaProp" or "DeferProp" or "OptionalProp";

        private static string InterfaceName(INamedTypeSymbol type)
        {
            if (!type.IsGenericType)
                return type.Name;
            return type.Name + "Of" + string.Concat(type.TypeArguments.Select(static a => a is INamedTypeSymbol n ? InterfaceName(n) : a.Name));
        }

        private static bool IsIgnored(IPropertySymbol property)
        {
            foreach (var attribute in property.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != "System.Text.Json.Serialization.JsonIgnoreAttribute")
                    continue;
                var condition = attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Condition").Value.Value;
                // JsonIgnoreCondition.Always is 1; Never is 0; the others still write the property sometimes.
                if (condition is null || (int)condition == 1)
                    return true;
            }
            return false;
        }

        private static string JsonName(IPropertySymbol property)
        {
            foreach (var attribute in property.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute"
                    && attribute.ConstructorArguments.FirstOrDefault().Value is string name)
                    return name;
            }
            return CamelCase(property.Name);
        }

        private static bool HasAttribute(INamedTypeSymbol type, string name, out AttributeData? data)
        {
            data = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == name && a.AttributeClass.ContainingNamespace?.ToDisplayString() == Ns);
            return data is not null;
        }

        private static string PropertyName(string name)
        {
            var plain = name.Length > 0 && (char.IsLetter(name[0]) || name[0] is '_' or '$')
                        && name.All(static c => char.IsLetterOrDigit(c) || c is '_' or '$');
            return plain ? name : "'" + name.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        /// <summary>System.Text.Json's <c>JsonNamingPolicy.CamelCase</c>.</summary>
        public static string CamelCase(string name)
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
    }
}
