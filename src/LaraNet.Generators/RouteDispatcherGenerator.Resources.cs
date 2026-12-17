using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LaraNet.Generators;

public sealed partial class RouteDispatcherGenerator
{
    private static readonly DiagnosticDescriptor AbsentAction = new("LN320", "Missing controller action",
        "Controller '{0}' needs a public action '{1}' for '{2}'", "Routing", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidMissing = new("LN322", "Invalid missing callback",
        "Controller '{0}' needs an accessible static Response {1}(Request) for '{2}'", "Routing", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor RouteClash = new("LN321", "Clashing routes",
        "Route '{0} {1}' clashes with '{2}'", "Routing", DiagnosticSeverity.Error, true);

    private readonly record struct Mapping(string Verb, string Path, string? Name = null, string? Action = null,
        bool Scoped = false, bool Trashed = false, string? Missing = null);

    // Field names do not constrain a match. Typed segments do. Each optional suffix
    // creates a shorter route too, just as in RadixTree.Insert.
    private static IEnumerable<string> MatchKeys(string verb, string template)
    {
        var key = verb.ToUpperInvariant();
        foreach (var part in template.Trim('/').Split('/'))
        {
            if (part.StartsWith("{", StringComparison.Ordinal) && part.EndsWith("}", StringComparison.Ordinal))
            {
                if (part.EndsWith("?}", StringComparison.Ordinal)) yield return key;
                var colon = part.IndexOf(':');
                var constraint = colon < 0 ? "" : part.Substring(colon + 1).TrimEnd('}', '?').ToLowerInvariant();
                key += constraint is "int" or "long" or "guid" ? "/{:" + constraint + "}" : "/{}";
            }
            else key += "/" + part;
        }
        yield return key;
    }

    private static string[] Values(AttributeData a, string key)
    {
        var value = a.NamedArguments.FirstOrDefault(x => x.Key == key).Value;
        return value.Kind == TypedConstantKind.Array && !value.IsNull
            ? value.Values.Select(x => x.Value as string ?? "").ToArray() : Array.Empty<string>();
    }

    private static bool Includes(AttributeData a, string action)
    {
        var only = Values(a, "Only");
        return (only.Length == 0 || only.Contains(action, StringComparer.OrdinalIgnoreCase))
            && !Values(a, "Except").Contains(action, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<Mapping> Resources(INamedTypeSymbol type)
    {
        foreach (var a in type.GetAttributes())
        {
            if (a.AttributeClass?.ContainingNamespace.ToDisplayString() != "LaraNet.Core.Routing") continue;
            var kind = a.AttributeClass.Name;
            if (kind == "InvokeAttribute" && a.ConstructorArguments.Length == 2)
            {
                yield return new((string)a.ConstructorArguments[1].Value!, (string)a.ConstructorArguments[0].Value!, Action: "invoke");
                continue;
            }
            if (kind is not ("ResourceAttribute" or "ApiResourceAttribute" or "ResourcesAttribute" or
                "ApiResourcesAttribute" or "SingletonAttribute" or "ApiSingletonAttribute")) continue;

            object? Option(string name) => a.NamedArguments.FirstOrDefault(x => x.Key == name).Value.Value;
            string Lookup(string option, string name, string fallback)
            {
                var prefix = name + "=";
                return Values(a, option).FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    ?.Substring(prefix.Length) ?? fallback;
            }
            var singleton = kind.Contains("Singleton");
            var api = kind.StartsWith("Api", StringComparison.Ordinal);
            var actions = singleton ? new[] { "show", "edit", "update", "create", "store", "destroy" }
                : new[] { "index", "create", "store", "show", "edit", "update", "destroy" };
            foreach (var arg in a.ConstructorArguments[0].Values)
            {
                var path = (string)arg.Value!;
                var parts = path.Split('.');
                string Key(string part)
                {
                    // Plural registrations share one dispatcher and therefore one member key.
                    var noun = kind is "ResourcesAttribute" or "ApiResourcesAttribute" && part == parts.Last()
                        ? ((string)a.ConstructorArguments[0].Values[0].Value!).Split('.').Last() : part;
                    var singular = EnglishSingular.Inflect(noun);
                    return "{" + Lookup("Parameters", part, singular.Replace('-', '_')) + "}";
                }
                var last = parts.Last();
                var root = "/" + string.Join("/", parts.Select((p, i) => i == parts.Length - 1 ? p : p + "/" + Key(p)));
                foreach (var action in actions)
                {
                    if (!Includes(a, action) || api && action is "create" or "edit") continue;
                    if (singleton && Option("Creatable") is not true &&
                        (action is "create" or "store" || action == "destroy" && Option("Destroyable") is not true)) continue;
                    var member = !singleton && action is "show" or "edit" or "update" or "destroy";
                    var shallow = member && Option("Shallow") is true;
                    var uri = (shallow ? "/" + last : root) + (member ? "/" + Key(last) : "")
                        + (action is "create" or "edit" ? "/" + action : "");
                    var name = Lookup("Names", action, (shallow ? last : path) + "." + action);
                    var verbs = action switch { "store" => "POST", "update" => "PUT PATCH", "destroy" => "DELETE", _ => "GET" };
                    foreach (var verb in verbs.Split(' '))
                        yield return new(verb, uri, name, action, Option("Scoped") is true, Option("WithTrashed") is true,
                            Option("Missing") as string);
                }
            }
        }
    }

    private static string ActionOf(string method) =>
        (method.EndsWith("Async", StringComparison.Ordinal) ? method.Substring(0, method.Length - 5) : method).ToLowerInvariant();

    private static IEnumerable<IMethodSymbol> Actions(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.BaseType)
            foreach (var method in current.GetMembers().OfType<IMethodSymbol>())
                if (method.MethodKind == MethodKind.Ordinary && !method.IsStatic && method.DeclaredAccessibility == Accessibility.Public)
                    yield return method;
    }

    private static ImmutableArray<ExtractionResult> ExtractRoutes(GeneratorSyntaxContext ctx)
    {
        var model = ctx.SemanticModel;
        if (ctx.Node is MethodDeclarationSyntax syntax)
        {
            if (model.GetDeclaredSymbol(syntax) is not IMethodSymbol method ||
                model.Compilation.GetTypeByMetadataName(RouteAttributeFqn) is not { } routeAttr) return [];
            var routes = method.GetAttributes()
                .Where(a => a.AttributeClass != null && InheritsFromOrEquals(a.AttributeClass, routeAttr))
                .Select(ExtractMethodAndTemplate).Select(t => new Mapping(t.Item1, t.Item2)).ToList();
            return routes.Count == 0 ? [] : [ExtractEndpoints(ctx, syntax, method, method.ContainingType, routes)];
        }

        if (model.GetDeclaredSymbol(ctx.Node) is not INamedTypeSymbol type) return [];
        // Process a partial controller once, at its first routing attribute.
        var first = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ContainingNamespace.ToDisplayString() == "LaraNet.Core.Routing"
            && a.AttributeClass.Name is "ResourceAttribute" or "ApiResourceAttribute" or "ResourcesAttribute"
                or "ApiResourcesAttribute" or "SingletonAttribute" or "ApiSingletonAttribute" or "InvokeAttribute");
        if (first?.ApplicationSyntaxReference is not { } reference || reference.SyntaxTree != ctx.Node.SyntaxTree ||
            !ctx.Node.Span.Contains(reference.Span)) return [];

        var results = ImmutableArray.CreateBuilder<ExtractionResult>();
        var diagnostics = new List<DiagnosticInfo>();
        var mappings = Resources(type).ToList();
        var actions = Actions(type).ToLookup(m => ActionOf(m.Name));
        foreach (var group in mappings.GroupBy(m => m.Action))
        {
            var action = actions[group.Key!].FirstOrDefault();
            if (action == null)
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.AbsentAction, reference.GetSyntax().GetLocation(),
                    type.Name, group.Key!, group.First().Path, "", ""));
                continue;
            }
            var declaration = action.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax
                ?? SyntaxFactory.MethodDeclaration(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword)), action.Name);
            results.Add(ExtractEndpoints(ctx, declaration, action, type, group.ToList()));
        }
        foreach (var route in mappings.Where(m => m.Missing != null).GroupBy(m => m.Missing).Select(g => g.First()))
        {
            if (!SyntaxFacts.IsValidIdentifier(route.Missing!) || !type.GetMembers(route.Missing!).OfType<IMethodSymbol>()
                .Any(m => m.IsStatic && m.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                    && m.ReturnType.ToDisplayString() == "LaraNet.Core.Http.Response" && m.Parameters.Length == 1
                    && m.Parameters[0].Type.ToDisplayString() == "LaraNet.Core.Http.Request"))
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.InvalidMissing, reference.GetSyntax().GetLocation(),
                    type.Name, route.Missing!, route.Path, "", ""));
        }
        if (diagnostics.Count != 0)
            results.Add(new ExtractionResult(default, diagnostics.ToImmutableArray(), default));
        return results.ToImmutable();
    }
}
