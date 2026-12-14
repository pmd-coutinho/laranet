using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Views;

/// <summary>
/// MSBuild settings: the namespace of the generated classes and the folder view names are relative to. A Debug build
/// (<see cref="HotReloadLiterals"/>) writes the template's text as string literals instead of UTF-8 literals: hot reload
/// applies an edited string literal, but each edited <c>"..."u8</c> adds a data field, and the runtime refuses the
/// second such edit ("The assembly update failed"), after which dotnet watch stops applying changes to the process.
/// </summary>
internal readonly record struct ViewOptions(string Namespace, string ViewsRoot, bool HotReloadLiterals = false)
{
    public const string DefaultNamespace = "LaraNet.Generated";
}

internal enum PropKind
{
    Other,
    String,
    Bool,
    Slot,
}

internal readonly record struct PropSignature(string Name, bool HasDefault, PropKind Kind);

/// <summary>What other templates need to know about a template: its name, class, model and props.</summary>
internal readonly record struct TemplateSignature(
    string ViewName,
    string ClassName,
    bool IsComponent,
    bool HasModel,
    EquatableArray<PropSignature> Props,
    string? Extends,
    bool UsesRequest = false,
    EquatableArray<string> References = default);

/// <summary>One template file. Compared by value, so an unchanged file keeps its outputs cached.</summary>
internal sealed record ParsedTemplate(string Path, string Namespace, string Text, TemplateSignature Signature, bool HotReloadLiterals = false)
{
    public static ParsedTemplate Create(string path, string text, ViewOptions options)
    {
        var viewName = ViewNames.FromPath(path, options.ViewsRoot);
        var isComponent = viewName.StartsWith("components.", StringComparison.Ordinal);
        var document = BladeParser.Parse(text);
        var props = new List<PropSignature>();
        if (isComponent && document.Props?.Arguments is { } propsCode)
        {
            foreach (var prop in PropDeclaration.Parse(propsCode, []))
                props.Add(new PropSignature(prop.Name, prop.Default is not null, prop.Kind));
        }
        string? extends = null;
        if (!isComponent && document.Extends?.Arguments is { } extendsCode && BladeParser.TrySplitName(extendsCode, "extends", [], out var layout, out _))
            extends = layout;
        var signature = new TemplateSignature(
            viewName,
            ViewNames.ClassName(viewName),
            isComponent,
            !isComponent && document.Model is not null,
            props.ToEquatableArray(),
            extends,
            RequestUse.Reads(document, out var references),
            references.ToEquatableArray());
        return new ParsedTemplate(path, options.Namespace, text, signature, options.HotReloadLiterals);
    }
}

/// <summary>A diagnostic in a template file, with its position, compared by value.</summary>
internal readonly record struct TemplateDiagnostic(
    ViewDiagnosticKind Kind,
    string Path,
    int Start,
    int Length,
    LinePositionSpan Lines,
    string Message);

internal enum ViewDiagnosticKind
{
    Syntax,
    UnknownDirective,
    UnknownView,
    UnknownComponent,
    UnknownMember,
    ComponentUsage,
    Placement,
    NameCollision,
    UnknownModelType,
    UnsafeContext,
    UnknownRoute,
}

/// <summary>The generated source of one template, the stubs used when it has errors, and its diagnostics.</summary>
internal sealed record GeneratedTemplate(
    string Path,
    string ViewName,
    string HintName,
    string Text,
    string? Source,
    string Stub,
    string UntypedStub,
    int ModelStart,
    int ModelEnd,
    bool Collides,
    EquatableArray<TemplateDiagnostic> Diagnostics)
{
    public bool HasErrors => !Diagnostics.IsEmpty;
}

/// <summary>The template plus the findings of the semantic check that belong to it.</summary>
internal sealed record TemplateOutput(GeneratedTemplate Template, EquatableArray<TemplateDiagnostic> Findings);

/// <summary>One <c>@props</c> parameter.</summary>
internal sealed class PropDeclaration
{
    private PropDeclaration(string name, string identifier, Code type, Code? @default, PropKind kind, int nameStart)
    {
        Name = name;
        Identifier = identifier;
        Type = type;
        Default = @default;
        Kind = kind;
        NameStart = nameStart;
    }

