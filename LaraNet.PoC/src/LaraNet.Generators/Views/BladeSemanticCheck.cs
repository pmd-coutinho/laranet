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
/// to the compiler, which reports it at the template through the #line directives.
/// </summary>
internal static class BladeSemanticCheck
{
    private const string TemplateTypeName = "LaraNet.Core.Views.Template";

    public static EquatableArray<TemplateDiagnostic> Run(ImmutableArray<GeneratedTemplate> templates, Compilation compilation, CancellationToken cancellationToken)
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
        }
        return findings.ToEquatableArray();
    }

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
