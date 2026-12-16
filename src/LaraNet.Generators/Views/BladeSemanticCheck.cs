using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Views;

/// <summary>
/// Binds the generated classes against the compilation, without adding them to it, to turn two kinds of C# error
/// into LaraNet diagnostics at the template position: a member that does not exist (CS1061, CS0117) becomes LN104,
/// and an unknown <c>@model</c> type becomes LN108. A template with either error is then emitted as a stub, so the
/// build reports the LaraNet diagnostic once instead of the compiler error as well. Every other C# error is left
/// to the compiler, which reports it at the template through the #line directives. It also checks the names in
/// <c>route("name")</c> against the routes the project names with <c>.Name("...")</c> (LN110).
/// </summary>
internal static class BladeSemanticCheck
{
    private const string TemplateTypeName = "LaraNet.Core.Views.Template";

    public static EquatableArray<TemplateDiagnostic> Run(ImmutableArray<GeneratedTemplate> templates, Compilation compilation, CancellationToken cancellationToken) =>
        Run(templates, compilation, null, cancellationToken);

    public static EquatableArray<TemplateDiagnostic> Run(ImmutableArray<GeneratedTemplate> templates, Compilation compilation, TranslationSet? translations, CancellationToken cancellationToken)
    {
        if (templates.IsEmpty || compilation is not CSharpCompilation csharp || csharp.GetTypeByMetadataName(TemplateTypeName) is null)
            return EquatableArray<TemplateDiagnostic>.Empty;

        var options = csharp.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? CSharpParseOptions.Default;
        var trees = new List<(GeneratedTemplate Template, SyntaxTree Tree)>();
        foreach (var template in templates)
        {
            if (template.Collides)
                continue;
            var source = template.HasErrors || template.Source is null ? template.Stub : template.Source;
            trees.Add((template, CSharpSyntaxTree.ParseText(source, options, template.HintName, cancellationToken: cancellationToken)));
        }

        var probe = csharp.AddSyntaxTrees(trees.Select(static t => t.Tree));
        var findings = new List<TemplateDiagnostic>();
        var routeNames = RouteNames(csharp, cancellationToken);
        foreach (var (template, tree) in trees)
        {
            if (template.HasErrors)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            SourceText? text = null;
            var model = probe.GetSemanticModel(tree);
            foreach (var diagnostic in model.GetDiagnostics(cancellationToken: cancellationToken))
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                    continue;
                var mapped = diagnostic.Location.GetMappedLineSpan();
                if (!mapped.HasMappedPath || !string.Equals(mapped.Path, template.Path, StringComparison.Ordinal))
                    continue;
                text ??= SourceText.From(template.Text);
                var span = ToTextSpan(text, mapped.Span);
                ViewDiagnosticKind kind;
                string message;
                switch (diagnostic.Id)
                {
                    case "CS1061":
                    case "CS0117":
                        // Another source generator may add the member (JsonSerializerContext.Default): leave members
                        // of partial types to the compiler, which sees every generator's output.
                        if (ReceiverIsPartial(model, tree, diagnostic.Location.SourceSpan, cancellationToken))
                            continue;
                        kind = ViewDiagnosticKind.UnknownMember;
                        message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
                        // The compiler underlines ".Name"; point at the name.
                        var skip = 0;
                        while (skip < span.Length - 1 && template.Text[span.Start + skip] is '.' or '?')
                            skip++;
                        if (skip > 0)
                        {
                            span = new TextSpan(span.Start + skip, span.Length - skip);
                            findings.Add(new TemplateDiagnostic(kind, template.Path, span.Start, span.Length, text.Lines.GetLinePositionSpan(span), message));
                            continue;
                        }
                        break;
                    case "CS0246":
                    case "CS0234":
                    case "CS0400":
                        if (template.ModelStart < 0 || span.Start < template.ModelStart || span.Start >= template.ModelEnd)
                            continue;
                        kind = ViewDiagnosticKind.UnknownModelType;
                        message = $"The model type '{template.Text.Substring(template.ModelStart, template.ModelEnd - template.ModelStart)}' was not found: " +
                            diagnostic.GetMessage(CultureInfo.InvariantCulture) + ". Add @use(Namespace) or write the full type name";
                        break;
                    default:
                        continue;
                }
                findings.Add(new TemplateDiagnostic(kind, template.Path, span.Start, span.Length, mapped.Span, message));
            }
            if (routeNames is not null)
                CheckRoutes(template, tree, model, routeNames, findings, cancellationToken);
            if (translations is not null)
                CheckTranslations(template, tree, model, translations, findings, cancellationToken);
        }
        return findings.ToEquatableArray();
    }

    private const string ScopedRouterTypeName = "LaraNet.Core.Routing.ScopedRouter";
    private const string RouteNamingTypeName = "LaraNet.Core.Web.RouteNaming";

    /// <summary>
    /// The names given to routes in the project's own code, or null when the set may be incomplete, in which case
    /// LN110 is not reported at all (a missed error is acceptable; a false one is not):
    /// <list type="bullet">
    /// <item>no route is named in this project;</item>
    /// <item>a name is not a constant, or <c>Name</c> is used other than by calling it (a method group);</item>
    /// <item>a referenced assembly other than LaraNet.Core and LaraNet.Data may map routes: it references LaraNet.Core and its public
    /// API takes or returns a routing or hosting type, or implements a routing interface.</item>
    /// </list>
    /// Every call that binds to <c>RouteNaming.Name</c> or <c>ScopedRouter.Name</c> counts, whatever its syntax
    /// (<c>r.Get(...).Name("x")</c>, <c>RouteNaming.Name(r, "x")</c>, named arguments, <c>?.</c>); the name is
    /// taken from the parameter called <c>name</c>.
    /// </summary>
    private static HashSet<string>? RouteNames(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        var naming = compilation.GetTypeByMetadataName(RouteNamingTypeName);
        var scoped = compilation.GetTypeByMetadataName(ScopedRouterTypeName);
        if (naming is null && scoped is null)
            return null;
        if (ReferencesMayNameRoutes(compilation, cancellationToken))
            return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var simpleName in tree.GetRoot(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (simpleName.Identifier.ValueText != "Name")
                    continue;
                model ??= compilation.GetSemanticModel(tree);
                var info = model.GetSymbolInfo(simpleName, cancellationToken);
                var candidates = info.Symbol is { } bound ? [bound] : info.CandidateSymbols;
                if (!candidates.Any(c => IsRouteNaming(c, naming, scoped)))
                    continue;
                if (info.Symbol is null)
                    return null;
                ExpressionSyntax expression = simpleName.Parent switch
                {
                    MemberAccessExpressionSyntax access when access.Name == simpleName => access,
                    MemberBindingExpressionSyntax binding => binding,
                    _ => simpleName,
                };
                if (expression.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != expression ||
                    model.GetOperation(invocation, cancellationToken) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation operation)
                    return null;
                var argument = operation.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "name");
                if (argument?.Value.ConstantValue is not { HasValue: true, Value: string name })
                    return null;
                names.Add(name);
            }
        }
        return names.Count == 0 ? null : names;
    }

    private static bool IsRouteNaming(ISymbol symbol, INamedTypeSymbol? naming, INamedTypeSymbol? scoped)
    {
        if (symbol is not IMethodSymbol method)
            return false;
        var type = (method.ReducedFrom ?? method).OriginalDefinition.ContainingType;
        return SymbolEqualityComparer.Default.Equals(type, naming) || SymbolEqualityComparer.Default.Equals(type, scoped);
    }

    private static bool ReferencesMayNameRoutes(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            // LaraNet's own assemblies define routing but map no application routes.
            if (assembly.Identity.Name is "LaraNet.Core" or "LaraNet.Data")
                continue;
            if (!assembly.Modules.Any(static m => m.ReferencedAssemblies.Any(static r => r.Name == "LaraNet.Core")))
                continue;
            if (MayNameRoutes(assembly.GlobalNamespace, cancellationToken))
                return true;
        }
        return false;
    }

    private static bool MayNameRoutes(INamespaceSymbol ns, CancellationToken cancellationToken)
    {
        foreach (var member in ns.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is INamespaceSymbol child ? MayNameRoutes(child, cancellationToken) : member is INamedTypeSymbol type && TypeMayNameRoutes(type))
                return true;
        }
        return false;
    }

    private static bool TypeMayNameRoutes(INamedTypeSymbol type)
    {
        if (type.DeclaredAccessibility != Accessibility.Public)
            return false;
        if (type.AllInterfaces.Any(static i => IsRoutingType(i)))
            return true;
        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol method && (IsRoutingType(method.ReturnType) || method.Parameters.Any(static p => IsRoutingType(p.Type))))
                return true;
            if (member is INamedTypeSymbol nested && TypeMayNameRoutes(nested))
                return true;
        }
        return false;
    }

    private static bool IsRoutingType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { IsGenericType: true } generic && generic.TypeArguments.Any(IsRoutingType))
            return true;
        var ns = type.ContainingNamespace?.ToDisplayString();
        return ns is "LaraNet.Core.Routing" or "LaraNet.Core.Hosting";
    }

    /// <summary>LN110 for <c>route("literal", ...)</c> in a template when no route has that name.</summary>
    private static void CheckRoutes(GeneratedTemplate template, SyntaxTree tree, SemanticModel model, HashSet<string> names, List<TemplateDiagnostic> findings, CancellationToken cancellationToken)
    {
        foreach (var invocation in tree.GetRoot(cancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not IdentifierNameSyntax { Identifier.ValueText: "route" } || invocation.ArgumentList.Arguments.Count == 0)
                continue;
            if (invocation.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                continue;
            // Only the template helper: a method of the application's own named route() is its business.
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol { Name: "route" } helper ||
                helper.ContainingType.ToDisplayString() != TemplateTypeName)
                continue;
            var name = literal.Token.ValueText;
            if (names.Contains(name))
                continue;
            var mapped = tree.GetMappedLineSpan(literal.Span, cancellationToken);
            if (!mapped.HasMappedPath || !string.Equals(mapped.Path, template.Path, StringComparison.Ordinal))
                continue;
            var text = SourceText.From(template.Text);
            var span = ToTextSpan(text, mapped.Span);
            var known = string.Join(", ", names.OrderBy(static n => n, StringComparer.Ordinal).Take(12));
            findings.Add(new TemplateDiagnostic(ViewDiagnosticKind.UnknownRoute, template.Path, span.Start, span.Length, mapped.Span,
                $"No route is named '{name}'. Name it with .Name(\"{name}\") where the route is mapped. Named routes: {known}{(names.Count > 12 ? ", ..." : string.Empty)}"));
        }
    }

    /// <summary>
    /// M14: the literal key of <c>__("key", ...)</c>, <c>trans(...)</c> and <c>trans_choice("key", n, ...)</c> (and so
    /// of <c>@lang</c> and <c>@choice</c>) must have a line in the fallback locale (LN111). When every replacement is a
    /// tuple literal with a literal name, the names must match the line's <c>:placeholders</c> (LN112); <c>count</c>
    /// is supplied by <c>trans_choice</c>. Another locale's missing line, or a line whose placeholders differ, is a
    /// warning (LN113): the fallback line is shown there. Namespaced keys (<c>package::group.line</c>) are not checked.
    /// </summary>
    private static void CheckTranslations(GeneratedTemplate template, SyntaxTree tree, SemanticModel model, TranslationSet translations, List<TemplateDiagnostic> findings, CancellationToken cancellationToken)
    {
        SourceText? text = null;
        foreach (var invocation in tree.GetRoot(cancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not IdentifierNameSyntax { Identifier.ValueText: "__" or "__html" or "trans" or "trans_choice" or "__write_lang" or "__write_choice" } name)
                continue;
            var isWriteHelper = name.Identifier.ValueText is "__write_lang" or "__write_choice";
            var argOffset = isWriteHelper ? 1 : 0;
            var arguments = invocation.ArgumentList.Arguments;
            // The key is the first argument (or second after ref __w for __write_lang/__write_choice), or the one named key:.
            var keyArgument = arguments.FirstOrDefault(static a => a.NameColon?.Name.Identifier.ValueText == "key")
                ?? (arguments.Count > argOffset && arguments[argOffset].NameColon is null ? arguments[argOffset] : null);
            if (keyArgument?.Expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                continue;
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol helper ||
                helper.ContainingType.ToDisplayString() != TemplateTypeName)
                continue;
            var key = literal.Token.ValueText;
            if (key.IndexOf("::", StringComparison.Ordinal) >= 0)
                continue;
            var mapped = tree.GetMappedLineSpan(literal.Span, cancellationToken);
            if (!mapped.HasMappedPath || !string.Equals(mapped.Path, template.Path, StringComparison.Ordinal))
                continue;
            text ??= SourceText.From(template.Text);
            var span = ToTextSpan(text, mapped.Span);
            void Report(ViewDiagnosticKind kind, string message) =>
                findings.Add(new TemplateDiagnostic(kind, template.Path, span.Start, span.Length, mapped.Span, message));

            var fallback = translations.Fallback;
            if (!translations.TryGet(fallback, key, out var line))
            {
                Report(ViewDiagnosticKind.UnknownTranslation, key.IndexOf(' ') >= 0 || key.IndexOf('.') < 0
                    ? $"The translation key '{key}' has no line in the fallback locale '{fallback}'. Add it to lang/{fallback}.json"
                    : $"The translation key '{key}' has no line in the fallback locale '{fallback}'. Add it to lang/{fallback}/{key.Substring(0, key.IndexOf('.'))}.json, or to lang/{fallback}.json");
                continue;
            }
            if (line is null)
                continue; // a group of lines: __() gives the key back; the run time GetGroup reads it

            var choice = name.Identifier.ValueText is "trans_choice" or "__write_choice";
            var tags = new List<string>();
            var supplied = keyArgument.NameColon is null ? SuppliedNames(arguments, argOffset + (choice ? 2 : 1), tags) : null;
            if (supplied is not null)
            {
                // Laravel's closure replacement rewrites <name>...</name> tags, not :name placeholders.
                foreach (var tag in tags)
                {
                    if (line.IndexOf("<" + tag + ">", StringComparison.Ordinal) < 0 || line.IndexOf("</" + tag + ">", StringComparison.Ordinal) < 0)
                        Report(ViewDiagnosticKind.TranslationPlaceholders,
                            $"The tag replacement '{tag}' has no <{tag}>...</{tag}> in the '{fallback}' line of '{key}': \"{line}\"");
                }
                // Laravel replaces only the names it is given, so with no replacement a colon in the line (":D",
                // ":hover") is text, not a placeholder that must be filled.
                var checkUnfilled = supplied.Count > 0;
                if (choice)
                    supplied.Add("count");
                foreach (var placeholder in checkUnfilled ? Placeholders.In(line) : [])
                {
                    if (!supplied.Any(n => Placeholders.Fills(n, placeholder)))
                        Report(ViewDiagnosticKind.TranslationPlaceholders,
                            $"The '{fallback}' line of '{key}' has the placeholder :{placeholder}, which no replacement fills. Pass (\"{FirstLower(placeholder)}\", value): \"{line}\"");
                }
                var placeholders = Placeholders.In(line);
                foreach (var supply in supplied)
                {
                    if (choice && supply == "count")
                        continue;
                    if (!placeholders.Any(p => Placeholders.Fills(supply, p)))
                        Report(ViewDiagnosticKind.TranslationPlaceholders,
                            $"The replacement '{supply}' is not a placeholder of the '{fallback}' line of '{key}': \"{line}\"");
                }
            }

            var expected = Placeholders.Normalized(line);
            foreach (var locale in translations.OtherLocales)
            {
                if (!translations.TryGet(locale, key, out var other))
                {
                    Report(ViewDiagnosticKind.TranslationMissingInLocale,
                        $"The translation key '{key}' has no line in the locale '{locale}'; the '{fallback}' line is shown there");
                    continue;
                }
                if (other is not null && Placeholders.Normalized(other) != expected)
                    Report(ViewDiagnosticKind.TranslationMissingInLocale,
                        $"The '{locale}' line of '{key}' has the placeholders ({Describe(other)}), but the '{fallback}' line has ({Describe(line)})");
            }
        }
    }

    /// <summary>
    /// The literal names of the replacement tuples from <paramref name="first"/> on, or null when any is not a literal.
    /// A tuple whose value is a lambda or an anonymous method (written bare or cast, <c>(Func&lt;string, string&gt;)(s =&gt; ...)</c>)
    /// is a tag replacement and goes to <paramref name="tags"/> instead.
    /// </summary>
    private static List<string>? SuppliedNames(SeparatedSyntaxList<ArgumentSyntax> arguments, int first, List<string> tags)
    {
        var names = new List<string>();
        for (var i = first; i < arguments.Count; i++)
        {
            if (arguments[i].NameColon is not null || arguments[i].Expression is not TupleExpressionSyntax { Arguments.Count: 2 } tuple ||
                tuple.Arguments[0].Expression is not LiteralExpressionSyntax nameLiteral || !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression))
                return null;
            if (IsFunction(tuple.Arguments[1].Expression))
                tags.Add(nameLiteral.Token.ValueText);
            else
                names.Add(nameLiteral.Token.ValueText);
        }
        return names;
    }

    private static bool IsFunction(ExpressionSyntax value) => value switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsFunction(parenthesized.Expression),
        CastExpressionSyntax cast => IsFunction(cast.Expression),
        AnonymousFunctionExpressionSyntax => true,
        _ => false,
    };

    private static string Describe(string line)
    {
        var names = Placeholders.In(line);
        return names.Count == 0 ? "none" : string.Join(", ", names.Select(static n => ":" + n));
    }

    private static string FirstLower(string name) =>
        name.ToUpperInvariant() == name ? name.ToLowerInvariant() : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private static bool ReceiverIsPartial(SemanticModel model, SyntaxTree tree, TextSpan span, CancellationToken cancellationToken)
    {
        var node = tree.GetRoot(cancellationToken).FindNode(span, getInnermostNodeForTie: true);
        ExpressionSyntax? receiver = null;
        for (var current = node; current is not null && receiver is null; current = current.Parent)
        {
            receiver = current switch
            {
                MemberAccessExpressionSyntax access => access.Expression,
                MemberBindingExpressionSyntax binding => (binding.Parent?.Parent as ConditionalAccessExpressionSyntax)?.Expression
                    ?? FindConditionalReceiver(binding),
                _ => null,
            };
        }
        if (receiver is null)
            return false;
        var type = model.GetTypeInfo(receiver, cancellationToken).Type ?? model.GetSymbolInfo(receiver, cancellationToken).Symbol as ITypeSymbol;
        if (type is null)
            return false;
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is TypeDeclarationSyntax declaration &&
                declaration.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
                return true;
        }
        return false;
    }

    private static ExpressionSyntax? FindConditionalReceiver(MemberBindingExpressionSyntax binding)
    {
        for (SyntaxNode? current = binding; current is not null; current = current.Parent)
        {
            if (current is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull.Span.Contains(binding.Span))
                return conditional.Expression;
        }
        return null;
    }

    private static TextSpan ToTextSpan(SourceText text, LinePositionSpan span)
    {
        try
        {
            return text.Lines.GetTextSpan(span);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new TextSpan(0, 0);
        }
    }
}
