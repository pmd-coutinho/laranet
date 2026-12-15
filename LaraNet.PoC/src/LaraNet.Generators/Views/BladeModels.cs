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
    EquatableArray<string> References = default,
    bool IsDefault = false);

/// <summary>One template file. Compared by value, so an unchanged file keeps its outputs cached.</summary>
internal sealed record ParsedTemplate(string Path, string Namespace, string Text, TemplateSignature Signature, bool HotReloadLiterals = false)
{
    public static ParsedTemplate Create(string path, string text, ViewOptions options)
    {
        var viewName = ViewNames.FromPath(path, options.ViewsRoot);
        var isComponent = viewName.StartsWith("components.", StringComparison.Ordinal) || MailViews.IsMailComponent(viewName);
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
            references.ToEquatableArray(),
            MailViews.IsPackageDefault(path));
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
    /// <summary>LN111: a literal translation key with no line in the fallback locale.</summary>
    UnknownTranslation,
    /// <summary>LN112: the replacements do not match the line's placeholders.</summary>
    TranslationPlaceholders,
    /// <summary>LN113 (a warning): another locale has no line for the key, or its placeholders differ.</summary>
    TranslationMissingInLocale,
    /// <summary>LN114: a translation file is not valid JSON.</summary>
    InvalidTranslationFile,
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
    EquatableArray<TemplateDiagnostic> Diagnostics,
    bool Overridden = false)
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
            if (name is "old" or "route" or "session" or "user" or "message" or "trans" or "trans_choice" or "lang")
            {
                errors.Add(new BladeError(BladeErrorKind.Syntax, $"'{name}' is reserved: it is a template helper ({name}{(name is "message" ? " in @error" : name is "lang" ? "" : "()")}), which a prop of that name would hide in the whole template. Rename the prop",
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
/// <c>@cannot</c>, <c>@lang</c>, <c>@choice</c>, a call of <c>old</c>, <c>route</c>, <c>session</c>, <c>user</c>, <c>__</c>, <c>__html</c>,
/// <c>trans</c> or <c>trans_choice</c>, and the <c>lang</c> helper, in any C# the template holds.
/// The call is found in the C# tokens, so a local delegate named like a helper counts too: the cost is that
/// <c>Render(request, ...)</c> is required for that view, never a wrong render. A template local named <c>lang</c>
/// (a <c>@foreach</c> or <c>@for</c> variable, a lambda or query parameter) shadows the <c>lang</c> helper, so reading
/// it is not request use.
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
        public static bool IsMatch(string code, bool langIsLocal = false)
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
                // M14: lang (the request's locale) is a property, read without a call. A template local named lang
                // (a loop variable, a lambda parameter) shadows the helper, as it does old or route (M10 P2-1).
                if (!langIsLocal && token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == "lang" &&
                    !(i > 0 && (tokens[i - 1].IsKind(SyntaxKind.DotToken) || tokens[i - 1].IsKind(SyntaxKind.MinusGreaterThanToken) || tokens[i - 1].IsKind(SyntaxKind.QuestionToken))) &&
                    ReadsLangHelper(code))
                    return true;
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

        // Whether code reads the lang helper: an identifier lang that is not a member name, not declared here (a
        // lambda parameter, a declaration, a pattern) and not inside a lambda whose parameter is lang. Code that does
        // not parse as an expression is read as using it.
        private static bool ReadsLangHelper(string code)
        {
            var expression = SyntaxFactory.ParseExpression(code);
            if (expression.ContainsDiagnostics || expression.FullSpan.Length < code.TrimEnd().Length)
                return true;
            foreach (var name in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (name.Identifier.ValueText != "lang")
                    continue;
                if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
                    continue;
                if (name.Parent is MemberBindingExpressionSyntax || name.Parent is NameColonSyntax || name.Parent is NameEqualsSyntax)
                    continue;
                if (!name.Ancestors().Any(static a => DeclaresLang(a)))
                    return true;
            }
            return false;
        }

        private static bool DeclaresLang(SyntaxNode node) => node switch
        {
            SimpleLambdaExpressionSyntax lambda => lambda.Parameter.Identifier.ValueText == "lang",
            ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters.Any(static p => p.Identifier.ValueText == "lang"),
            AnonymousMethodExpressionSyntax method => method.ParameterList?.Parameters.Any(static p => p.Identifier.ValueText == "lang") == true,
            QueryExpressionSyntax query => query.FromClause.Identifier.ValueText == "lang" ||
                query.Body.Clauses.Any(static c => c is FromClauseSyntax f && f.Identifier.ValueText == "lang" || c is LetClauseSyntax l && l.Identifier.ValueText == "lang"),
            _ => false,
        };

        /// <summary>The variable names a <c>@foreach</c> or <c>@for</c> header declares, and the code that runs outside them.</summary>
        public static (bool DeclaresLang, string OuterCode, string InnerCode) LoopHeader(string kind, string header)
        {
            var statement = SyntaxFactory.ParseStatement(kind == "foreach" ? "foreach (" + header + ") {}" : "for (" + header + ") {}");
            switch (statement)
            {
                case ForEachStatementSyntax each:
                    return (each.Identifier.ValueText == "lang", each.Expression.ToString(), string.Empty);
                case ForEachVariableStatementSyntax each:
                    return (each.Variable.DescendantTokens().Any(static t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == "lang" && t.Parent is SingleVariableDesignationSyntax),
                        each.Expression.ToString(), string.Empty);
                case ForStatementSyntax loop when loop.Declaration is { } declaration:
                {
                    var declares = declaration.Variables.Any(static v => v.Identifier.ValueText == "lang");
                    var parts = new List<string>();
                    foreach (var variable in declaration.Variables)
                    {
                        if (variable.Initializer is { } init)
                            parts.Add(init.Value.ToString());
                    }
                    if (loop.Condition is { } condition)
                        parts.Add(condition.ToString());
                    parts.AddRange(loop.Incrementors.Select(static i => i.ToString()));
                    return (declares, string.Empty, string.Join(";", parts));
                }
                default:
                    return (false, header, string.Empty);
            }
        }

        private static bool IsHelperName(string name) => name is "old" or "route" or "session" or "user" or "__" or "__html" or "trans" or "trans_choice";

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

    private static bool Walk(BladeNode node, List<string> references, bool langIsLocal = false)
    {
        switch (node)
        {
            case EchoNode echo:
                return echo.Helper is not null || HelperCall.IsMatch(echo.Expression.Text, langIsLocal);
            case DirectiveNode directive:
            {
                var reads = directive.Name is "csrf" or "vite" or "inertia" or "inertiaHead" || directive.Arguments is { } a && HelperCall.IsMatch(a.Text, langIsLocal);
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
                        || branch.Condition is { } c && HelperCall.IsMatch(c.Text, langIsLocal);
                    reads |= WalkAll(branch.Body, references, langIsLocal);
                }
                return reads;
            }
            case ForeachNode loop:
            {
                // @foreach (var lang in Model): the loop variable shadows the lang helper in the body.
                var (declares, outer, _) = HelperCall.LoopHeader("foreach", loop.Header.Text);
                return HelperCall.IsMatch(outer, langIsLocal) | WalkAll(loop.Body, references, langIsLocal || declares) | (loop.Empty is { } empty && WalkAll(empty, references, langIsLocal));
            }
            case LoopNode loop when loop.Kind == "for":
            {
                var (declares, _, inner) = HelperCall.LoopHeader("for", loop.Header.Text);
                var local = langIsLocal || declares;
                return HelperCall.IsMatch(inner.Length > 0 || declares ? inner : loop.Header.Text, local) | WalkAll(loop.Body, references, local);
            }
            case LoopNode loop:
                return HelperCall.IsMatch(loop.Header.Text, langIsLocal) | WalkAll(loop.Body, references, langIsLocal);
            case SectionNode section:
                return (section.Inline is { } inline && HelperCall.IsMatch(inline.Text, langIsLocal)) | WalkAll(section.Body, references, langIsLocal);
            case PushNode push:
                return WalkAll(push.Body, references, langIsLocal);
            case ComponentNode component:
                references.Add(ComponentPrefix + component.Name);
                return Attributes(component.Attributes, langIsLocal) | WalkAll(component.Children, references, langIsLocal);
            case SlotNode slot:
                return Attributes(slot.Attributes, langIsLocal) | WalkAll(slot.Body, references, langIsLocal);
            default:
                return false;
        }
    }

    private static bool WalkAll(List<BladeNode> nodes, List<string> references, bool langIsLocal = false)
    {
        var reads = false;
        foreach (var node in nodes)
            reads |= Walk(node, references, langIsLocal);
        return reads;
    }

    private static bool Attributes(List<ComponentAttribute> attributes, bool langIsLocal)
        => attributes.Any(a => a.Kind == AttributeKind.Bound ? HelperCall.IsMatch(a.Value.Text, langIsLocal) : a.Parts.Any(p => p is Code c && HelperCall.IsMatch(c.Text, langIsLocal)));
}