    /// <summary>The name attributes are matched against (without a leading @).</summary>
    public string Name { get; }

    /// <summary>The identifier as written, for the generated property.</summary>
    public string Identifier { get; }

    public Code Type { get; }

    public Code? Default { get; }

    public PropKind Kind { get; }

    public int NameStart { get; }

    /// <summary>Parses <c>@props(string type = "info", Slot? title = null)</c> as a C# parameter list.</summary>
    public static List<PropDeclaration> Parse(Code arguments, List<BladeError> errors)
    {
        var result = new List<PropDeclaration>();
        var list = SyntaxFactory.ParseParameterList("(" + arguments.Text + ")");
        var firstError = list.GetDiagnostics().FirstOrDefault(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        if (firstError is not null || list.CloseParenToken.IsMissing || list.FullSpan.Length != arguments.Text.Length + 2)
        {
            var at = firstError is null ? arguments.Start : arguments.Start + Math.Max(firstError.Location.SourceSpan.Start - 1, 0);
            errors.Add(new BladeError(BladeErrorKind.Syntax,
                "@props takes a C# parameter list, for example @props(string type = \"info\", Slot? title = null)" +
                (firstError is null ? string.Empty : ": " + firstError.GetMessage()), at, 1));
            return result;
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in list.Parameters)
        {
            var nameStart = arguments.Start + parameter.Identifier.SpanStart - 1;
            if (parameter.Type is null || parameter.Modifiers.Count > 0 || parameter.AttributeLists.Count > 0)
            {
                errors.Add(new BladeError(BladeErrorKind.Syntax, "Each @props entry is 'Type name' or 'Type name = default', without modifiers or attributes",
                    arguments.Start + parameter.SpanStart - 1, parameter.Span.Length));
                continue;
            }
            var name = parameter.Identifier.ValueText;
            if (name is "Attributes" or "Slot" or "loop" or "Execute" or "Model")
            {
                errors.Add(new BladeError(BladeErrorKind.Syntax, $"'{name}' is reserved: every component already has it. Rename the prop",
                    nameStart, parameter.Identifier.Span.Length));
                continue;
            }
            if (name is "old" or "route" or "session" or "user" or "message")
            {
                errors.Add(new BladeError(BladeErrorKind.Syntax, $"'{name}' is reserved: it is a template helper ({name}{(name == "message" ? " in @error" : "()")}), which a prop of that name would hide in the whole template. Rename the prop",
                    nameStart, parameter.Identifier.Span.Length));
                continue;
            }
            if (!names.Add(name))
            {
                errors.Add(new BladeError(BladeErrorKind.Syntax, $"The prop '{name}' is declared twice", nameStart, parameter.Identifier.Span.Length));
                continue;
            }
            var type = new Code(parameter.Type.ToString(), arguments.Start + parameter.Type.SpanStart - 1);
            Code? @default = parameter.Default is { } d
                ? new Code(d.Value.ToString(), arguments.Start + d.Value.SpanStart - 1)
                : null;
            result.Add(new PropDeclaration(name, parameter.Identifier.Text, type, @default, Classify(parameter.Type), nameStart));
        }
        return result;
    }

    private static PropKind Classify(TypeSyntax type)
    {
        var text = type.ToString().Replace(" ", string.Empty).TrimEnd('?');
        if (text.StartsWith("global::", StringComparison.Ordinal))
            text = text.Substring("global::".Length);
        return text switch
        {
            "string" or "String" or "System.String" => PropKind.String,
            "bool" or "Boolean" or "System.Boolean" => PropKind.Bool,
            "Slot" or "LaraNet.Core.Views.Slot" => PropKind.Slot,
            _ => PropKind.Other,
        };
    }
}

/// <summary>View names (<c>posts.index</c>) and the class names generated for them (<c>Views_Posts_Index</c>).</summary>
internal static class ViewNames
{
    public const string Extension = ".blade.html";

    /// <summary>
    /// The dotted name of a template: its path under the views root without the extension. A file outside the root
    /// is named from the part after its last <c>Views</c> folder, or from its file name.
    /// </summary>
    public static string FromPath(string path, string viewsRoot)
    {
        var normalized = path.Replace('\\', '/');
        var root = viewsRoot.Replace('\\', '/');
        string relative;
        if (root.Length > 0 && normalized.StartsWith(root.EndsWith("/") ? root : root + "/", StringComparison.OrdinalIgnoreCase))
        {
            relative = normalized.Substring(root.EndsWith("/") ? root.Length : root.Length + 1);
        }
        else
        {
            var marker = normalized.LastIndexOf("/Views/", StringComparison.OrdinalIgnoreCase);
            relative = marker >= 0 ? normalized.Substring(marker + "/Views/".Length) : Path.GetFileName(normalized);
        }
        if (relative.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            relative = relative.Substring(0, relative.Length - Extension.Length);
        return relative.Replace('/', '.');
    }

    /// <summary><c>components.post-card</c> becomes <c>Views_Components_PostCard</c>.</summary>
    public static string ClassName(string viewName)
    {
        var builder = new StringBuilder("Views");
        foreach (var segment in viewName.Split('.'))
        {
            builder.Append('_');
            var pascal = Pascal(segment);
            if (pascal.Length == 0 || char.IsDigit(pascal[0]))
                builder.Append('_');
            builder.Append(pascal);
        }
        return builder.ToString();
    }

    /// <summary>A component attribute or slot name as a prop name: <c>post-id</c> becomes <c>postId</c>.</summary>
    public static string PropName(string attribute)
    {
        var builder = new StringBuilder(attribute.Length);
        var upper = false;
        foreach (var c in attribute)
        {
            if (c == '-' || c == '_')
            {
                upper = builder.Length > 0;
                continue;
            }
            builder.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return builder.ToString();
    }

    private static string Pascal(string segment)
    {
        var builder = new StringBuilder(segment.Length);
        var upper = true;
        foreach (var c in segment)
        {
            if (!char.IsLetterOrDigit(c))
            {
                upper = true;
                continue;
            }
            builder.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return builder.ToString();
    }
}

/// <summary>
/// Whether a template reads the web request itself, and the templates it renders (layout, partials, components), so
/// that the generator can withhold the request-less <c>Render(model)</c> from a view whose output needs the request
/// (decision 34). Request use: <c>@csrf</c>, <c>@vite</c>, <c>@error</c>, <c>@auth</c>, <c>@guest</c>, <c>@can</c>,
/// <c>@cannot</c>, and a call of <c>old</c>, <c>route</c>, <c>session</c> or <c>user</c> in any C# the template holds.
/// The call is found in the C# tokens, so a local delegate named like a helper counts too: the cost is that
/// <c>Render(request, ...)</c> is required for that view, never a wrong render.
/// </summary>
internal static class RequestUse
{
    private static class HelperCall
    {
        /// <summary>
        /// Whether C# <paramref name="code"/> calls a helper. It works on the C# tokens, so a helper name in a string,
        /// a character or a comment is not a call (V1-N1), while one in an interpolation is: an interpolated string
        /// is parsed as an expression and searched for invocations.
        /// </summary>
        public static bool IsMatch(string code)
        {
            var tokens = SyntaxFactory.ParseTokens(code).ToList();
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.IsKind(SyntaxKind.InterpolatedStringToken) || token.Text.StartsWith("$", StringComparison.Ordinal))
                {
                    if (SyntaxFactory.ParseExpression(token.Text).DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(IsHelperInvocation))
                        return true;
                    continue;
                }
                if (!token.IsKind(SyntaxKind.IdentifierToken) || !IsHelperName(token.ValueText))
                    continue;
                if (i > 0 && (tokens[i - 1].IsKind(SyntaxKind.DotToken) || tokens[i - 1].IsKind(SyntaxKind.MinusGreaterThanToken) || tokens[i - 1].IsKind(SyntaxKind.QuestionToken)))
                    continue;
                var next = i + 1;
                if (next < tokens.Count && tokens[next].IsKind(SyntaxKind.LessThanToken))
                {
                    // user<Author>(): skip the type arguments.
                    var depth = 0;
                    for (; next < tokens.Count; next++)
                    {
                        if (tokens[next].IsKind(SyntaxKind.LessThanToken))
                            depth++;
                        else if (tokens[next].IsKind(SyntaxKind.GreaterThanToken) && --depth == 0)
                            break;
                        else if (tokens[next].IsKind(SyntaxKind.OpenParenToken) || tokens[next].IsKind(SyntaxKind.CloseParenToken))
                            break;
                    }
                    next++;
                }
                if (next < tokens.Count && tokens[next].IsKind(SyntaxKind.OpenParenToken))
                    return true;
            }
            return false;
        }

        private static bool IsHelperName(string name) => name is "old" or "route" or "session" or "user";

        private static bool IsHelperInvocation(InvocationExpressionSyntax call) => call.Expression switch
        {
            IdentifierNameSyntax name => IsHelperName(name.Identifier.ValueText),
            GenericNameSyntax name => IsHelperName(name.Identifier.ValueText),
            _ => false,
        };
    }

    /// <param name="references">View names (<c>layouts.app</c>) and, for components, <c>&lt;x-</c> + the tag name.</param>
    public static bool Reads(BladeDocument document, out List<string> references)
    {
        references = [];
        var reads = false;
        if (document.Extends?.Arguments is { } extends && BladeParser.TrySplitName(extends, "extends", [], out var layout, out var data))
        {
            references.Add(layout);
            reads |= data is { } d && HelperCall.IsMatch(d.Text);
        }
        reads |= document.Props?.Arguments is { } props && HelperCall.IsMatch(props.Text);
        foreach (var node in document.Nodes)
            reads |= Walk(node, references);
        return reads;
    }

    public const string ComponentPrefix = "<x-";

    private static bool Walk(BladeNode node, List<string> references)
    {
        switch (node)
        {
            case EchoNode echo:
                return HelperCall.IsMatch(echo.Expression.Text);
            case DirectiveNode directive:
            {
                var reads = directive.Name is "csrf" or "vite" || directive.Arguments is { } a && HelperCall.IsMatch(a.Text);
                if (directive.Name == "include" && directive.Arguments is { } args && BladeParser.TrySplitName(args, "include", [], out var view, out _))
                    references.Add(view);
                return reads;
            }
            case ConditionalNode conditional:
            {
                var reads = false;
                foreach (var branch in conditional.Branches)
                {
                    reads |= branch.Kind is "error" or "auth" or "guest" or "can" or "cannot"
                        || branch.Condition is { } c && HelperCall.IsMatch(c.Text);
                    reads |= WalkAll(branch.Body, references);
                }
                return reads;
            }
            case ForeachNode loop:
                return HelperCall.IsMatch(loop.Header.Text) | WalkAll(loop.Body, references) | (loop.Empty is { } empty && WalkAll(empty, references));
            case LoopNode loop:
                return HelperCall.IsMatch(loop.Header.Text) | WalkAll(loop.Body, references);
            case SectionNode section:
                return (section.Inline is { } inline && HelperCall.IsMatch(inline.Text)) | WalkAll(section.Body, references);
            case PushNode push:
                return WalkAll(push.Body, references);
            case ComponentNode component:
                references.Add(ComponentPrefix + component.Name);
                return Attributes(component.Attributes) | WalkAll(component.Children, references);
            case SlotNode slot:
                return Attributes(slot.Attributes) | WalkAll(slot.Body, references);
            default:
                return false;
        }
    }

    private static bool WalkAll(List<BladeNode> nodes, List<string> references)
    {
        var reads = false;
        foreach (var node in nodes)
            reads |= Walk(node, references);
        return reads;
    }

    private static bool Attributes(List<ComponentAttribute> attributes)
        => attributes.Any(static a => a.Kind == AttributeKind.Bound ? HelperCall.IsMatch(a.Value.Text) : a.Parts.Any(static p => p is Code c && HelperCall.IsMatch(c.Text)));
}
