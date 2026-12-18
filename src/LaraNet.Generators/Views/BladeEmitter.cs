using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Views;

/// <summary>
/// Turns one parsed template into a C# class. Every piece of C# taken from the template is preceded by a
/// <c>#line (start) - (end) offset "file"</c> directive, so compile errors and stack traces point at the template;
/// everything else is <c>#line hidden</c>.
/// </summary>
internal sealed class BladeEmitter
{
    private const string ViewsNs = "global::LaraNet.Core.Views";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private readonly ParsedTemplate _template;
    private readonly BladeDocument _document;
    private readonly Dictionary<string, TemplateSignature> _views;
    private readonly SourceText _text;
    private readonly List<TemplateDiagnostic> _diagnostics = [];
    private readonly HashSet<DirectiveNode> _invalidUses = [];
    private List<PropDeclaration> _props = [];
    private bool _modelValid = true;
    private int _counter;

    /// <summary>The locals holding the message of each enclosing @error, innermost last (for lambdas inside them).</summary>
    private readonly List<string> _errorScopes = [];

    private const string DoubleQuotes = "C# strings take double quotes, as in old(\"email\"); single quotes hold one character";

    /// <summary>M18: the variant <c>&lt;x-mail::&gt;</c> tags resolve to (<c>html</c> or <c>text</c>).</summary>
    private readonly string _variant;

    /// <summary>M18: this emitter writes the text twin of a Markdown mail view.</summary>
    private readonly bool _twin;

    /// <summary>M18: the view uses mail components, so a text twin is written after it.</summary>
    private bool _hasTwin;

    private BladeEmitter(ParsedTemplate template, EquatableArray<TemplateSignature> signatures, string? variant = null, bool twin = false)
    {
        _template = template;
        _text = SourceText.From(template.Text);
        _document = BladeParser.Parse(template.Text);
        _variant = variant ?? MailViews.VariantOf(template.Signature.ViewName);
        _twin = twin;
        _views = new Dictionary<string, TemplateSignature>(StringComparer.Ordinal);
        foreach (var signature in signatures)
        {
            // A package's default view gives way to the application's view of the same name.
            if (signature.IsDefault && _views.TryGetValue(signature.ViewName, out var existing) && !existing.IsDefault)
                continue;
            _views[signature.ViewName] = signature;
        }
    }

    private bool TryComponent(string tag, out TemplateSignature target)
        => _views.TryGetValue(MailViews.ComponentView(tag, _variant), out target)
            || (!tag.StartsWith(MailViews.Prefix, StringComparison.Ordinal) && _views.TryGetValue("components." + tag + ".index", out target));

    private TemplateSignature Signature => _template.Signature;

    private bool IsComponent => Signature.IsComponent;

    private const string PaginationViewPrefix = "vendor.pagination.";

    private string ModelType => ValidModel is { } model ? model.Trim().Text : "object?";

    /// <summary>The @model type when there is one and it is a valid C# type; otherwise the view is untyped.</summary>
    private Code? ValidModel => _document.Model?.Arguments is { } model && !IsComponent && _modelValid ? model : null;

    public static GeneratedTemplate Emit(ParsedTemplate template, EquatableArray<TemplateSignature> signatures)
    {
        var signature = template.Signature;
        if (signature.IsDefault && signatures.Any(s => s.ViewName == signature.ViewName && !s.IsDefault))
        {
            // Replaced by the application's view: nothing is generated for it.
            return new GeneratedTemplate(template.Path, signature.ViewName, signature.ClassName + ".default.g.cs", template.Text,
                null, string.Empty, string.Empty, -1, -1, Collides: true, default, Overridden: true);
        }
        return new BladeEmitter(template, signatures).Run(signatures);
    }

    private GeneratedTemplate Run(EquatableArray<TemplateSignature> signatures)
    {
        foreach (var error in _document.Errors)
            Report(error.Kind switch
            {
                BladeErrorKind.UnknownDirective => ViewDiagnosticKind.UnknownDirective,
                BladeErrorKind.Placement => ViewDiagnosticKind.Placement,
                BladeErrorKind.UnsafeContext => ViewDiagnosticKind.UnsafeContext,
                _ => ViewDiagnosticKind.Syntax,
            }, error.Start, error.Length, error.Message);

        var collides = signatures.Any(s => s.ClassName == Signature.ClassName && s.ViewName != Signature.ViewName);
        if (collides)
        {
            var other = signatures.First(s => s.ClassName == Signature.ClassName && s.ViewName != Signature.ViewName);
            Report(ViewDiagnosticKind.NameCollision, 0, 0,
                $"Views '{Signature.ViewName}' and '{other.ViewName}' both generate the class '{Signature.ClassName}'. Rename one of the files");
        }

        ValidateDeclarations();

        var modelStart = -1;
        var modelEnd = -1;
        if (ValidModel is { } modelCode)
        {
            var trimmed = modelCode.Trim();
            modelStart = trimmed.Start;
            modelEnd = trimmed.End;
        }

        var body = new CodeBuilder(_template.Path, _text, 3);
        EmitTopLevel(body);
        string? twinSource = null;
        if (!_twin && !IsComponent && Signature.References.Any(static r => r.StartsWith(RequestUse.ComponentPrefix + MailViews.Prefix, StringComparison.Ordinal)))
        {
            _hasTwin = true;
            var twinTemplate = _template with { Signature = Signature with { ClassName = Signature.ClassName + MailViews.TwinSuffix } };
            var twin = new BladeEmitter(twinTemplate, signatures, "text", twin: true).Run(signatures);
            foreach (var diagnostic in twin.Diagnostics)
            {
                if (!_diagnostics.Contains(diagnostic))
                    _diagnostics.Add(diagnostic with { Message = "In the text part of this mail view: " + diagnostic.Message });
            }
            twinSource = twin.Source;
        }
        var source = _diagnostics.Count == 0 ? BuildClass(body, stub: false, untyped: false) + twinSource : null;
        var stub = BuildClass(null, stub: true, untyped: false);
        var untypedStub = BuildClass(null, stub: true, untyped: true);
        var hint = collides
            ? $"{Signature.ClassName}.{StableHash(_template.Path):x8}.g.cs"
            : $"{Signature.ClassName}.g.cs";
        return new GeneratedTemplate(
            _template.Path,
            Signature.ViewName,
            hint,
            _template.Text,
            source,
            stub,
            untypedStub,
            modelStart,
            modelEnd,
            collides,
            _diagnostics.ToEquatableArray());
    }

    // ---------------------------------------------------------------------------------------------- declarations

    private void ValidateDeclarations()
    {
        if (IsComponent)
        {
            if (_document.Model is { } model)
                Report(ViewDiagnosticKind.Placement, model, "A component has props, not a model: replace @model with @props(...)");
            if (_document.Extends is { } extends)
                Report(ViewDiagnosticKind.Placement, extends, "A component cannot @extends a layout");
            if (_document.Props?.Arguments is { } propsCode)
            {
                var errors = new List<BladeError>();
                _props = PropDeclaration.Parse(propsCode, errors);
                foreach (var error in errors)
                    Report(ViewDiagnosticKind.Syntax, error.Start, error.Length, error.Message);
                if (errors.Count == 0)
                    CheckCode(SyntaxFactory.ParseParameterList("(" + propsCode.Text + ")", 0, ParseOptions), propsCode.Start, 1);
            }
        }
        else if (_document.Props is { } props)
        {
            Report(ViewDiagnosticKind.Placement, props, "@props is only valid in a component (a template under Views/components/). A view declares @model(Type)");
        }

        if (_document.Model?.Arguments is { } modelCode && !IsComponent)
        {
            // An invalid model type is reported once; the stubs then use object?, so the compiler adds nothing.
            var trimmed = modelCode.Trim();
            var type = SyntaxFactory.ParseTypeName(trimmed.Text, 0, ParseOptions);
            if (trimmed.IsBlank || type.ContainsDiagnostics || type.FullSpan.Length != trimmed.Text.Length)
            {
                Report(ViewDiagnosticKind.Syntax, modelCode.Start, modelCode.Text.Length, $"'{trimmed.Text}' is not a C# type. Write @model(Namespace.TypeName)");
                _modelValid = false;
            }
            else if (!CheckCode(type, trimmed.Start, 0))
            {
                _modelValid = false;
            }
        }

        foreach (var use in _document.Uses)
        {
            if (use.Arguments is not { } code)
                continue;
            var trimmed = code.Trim();
            var unit = SyntaxFactory.ParseCompilationUnit("using " + trimmed.Text + ";", 0, ParseOptions);
            if (trimmed.IsBlank || unit.ContainsDiagnostics || unit.Usings.Count != 1 || unit.Members.Count != 0)
            {
                Report(ViewDiagnosticKind.Syntax, code.Start, code.Text.Length, $"'{trimmed.Text}' is not a namespace or 'Alias = Type'. Write @use(Namespace) or @use(Alias = Namespace.Type)");
                _invalidUses.Add(use);
            }
            else if (!CheckCode(unit, trimmed.Start, "using ".Length))
            {
                _invalidUses.Add(use);
            }
        }

        if (_document.Extends?.Arguments is { } extendsCode && !IsComponent)
        {
            var errors = new List<BladeError>();
            if (BladeParser.TrySplitName(extendsCode, "extends", errors, out var layout, out var layoutModel))
            {
                if (ResolveView(layout, extendsCode, "@extends") is not null)
                    CheckExtendsCycle(layout, extendsCode);
                if (layoutModel is { } model)
                    CheckExpression(model, "The layout's model");
            }
            foreach (var error in errors)
                Report(ViewDiagnosticKind.Syntax, error.Start, error.Length, error.Message);
        }
    }

    /// <summary>
    /// Follows the @extends chain from <paramref name="layout"/>. A chain that comes back to this view would recurse
    /// until the process runs out of stack, so it is a build error at this view's @extends.
    /// </summary>
    private void CheckExtendsCycle(string layout, Code at)
    {
        var chain = new List<string> { Signature.ViewName, layout };
        var current = layout;
        while (current != Signature.ViewName)
        {
            if (!_views.TryGetValue(current, out var next) || next.Extends is not { } parent)
                return;
            if (parent != Signature.ViewName && chain.Contains(parent))
                return; // A cycle further up that does not include this view; its members report it.
            chain.Add(parent);
            current = parent;
        }
        Report(ViewDiagnosticKind.Placement, at.Start, at.Text.Length,
            $"@extends cycle: {string.Join(" extends ", chain)}. A layout cannot extend, directly or through other layouts, a view that extends it");
    }

    // ---------------------------------------------------------------------------------------------- template code checks

    /// <summary>
    /// Checks that <paramref name="code"/> is exactly one C# expression. Echoes and directive arguments are pasted
    /// into a generated call, so anything else (a ')' that closes the call, statements, a // comment) would change
    /// the generated code around it.
    /// </summary>
    private bool CheckExpression(Code code, string what)
    {
        var expression = SyntaxFactory.ParseExpression(code.Text, 0, ParseOptions, consumeFullText: true);
        if (FirstError(expression) is { } error)
        {
            // Text after a complete expression is kept as skipped tokens; point at it rather than at the start.
            var skipped = expression.DescendantTrivia(descendIntoTrivia: true).FirstOrDefault(static t => t.IsKind(SyntaxKind.SkippedTokensTrivia));
            var at = skipped.IsKind(SyntaxKind.SkippedTokensTrivia) ? skipped.SpanStart : error.Location.SourceSpan.Start;
            Report(ViewDiagnosticKind.Syntax, code.Start + Math.Min(at, code.Text.Length), Math.Max(error.Location.SourceSpan.Length, 1),
                $"{what} must be one C# expression: {error.GetMessage(CultureInfo.InvariantCulture)}{QuoteHint(error)}");
            return false;
        }
        return CheckCode(expression, code.Start, 0);
    }

    /// <summary>
    /// M14: <c>@lang(args)</c> and <c>@choice(args)</c> write <c>__(args)</c> and <c>trans_choice(args)</c> encoded, as
    /// <c>{{ }}</c> does. Laravel echoes them raw; the dialect keeps <c>{!! !!}</c> the only raw output.
    /// </summary>
    private void EmitTranslationEcho(CodeBuilder code, EchoNode echo, string helper)
    {
        var directive = helper == "__" ? "lang" : "choice";
        if (string.IsNullOrWhiteSpace(echo.Expression.Text))
            return; // the parser has reported that the directive needs arguments
        if (!CheckArguments(echo.Expression, directive, out var list))
            return;
        if (list.Arguments.Count < (helper == "__" ? 1 : 2))
        {
            Report(ViewDiagnosticKind.Syntax, echo.Start, echo.End - echo.Start, helper == "__"
                ? "@lang needs a key: @lang('messages.welcome') or @lang('messages.welcome', (\"name\", Model.Name))"
                : "@choice needs a key and a count: @choice('messages.apples', Model.Count)");
            return;
        }
        if (echo.Context == HtmlContext.UnquotedAttribute || echo.Context == HtmlContext.Tag)
        {
            Report(ViewDiagnosticKind.UnsafeContext, echo.Start, echo.End - echo.Start,
                $"@{directive} writes text, which is only safe in text or a quoted attribute value. Quote the value: name=\"@{directive}(...)\"");
            return;
        }
        var call = helper == "__" ? "__write_lang(ref __w, " : "__write_choice(ref __w, ";
        code.Mapped(echo.Expression, call, ");");
    }

    /// <summary>Checks a directive's argument list, such as the arguments of @json or @class.</summary>
    private bool CheckArguments(Code code, string directive, out ArgumentListSyntax list)
    {
        list = SyntaxFactory.ParseArgumentList("(" + code.Text + ")", 0, ParseOptions, consumeFullText: true);
        if (FirstError(list) is { } error)
        {
            Report(ViewDiagnosticKind.Syntax, code.Start + Math.Max(0, Math.Min(error.Location.SourceSpan.Start - 1, code.Text.Length)), Math.Max(error.Location.SourceSpan.Length, 1),
                $"The arguments of @{directive} must be C# arguments: {error.GetMessage(CultureInfo.InvariantCulture)}{QuoteHint(error)}");
            return false;
        }
        return CheckCode(list, code.Start, 1);
    }

    /// <summary>P2-7: Blade's <c>old('email')</c> is a C# character literal with too many characters (CS1012).</summary>
    private static string QuoteHint(Diagnostic error) => error.Id == "CS1012" ? ". " + DoubleQuotes : string.Empty;

    private static Diagnostic? FirstError(SyntaxNode node)
        => node.GetDiagnostics().FirstOrDefault(static d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>
    /// Template code may not use a // comment, which would comment out the rest of the generated line, or a name
    /// starting with <c>__</c>, which is reserved for the generated code (<c>__w</c>, <c>__ctx</c>): a template
    /// cannot reach the writer except through echoes, so <c>{!! !!}</c> stays the only raw output.
    /// </summary>
    private bool CheckCode(SyntaxNode node, int start, int shift)
    {
        var ok = true;
        foreach (var trivia in node.DescendantTrivia(descendIntoTrivia: true))
        {
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
            {
                Report(ViewDiagnosticKind.Syntax, start + trivia.SpanStart - shift, Math.Max(trivia.Span.Length, 1),
                    "A // comment is not allowed in template code: it would comment out the generated code after it. Use /* */ or {{-- --}}");
                ok = false;
            }
        }
        foreach (var token in node.DescendantTokens(descendIntoTrivia: true))
        {
            // old('e'): a one-character literal parses, then fails to convert to string far from the cause.
            if (token.IsKind(SyntaxKind.CharacterLiteralToken) && token.Parent?.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
                && call.Expression is IdentifierNameSyntax { Identifier.ValueText: "old" or "route" or "session" or "__" or "__html" or "trans" or "trans_choice" })
            {
                Report(ViewDiagnosticKind.Syntax, start + token.SpanStart - shift, token.Span.Length, $"{token.Text} is a character: {DoubleQuotes}");
                ok = false;
            }
            // M14: Laravel's __("key") helper and its HTML form __html("key") are the names starting with "__" that
            // template code may call.
            if (token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText is "__" or "__html" && token.Parent is IdentifierNameSyntax { Parent: InvocationExpressionSyntax invocation } helperName && invocation.Expression == helperName)
                continue;
            if (token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText.StartsWith("__", StringComparison.Ordinal))
            {
                Report(ViewDiagnosticKind.Syntax, start + token.SpanStart - shift, token.Span.Length,
                    $"'{token.ValueText}': names starting with '__' are reserved for the generated code");
                ok = false;
            }
        }
        return ok;
    }

    /// <summary>
    /// P2-4: the request-less <c>Render</c> renders when the response is written, after the web middleware, where a
    /// request directive would fail without the HTML 500 page. A view that reads the request, itself or through its
    /// layout, partials and components, gets it as a compile error that names the overload to use.
    /// </summary>
    private void EmitRequestOnly(CodeBuilder code)
    {
        if (ReadsRequest() is not { } reader)
            return;
        var through = reader == Signature.ViewName ? string.Empty : $" through '{reader}'";
        var message = $"The view '{Signature.ViewName}' reads the request{through} (@csrf, @error, @auth, @can, @vite, old(), route(), session(), user(), or the request's locale through @lang, @choice, __(), __html(), trans(), trans_choice() or lang). " +
            "Render it with Render(request, ...) from a web route; ViewRenderer.RenderToString(new " + Signature.ClassName + "(...)) renders it without one.";
        code.Line($"[global::System.Obsolete({Literal(message)}, true)]");
    }

    /// <summary>The first template, in this view's closure of layouts, partials and components, that reads the request.</summary>
    private string? ReadsRequest()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<TemplateSignature>();
        pending.Push(Signature);
        while (pending.Count > 0)
        {
            var view = pending.Pop();
            if (!seen.Add(view.ViewName))
                continue;
            if (view.UsesRequest)
                return view.ViewName;
            foreach (var reference in view.References)
            {
                if (reference.StartsWith(RequestUse.ComponentPrefix, StringComparison.Ordinal))
                {
                    var tag = reference.Substring(RequestUse.ComponentPrefix.Length);
                    if (TryComponent(tag, out var component))
                        pending.Push(component);
                }
                else if (_views.TryGetValue(reference, out var target))
                {
                    pending.Push(target);
                }
            }
        }
        return null;
    }

    private TemplateSignature? ResolveView(string name, Code at, string directive)
    {
        if (_views.TryGetValue(name, out var view) && !view.IsComponent)
            return view;
        var message = view.ViewName is not null
            ? $"'{name}' is a component: use <x-{name.Substring("components.".Length)}> instead of {directive}"
            : $"Unknown view '{name}' in {directive}. Views are .blade.html files under the views folder; '{name}' would be {name.Replace('.', '/')}{ViewNames.Extension}";
        Report(ViewDiagnosticKind.UnknownView, at.Start, at.Text.Length, message);
        return null;
    }

    // ---------------------------------------------------------------------------------------------- class

    private string BuildClass(CodeBuilder? body, bool stub, bool untyped)
    {
        var path = _template.Path;
        var cls = Signature.ClassName;
        var code = new CodeBuilder(path, _text, 0);
        code.Line("// <auto-generated/>");
        code.Line($"// LaraNet Blade view '{Signature.ViewName}'.");
        code.Line("#nullable enable");
        code.Line($"namespace {_template.Namespace}");
        code.Line("{");
        code.Indent++;
        code.Raw("#line hidden");
        code.Line($"using {ViewsNs.Substring("global::".Length)};");
        foreach (var use in _document.Uses)
        {
            if (use.Arguments is { } useCode && !_invalidUses.Contains(use))
                code.Mapped(useCode.Trim(), "using ", ";");
        }
        code.Line(string.Empty);
        code.Line($"/// <summary>Generated from the template '{Signature.ViewName}'.</summary>");
        code.Line("[global::System.CodeDom.Compiler.GeneratedCode(\"LaraNet.Generators\", \"0.4\")]");

        var modelType = untyped ? "object?" : ModelType;
        var markdownMail = _hasTwin && !stub ? ", global::LaraNet.Mail.IMarkdownMailView" : string.Empty;
        if (IsComponent)
        {
            code.Line($"internal sealed partial class {cls} : {ViewsNs}.ComponentTemplate");
        }
        else if (!untyped && ValidModel is { } modelCode)
        {
            code.Line($"internal sealed partial class {cls} : {ViewsNs}.ViewTemplate<");
            code.Mapped(modelCode.Trim(), string.Empty, ">" + markdownMail);
        }
        else
        {
            code.Line($"internal sealed partial class {cls} : {ViewsNs}.ViewTemplate<object?>{markdownMail}");
        }
        code.Line("{");
        code.Indent++;
        if (markdownMail.Length > 0)
        {
            code.Line("/// <summary>The text part of this Markdown mail: the same view with the text mail components.</summary>");
            code.Line($"public {ViewsNs}.Template CreateTextView() => new {cls}{MailViews.TwinSuffix}(Model);");
            code.Line(string.Empty);
        }
        // M23: a view under vendor/pagination/ whose model is the PaginationView is one of the views a paginator's
        // Links() renders (Laravel's pagination:: namespace). The app's view with the same name replaces the package's.
        if (!stub && !_twin && !untyped && Signature.ViewName.StartsWith(PaginationViewPrefix, StringComparison.Ordinal)
            && (ModelType == "PaginationView" || ModelType.EndsWith(".PaginationView", StringComparison.Ordinal)))
        {
            code.Line("/// <summary>Registers this view for paginators' Links() (Laravel's pagination:: views).</summary>");
            code.Line("#pragma warning disable CA2255");
            code.Line("[global::System.Runtime.CompilerServices.ModuleInitializer]");
            code.Line("#pragma warning restore CA2255");
            code.Line($"internal static void __RegisterPaginationView() => global::LaraNet.Core.Pagination.PaginationViews.Register(\"{Signature.ViewName}\", static model => new {cls}(model));");
            code.Line(string.Empty);
        }
        // M24: a view under errors/ whose model is the ErrorPage is the page of its status (errors/404) or class
        // (errors/4xx), as Laravel's errors:: views are.
        if (!stub && !_twin && !untyped && Signature.ViewName.StartsWith("errors.", StringComparison.Ordinal)
            && (ModelType == "ErrorPage" || ModelType.EndsWith(".ErrorPage", StringComparison.Ordinal)))
        {
            code.Line("/// <summary>Registers this view as an error page (Laravel's errors:: views).</summary>");
            code.Line("#pragma warning disable CA2255");
            code.Line("[global::System.Runtime.CompilerServices.ModuleInitializer]");
            code.Line("#pragma warning restore CA2255");
            code.Line($"internal static void __RegisterErrorView() => global::LaraNet.Core.Exceptions.ErrorViews.Register(\"{Signature.ViewName}\", static model => new {cls}(model));");
            code.Line(string.Empty);
        }
        if (!stub && !_twin && Signature.ViewName == MailViews.NotificationEmail)
        {
            code.Line("/// <summary>Registers this view as the notification mail template (Laravel's notifications::email).</summary>");
            code.Line("#pragma warning disable CA2255");
            code.Line("[global::System.Runtime.CompilerServices.ModuleInitializer]");
            code.Line("#pragma warning restore CA2255");
            code.Line($"internal static void __RegisterNotificationEmail() => global::LaraNet.Notifications.NotificationMailViews.Register(static model => new {cls}(model));");
            code.Line(string.Empty);
        }

        if (!IsComponent)
        {
            // M19: the dotted name, for assertViewIs.
            code.Line($"public override string ViewName => \"{Signature.ViewName.Replace("\\", "\\\\").Replace("\"", "\\\"")}\";");
            code.Line(string.Empty);
        }

        if (IsComponent)
        {
            foreach (var prop in _props)
            {
                code.Mapped(prop.Type, "public ", string.Empty);
                if (prop.Default is { } value)
                {
                    code.Line($"{prop.Identifier} {{ get; init; }} =");
                    code.Mapped(value, string.Empty, ";");
                }
                else
                {
                    code.Line($"{prop.Identifier} {{ get; init; }} = default!;");
                }
            }
        }
        else if (_twin)
        {
            code.Line($"public {cls}({modelType} model) : base(model) {{ }}");
        }
        else if (modelType == "object?")
        {
            code.Line($"public {cls}(object? model = null) : base(model) {{ }}");
            code.Line(string.Empty);
            code.Line("/// <summary>A response that renders this view.</summary>");
            EmitRequestOnly(code);
            code.Line($"public static global::LaraNet.Core.Http.Response Render(int statusCode = 200) => {ViewsNs}.ViewRenderer.ToResponse(new {cls}(null), statusCode);");
            code.Line(string.Empty);
            code.Line("/// <summary>Renders this view for a web request: @csrf, old(), @error, @auth, route() and @vite read the request.</summary>");
            code.Line($"public static global::LaraNet.Core.Http.Response Render(global::LaraNet.Core.Http.Request request, int statusCode = 200) => global::LaraNet.Core.Web.WebViews.View(request, new {cls}(null), statusCode);");
        }
        else
        {
            code.Line($"public {cls}({modelType} model) : base(model) {{ }}");
            code.Line(string.Empty);
            code.Line("/// <summary>A response that renders this view.</summary>");
            EmitRequestOnly(code);
            code.Line($"public static global::LaraNet.Core.Http.Response Render({modelType} model, int statusCode = 200) => {ViewsNs}.ViewRenderer.ToResponse(new {cls}(model), statusCode);");
            code.Line(string.Empty);
            code.Line("/// <summary>Renders this view for a web request: @csrf, old(), @error, @auth, route() and @vite read the request.</summary>");
            code.Line($"public static global::LaraNet.Core.Http.Response Render(global::LaraNet.Core.Http.Request request, {modelType} model, int statusCode = 200) => global::LaraNet.Core.Web.WebViews.View(request, new {cls}(model), statusCode);");
        }

        code.Line(string.Empty);
        code.Line($"protected override void ExecuteCore({ViewsNs}.ViewContext __ctx)");
        code.Line("{");
        if (stub || body is null)
        {
            code.Indent++;
            code.Line($"throw new global::System.InvalidOperationException(\"The template '{Signature.ViewName}' has build errors (LaraNet diagnostics LN100-LN114).\");");
            code.Indent--;
        }
        else
        {
            code.Append(body);
        }
        code.Line("}");
        code.Indent--;
        code.Line("}");
        code.Indent--;
        code.Line("}");
        return code.ToString();
    }

    // ---------------------------------------------------------------------------------------------- bodies

    private void EmitTopLevel(CodeBuilder code)
    {
        code.Line("var __w = __ctx.Writer;");
        // Blade's helpers (old, route, session, user, and message inside @error) are members of Template, so a
        // template local with the same name shadows them instead of colliding with them.
        // Blade's $loop. A local, so each render has its own; slots and sections are lambdas and capture it.
        if (ContainsForeach(_document.Nodes))
            code.Line($"var loop = new {ViewsNs}.LoopScope();");
        var extending = _document.Extends is not null && !IsComponent;
        EmitNodes(code, _document.Nodes, extending);
        if (!extending || _document.Extends?.Arguments is not { } args)
            return;
        var errors = new List<BladeError>();
        if (!BladeParser.TrySplitName(args, "extends", errors, out var layoutName, out var modelArgument))
            return;
        if (!_views.TryGetValue(layoutName, out var layout) || layout.IsComponent)
            return;
        EmitTemplateCall(code, layout, modelArgument, args, "@extends");
    }

    private static bool ContainsForeach(List<BladeNode> nodes)
    {
        foreach (var node in nodes)
        {
            var found = node switch
            {
                ForeachNode => true,
                ConditionalNode conditional => conditional.Branches.Any(static b => ContainsForeach(b.Body)),
                LoopNode loop => ContainsForeach(loop.Body),
                SectionNode section => ContainsForeach(section.Body),
                PushNode push => ContainsForeach(push.Body),
                ComponentNode component => ContainsForeach(component.Children),
                SlotNode slot => ContainsForeach(slot.Body),
                _ => false,
            };
            if (found)
                return true;
        }
        return false;
    }

    private void EmitTemplateCall(CodeBuilder code, TemplateSignature target, Code? modelArgument, Code directiveArguments, string directive)
    {
        var type = $"global::{_template.Namespace}.{target.ClassName}";
        if (modelArgument is { } model)
        {
            if (directive != "@extends")
                CheckExpression(model, $"The model of {directive}");
            code.Mapped(model, $"new {type}(", ").Execute(__ctx);");
        }
        else if (!target.HasModel)
        {
            code.Line($"new {type}(null).Execute(__ctx);");
        }
        else if (IsComponent)
        {
            Report(ViewDiagnosticKind.Placement, directiveArguments.Start, directiveArguments.Text.Length,
                $"'{target.ViewName}' declares a model and a component has none to pass on: write {directive}('{target.ViewName}', value)");
        }
        else
        {
            // The view's own model, like Blade passing the parent's variables. A type mismatch is reported at the directive.
            code.Mapped(new Code("Model", directiveArguments.Start), $"new {type}(", ").Execute(__ctx);");
        }
    }

    private void EmitNodes(CodeBuilder code, List<BladeNode> nodes, bool extending)
    {
        BladeNode? previous = null;
        foreach (var node in nodes)
        {
            // M18: Laravel compiles a component tag to PHP, whose closing ?> eats the newline after it; the mail
            // components follow it, so a Markdown mail's text part has Laravel's line breaks (MailViews.cs).
            if (previous is ComponentNode closed && node is TextNode text && MailViews.EatsNewlineAfter(closed.Name, text.Text, out var rest))
                EmitNode(code, new TextNode(rest, text.Start, text.End), extending);
            else
                EmitNode(code, node, extending);
            previous = node;
        }
    }

    private void EmitNode(CodeBuilder code, BladeNode node, bool extending)
    {
        switch (node)
        {
            case TextNode text:
                if (extending)
                {
                    if (!string.IsNullOrWhiteSpace(text.Text))
                        OutsideSection(text.Start + (text.Text.Length - text.Text.TrimStart().Length), text.Text.Trim().Length);
                    return;
                }
                if (text.Text.Length > 0)
                    code.Line($"__w.WriteLiteral({Utf8Literal(text.Text)});");
                return;

            case EchoNode echo:
                if (extending)
                {
                    OutsideSection(echo.Start, echo.End - echo.Start);
                    return;
                }
                if (echo.Helper is { } helper)
                {
                    EmitTranslationEcho(code, echo, helper);
                    return;
                }
                CheckExpression(echo.Expression, echo.Raw ? "{!! !!}" : "{{ }}");
                if (echo.Raw)
                {
                    code.Mapped(echo.Expression, "__w.WriteRaw(", ");");
                }
                else if (echo.Context == HtmlContext.UnquotedAttribute)
                {
                    Report(ViewDiagnosticKind.UnsafeContext, echo.Start, echo.End - echo.Start,
                        "{{ }} in an unquoted attribute value: a space or '=' in the value would add attributes. Quote the value: name=\"{{ ... }}\"");
                }
                else if (echo.Context == HtmlContext.Tag)
                {
                    // Between attributes only an AttributeBag can be written; anything else is a build error.
                    code.Mapped(echo.Expression, "__w.WriteAttributes(", ");");
                }
                else if (echo.Context.IsQuotedAttribute())
                {
                    // A Slot written here renders in attribute-value mode; any other value is encoded as usual.
                    code.Mapped(echo.Expression, "__w.WriteAttributeValue(", ");");
                }
                else
                {
                    code.Mapped(echo.Expression, "__w.Write(", ");");
                }
                return;

            case ConditionalNode conditional:
                EmitConditional(code, conditional, extending);
                return;

            case ForeachNode loop:
                EmitForeach(code, loop, extending);
                return;

            case LoopNode loop:
                CheckLoopHeader(loop);
                code.Mapped(loop.Header, loop.Kind + " (", ")");
                code.Line("{");
                code.Indent++;
                EmitNodes(code, loop.Body, extending);
                code.Indent--;
                code.Line("}");
                return;

            case SectionNode section:
                EmitSection(code, section);
                return;

            case PushNode push:
                code.Line($"__ctx.BeginPush({Literal(push.Stack)}, prepend: {(push.Prepend ? "true" : "false")});");
                EmitNodes(code, push.Body, extending: false);
                code.Line("__ctx.EndPush();");
                return;

            case ComponentNode component:
                if (extending)
                {
                    OutsideSection(component.Start, component.TagEnd - component.Start);
                    return;
                }
                if (component.Context.IsInTag())
                {
                    Report(ViewDiagnosticKind.UnsafeContext, component.Start, component.TagEnd - component.Start,
                        $"<x-{component.Name}> writes the component's HTML, so it cannot be {component.Context.Describe()}. Put the component in text");
                    return;
                }
                EmitComponent(code, component);
                return;

            case SlotNode slot:
                Report(ViewDiagnosticKind.Placement, slot.Start, slot.End - slot.Start, "<x-slot> is only valid directly inside a component tag");
                return;

            case DirectiveNode directive:
                EmitDirective(code, directive, extending);
                return;
        }
    }

    private void CheckLoopHeader(LoopNode loop)
    {
        if (loop.Kind == "while")
        {
            CheckExpression(loop.Header, "The condition of @while");
            return;
        }
        var statement = SyntaxFactory.ParseStatement("for (" + loop.Header.Text + ") {}", 0, ParseOptions, consumeFullText: true);
        if (statement is not ForStatementSyntax || FirstError(statement) is not null)
        {
            Report(ViewDiagnosticKind.Syntax, loop.Header.Start, Math.Max(loop.Header.Text.Length, 1),
                "@for expects (initializer; condition; iterator), for example @for (var i = 0; i < 3; i++)");
            return;
        }
        CheckCode(statement, loop.Header.Start, "for (".Length);
    }

    private void OutsideSection(int start, int length)
        => Report(ViewDiagnosticKind.Placement, start, length,
            "This view @extends a layout, so only @section and @push blocks are rendered. Move this content into a @section");

    private void EmitConditional(CodeBuilder code, ConditionalNode node, bool extending)
    {
        // @error sets the context's error message, which the `message` member reads, and restores the outer one
        // afterwards, so @error blocks nest and a template local named `message` does not collide with anything.
        var scoped = node.Branches.Count > 0 && node.Branches[0].Kind == "error";
        string? errorLocal = null;
        if (scoped)
        {
            errorLocal = $"__error{_counter++}";
            code.Line("{");
        }
        foreach (var branch in node.Branches)
        {
            switch (branch.Kind)
            {
                case "if":
                    code.Mapped(Condition(branch), "if (", ")");
                    break;
                case "elseif":
                    code.Mapped(Condition(branch), "else if (", ")");
                    break;
                case "unless":
                    code.Mapped(Condition(branch), "if (!(", "))");
                    break;
                case "isset":
                    code.Mapped(Condition(branch), "if ((", ") is not null)");
                    break;
                case "auth":
                    code.Line("if (__ctx.Environment.IsAuthenticated)");
                    break;
                case "guest":
                    code.Line("if (!__ctx.Environment.IsAuthenticated)");
                    break;
                case "can":
                case "cannot":
                    if (branch.Condition is { } ability && CheckArguments(ability, branch.Kind, out _))
                        code.Mapped(ability, branch.Kind == "can" ? "if (__ctx.Environment.Can(" : "if (!__ctx.Environment.Can(", "))");
                    else
                        code.Line("if (false)");
                    break;
                case "error":
                {
                    // Blade's $message: the field's first error, a local of the block. The field is a quoted name, or a
                    // C# string expression (a component's prop: @error(name)).
                    var errors = new List<BladeError>();
                    if (branch.Condition is { } expression && expression.Trim().Text is { Length: > 0 } text && text[0] is not ('\'' or '"'))
                    {
                        if (CheckArguments(expression, "error", out _))
                            code.Mapped(expression.Trim(), $"var {errorLocal} = __ctx.Environment.Error(", ");");
                        else
                            code.Line($"string? {errorLocal} = null;");
                        BeginError(code, errorLocal!);
                    }
                    else if (branch.Condition is { } args && BladeParser.TrySplitName(args, "error", errors, out var field, out var rest))
                    {
                        if (rest is not null)
                            Report(ViewDiagnosticKind.Syntax, rest.Value.Start, rest.Value.Text.Length, "'@error' takes only a field name");
                        code.Line($"var {errorLocal} = __ctx.Environment.Error({Literal(field)});");
                        BeginError(code, errorLocal!);
                    }
                    else
                    {
                        code.Line($"string? {errorLocal} = null;");
                        BeginError(code, errorLocal!);
                    }
                    foreach (var error in errors)
                        Report(ViewDiagnosticKind.Syntax, error.Start, error.Length, error.Message);
                    break;
                }
                case "hasSection":
                case "sectionMissing":
                {
                    var errors = new List<BladeError>();
                    var negate = branch.Kind == "sectionMissing" ? "!" : string.Empty;
                    if (branch.Condition is { } args && BladeParser.TrySplitName(args, branch.Kind, errors, out var name, out var rest))
                    {
                        if (rest is not null)
                            Report(ViewDiagnosticKind.Syntax, rest.Value.Start, rest.Value.Text.Length, $"'@{branch.Kind}' takes only a section name");
                        code.Line($"if ({negate}__ctx.HasSection({Literal(name)}))");
                    }
                    else
                    {
                        code.Line("if (false)");
                    }
                    foreach (var error in errors)
                        Report(ViewDiagnosticKind.Syntax, error.Start, error.Length, error.Message);
                    break;
                }
                default:
                    code.Line("else");
                    break;
            }
            code.Line("{");
            code.Indent++;
            EmitNodes(code, branch.Body, extending);
            code.Indent--;
            code.Line("}");
        }
        if (scoped)
        {
            _errorScopes.RemoveAt(_errorScopes.Count - 1);
            code.Line($"__ctx.ErrorMessage = {errorLocal}_outer;");
            code.Line("}");
        }
    }

    private void BeginError(CodeBuilder code, string local)
    {
        code.Line($"var {local}_outer = __ctx.ErrorMessage;");
        code.Line($"__ctx.ErrorMessage = {local};");
        code.Line($"if ({local} is not null)");
        _errorScopes.Add(local);
    }

    /// <summary>
    /// A section inside @error is a lambda that may run after the block, when the layout yields it, possibly inside
    /// the layout's own @error: it sets the message of the @error it was written in while it runs. (Slots always set
    /// the caller's message: see EmitSlot.)
    /// </summary>
    private void BeginLambdaErrorScope(CodeBuilder code, int id)
    {
        if (_errorScopes.Count == 0)
            return;
        code.Line($"var __lambdaOuter{id} = __ctx.ErrorMessage;");
        code.Line($"__ctx.ErrorMessage = {_errorScopes[_errorScopes.Count - 1]};");
    }

    private void EndLambdaErrorScope(CodeBuilder code, int id)
    {
        if (_errorScopes.Count == 0)
            return;
        code.Line($"__ctx.ErrorMessage = __lambdaOuter{id};");
    }

    private Code Condition(Branch branch)
    {
        if (branch.Condition is not { } condition)
            return new Code("false", branch.Start);
        CheckExpression(condition, $"The condition of @{branch.Kind}");
        return condition;
    }

    private void EmitForeach(CodeBuilder code, ForeachNode node, bool extending)
    {
        var header = node.Header;
        var statement = SyntaxFactory.ParseStatement("foreach (" + header.Text + ") {}");
        if (statement is not CommonForEachStatementSyntax foreachSyntax || statement.ContainsDiagnostics
            || statement.FullSpan.Length != header.Text.Length + "foreach () {}".Length)
        {
            Report(ViewDiagnosticKind.Syntax, header.Start, Math.Max(header.Text.Length, 1),
                $"@{(node.IsForelse ? "forelse" : "foreach")} expects (item in collection), for example @foreach (var post in Model.Posts)");
            return;
        }
        const int prefix = 9; // "foreach (".Length
        CheckCode(statement, header.Start, prefix);
        var declaration = header.Slice(0, foreachSyntax.InKeyword.SpanStart - prefix).Trim();
        var source = header.Slice(foreachSyntax.Expression.SpanStart - prefix, foreachSyntax.Expression.Span.Length);
        var any = node.IsForelse ? $"__any{_counter++}" : null;
        if (any is not null)
            code.Line($"var {any} = false;");
        code.Mapped(declaration, "foreach (", " in loop.Begin(");
        code.Mapped(source, string.Empty, "))");
        code.Line("{");
        code.Indent++;
        if (any is not null)
            code.Line($"{any} = true;");
        EmitNodes(code, node.Body, extending);
        code.Indent--;
        code.Line("}");
        code.Line("loop.End();");
        if (any is null)
            return;
        code.Line($"if (!{any})");
        code.Line("{");
        code.Indent++;
        if (node.Empty is not null)
            EmitNodes(code, node.Empty, extending);
        code.Indent--;
        code.Line("}");
    }

    /// <summary>
    /// A section is a lambda passed to the context: it renders when a layout yields it, straight into the output,
    /// and captures the variables of the enclosing @if (the parser does not allow a section inside a loop).
    /// </summary>
    private void EmitSection(CodeBuilder code, SectionNode section)
    {
        code.Line($"__ctx.DefineSection({Literal(section.Name)}, __section =>");
        code.Line("{");
        code.Indent++;
        var lambdaId = _counter++;
        if (section.Inline is { } inline)
        {
            CheckExpression(inline, $"The content of @section('{section.Name}')");
            code.Mapped(inline, "__w.Write(", ");");
        }
        else
        {
            BeginLambdaErrorScope(code, lambdaId);
            EmitNodes(code, section.Body, extending: false);
            EndLambdaErrorScope(code, lambdaId);
        }
        code.Indent--;
        code.Line("});");
        if (section.Show && Inserts(code, section.Context, section.Start, "@section".Length, "@section ... @show"))
        {
            code.Line($"__ctx.RenderSection({Literal(section.Name)});");
            EndInsert(code, section.Context);
        }
    }

    /// <summary>
    /// For a directive that writes another template's markup (@yield, @show, @parent, @include, a slot): its content
    /// was checked in text, so it may not go between attributes or into an unquoted value (LN109). Inside a quoted
    /// attribute value it renders in the writer's attribute-value mode, in which @json is HTML-encoded and
    /// attribute-writing helpers throw. Returns false when the directive must not be emitted.
    /// </summary>
    private bool Inserts(CodeBuilder code, HtmlContext context, int start, int length, string what)
    {
        if (context is HtmlContext.Tag or HtmlContext.UnquotedAttribute)
        {
            Report(ViewDiagnosticKind.UnsafeContext, start, length,
                $"{what} writes HTML from another template or section, so it cannot be {context.Describe()}: that content is checked as text. Put it in text or inside a quoted attribute value");
            return false;
        }
        if (context.IsQuotedAttribute())
        {
            code.Line("__w.BeginAttributeValue();");
            code.Line("try");
            code.Line("{");
            code.Indent++;
        }
        return true;
    }

    /// <summary>Ends attribute-value mode in a finally, so an exception does not leave the writer in it.</summary>
    private static void EndInsert(CodeBuilder code, HtmlContext context)
    {
        if (!context.IsQuotedAttribute())
            return;
        code.Indent--;
        code.Line("}");
        code.Line("finally");
        code.Line("{");
        code.Line("    __w.EndAttributeValue();");
        code.Line("}");
    }

    private void EmitDirective(CodeBuilder code, DirectiveNode directive, bool extending)
    {
        var name = directive.Name;
        if (extending && name is not ("break" or "continue"))
        {
            OutsideSection(directive.Start, directive.End - directive.Start);
            return;
        }
        var args = directive.Arguments;
        if (args is null && name is not ("break" or "continue" or "parent" or "csrf" or "inertia" or "inertiaHead"))
            return; // The parser reported the missing arguments.
        switch (name)
        {
            case "break":
            case "continue":
                if (args is { } condition && !condition.IsBlank)
                {
                    CheckExpression(condition.Trim(), $"The condition of @{name}");
                    code.Mapped(condition.Trim(), "if (", $") {name};");
                }
                else
                    code.Line(name + ";");
                return;
            case "parent":
                if (Inserts(code, directive.Context, directive.Start, directive.End - directive.Start, "@parent"))
                {
                    code.Line("__ctx.RenderParentSection();");
                    EndInsert(code, directive.Context);
                }
                return;
            case "yield":
            {
                if (!SplitName(args!.Value, name, out var section, out var fallback))
                    return;
                if (!Inserts(code, directive.Context, directive.Start, directive.End - directive.Start, "@yield"))
                    return;
                if (fallback is { } value)
                {
                    CheckExpression(value, "The default of @yield");
                    code.Line($"if (!__ctx.RenderSection({Literal(section)}))");
                    code.Line("{");
                    code.Indent++;
                    code.Mapped(value, "__w.Write(", ");");
                    code.Indent--;
                    code.Line("}");
                }
                else
                {
                    code.Line($"__ctx.RenderSection({Literal(section)});");
                }
                EndInsert(code, directive.Context);
                return;
            }
            case "stack":
            {
                if (!SplitName(args!.Value, name, out var stack, out var rest))
                    return;
                if (directive.Context.IsInTag())
                {
                    // A stack's content is rendered when it is pushed, before the stack's place is known.
                    Report(ViewDiagnosticKind.UnsafeContext, directive.Start, directive.End - directive.Start,
                        $"@stack writes HTML pushed from other templates, so it cannot be {directive.Context.Describe()}. Put @stack in text");
                    return;
                }
                if (rest is not null)
                    Report(ViewDiagnosticKind.Syntax, rest.Value.Start, rest.Value.Text.Length, "'@stack' takes only a stack name");
                code.Line($"__ctx.RenderStack({Literal(stack)});");
                return;
            }
            case "include":
            {
                if (!SplitName(args!.Value, name, out var view, out var model))
                    return;
                if (ResolveView(view, args.Value, "@include") is { } target
                    && Inserts(code, directive.Context, directive.Start, directive.End - directive.Start, "@include"))
                {
                    EmitTemplateCall(code, target, model, args.Value, "@include");
                    EndInsert(code, directive.Context);
                }
                return;
            }
            case "class":
            case "style":
            {
                if (!WritesAttributes(directive, name))
                    return;
                var method = name == "class" ? "__w.WriteClassAttribute(" : "__w.WriteStyleAttribute(";
                // A single list is cast to the parameter type, so a wrong entry is reported as a conversion error
                // on that entry instead of a message about collection expressions.
                if (CheckArguments(args!.Value, name, out var list) && list.Arguments.Count == 1
                    && list.Arguments[0].Expression is CollectionExpressionSyntax)
                {
                    method += $"(global::System.ReadOnlySpan<{ViewsNs}.ClassEntry>)";
                }
                code.Mapped(args!.Value, method, ");");
                return;
            }
            case "checked":
            case "selected":
            case "disabled":
            case "readonly":
            case "required":
                if (!WritesAttributes(directive, name))
                    return;
                CheckExpression(args!.Value, $"The condition of @{name}");
                code.Mapped(args!.Value, $"__w.WriteBooleanAttribute({Utf8Literal(name)}, ", ");");
                return;
            case "csrf":
                if (WritesElement(directive, name))
                    code.Line("__ctx.WriteCsrfField();");
                return;
            case "method":
            {
                if (!WritesElement(directive, name) || !SplitName(args!.Value, name, out var method, out var rest))
                    return;
                var verb = method.ToUpperInvariant();
                if (rest is not null || verb is not ("PUT" or "PATCH" or "DELETE"))
                {
                    Report(ViewDiagnosticKind.Syntax, args!.Value.Start, args.Value.Text.Length,
                        "@method takes one of 'PUT', 'PATCH' or 'DELETE': an HTML form can only POST, and _method turns the POST into one of these");
                    return;
                }
                code.Line($"__w.WriteLiteral({Utf8Literal($"<input type=\"hidden\" name=\"_method\" value=\"{verb}\">")});");
                return;
            }
            case "vite":
            {
                // Without arguments the parser has already reported the error.
                if (!WritesElement(directive, name) || args is not { IsBlank: false })
                    return;
                var entries = ViteEntries(args.Value);
                if (entries is null)
                    return;
                code.Line($"__ctx.WriteVite({string.Join(", ", entries.Select(Literal))});");
                return;
            }
            case "inertia":
            {
                if (!WritesElement(directive, name))
                    return;
                var id = "app";
                if (args is { IsBlank: false } given)
                {
                    var text = given.Text.Trim();
                    var valid = text.Length >= 3 && (text[0] is '\'' or '"') && text[text.Length - 1] == text[0];
                    var inner = valid ? text.Substring(1, text.Length - 2) : string.Empty;
                    valid &= inner.Length > 0 && char.IsLetter(inner[0])
                        && inner.All(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or ':' or '.');
                    if (!valid)
                    {
                        Report(ViewDiagnosticKind.Syntax, given.Start, given.Text.Length,
                            "@inertia takes the root element's id as a quoted name, for example @inertia('app'): letters, digits, '-', '_', ':' and '.'");
                        return;
                    }
                    id = inner;
                }
                code.Line($"global::LaraNet.Core.Inertia.InertiaViewDirectives.WriteInertia(__ctx, {Literal(id)});");
                return;
            }
            case "inertiaHead":
                if (WritesElement(directive, name))
                    code.Line("global::LaraNet.Core.Inertia.InertiaViewDirectives.WriteInertiaHead(__ctx);");
                return;
            case "json":
                CheckArguments(args!.Value, name, out _);
                switch (directive.Context)
                {
                    case HtmlContext.Tag:
                    case HtmlContext.UnquotedAttribute:
                        Report(ViewDiagnosticKind.UnsafeContext, directive.Start, directive.End - directive.Start,
                            "@json must be inside a quoted attribute value (x-data=\"@json(...)\"), a script element or text: its quotes and spaces would end an unquoted value or add attributes");
                        return;
                    case HtmlContext.DoubleQuotedAttribute:
                    case HtmlContext.SingleQuotedAttribute:
                        // HTML-encoded, so the JSON's quotes cannot end the attribute.
                        code.Mapped(args!.Value, "__w.WriteJsonAttribute(", ");");
                        return;
                    default:
                        code.Mapped(args!.Value, "__w.WriteJson(", ");");
                        return;
                }
        }
    }

    /// <summary>
    /// @csrf, @method, @vite, @inertia and @inertiaHead write elements (a hidden input, script, link and div tags), so
    /// they are only valid in text.
    /// Inside a tag they would add markup to it; in a script or a comment the element would not be one.
    /// </summary>
    private bool WritesElement(DirectiveNode directive, string name)
    {
        if (directive.Context == HtmlContext.Text && directive.RawElement is null)
            return true;
        var where = directive.RawElement is { } element && directive.Context == HtmlContext.Text
            ? $"inside <{element}>, whose content is text, so no element would be created"
            : directive.Context.Describe();
        Report(ViewDiagnosticKind.UnsafeContext, directive.Start, directive.End - directive.Start,
            $"@{name} writes an element, so it must be in text (inside <form> or <head>), not {where}");
        return false;
    }

    /// <summary>The entry points of @vite('a.js', "b.css"): quoted names separated by commas.</summary>
    private List<string>? ViteEntries(Code args)
    {
        var entries = new List<string>();
        var text = args.Text;
        var i = 0;
        // Laravel's array form, @vite(['resources/css/app.css', 'resources/js/app.js']), lists the same entries.
        var trimmed = text.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[trimmed.Length - 1] == ']')
            text = trimmed.Substring(1, trimmed.Length - 2);
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length || text[i] is not ('\'' or '"'))
                break;
            var quote = text[i];
            var close = text.IndexOf(quote, i + 1);
            if (close < 0)
                break;
            entries.Add(text.Substring(i + 1, close - i - 1));
            i = close + 1;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                return entries.Count > 0 && entries.TrueForAll(static e => e.Length > 0) ? entries : Invalid();
            if (text[i] != ',')
                break;
            i++;
        }
        return Invalid();

        List<string>? Invalid()
        {
            Report(ViewDiagnosticKind.Syntax, args.Start, args.Text.Length,
                "@vite takes the entry points as quoted paths, for example @vite('resources/js/app.js') or @vite(['resources/css/app.css', 'resources/js/app.js'])");
            return null;
        }
    }

    /// <summary>
    /// @class, @style and the boolean-attribute directives write a whole attribute (<c>class="..."</c>,
    /// <c>checked</c>), so they are only valid between a tag's attributes. Anywhere else is LN109: in an attribute
    /// value the written quotes end the value and the data adds attributes; in text, a script or a comment the
    /// output is never what was meant.
    /// </summary>
    private bool WritesAttributes(DirectiveNode directive, string name)
    {
        if (directive.Context == HtmlContext.Tag)
            return true;
        Report(ViewDiagnosticKind.UnsafeContext, directive.Start, directive.End - directive.Start,
            $"@{name} writes an attribute, so it must be between a tag's attributes (<div @{name}(...)>), not {directive.Context.Describe()}");
        return false;
    }

    private bool SplitName(Code args, string directive, out string name, out Code? rest)
    {
        var errors = new List<BladeError>();
        var ok = BladeParser.TrySplitName(args, directive, errors, out name, out rest);
        foreach (var error in errors)
            Report(ViewDiagnosticKind.Syntax, error.Start, error.Length, error.Message);
        return ok;
    }

    // ---------------------------------------------------------------------------------------------- components

    private void EmitComponent(CodeBuilder code, ComponentNode node)
    {
        var tagStart = node.Start + 1;
        var tagLength = node.Name.Length + 2;
        if (!TryComponent(node.Name, out var target))
        {
            Report(ViewDiagnosticKind.UnknownComponent, tagStart, tagLength,
                $"Unknown component <x-{node.Name}>. Components are templates under Views/components/; this one would be components/{node.Name.Replace('.', '/')}{ViewNames.Extension}");
            return;
        }

        var props = new Dictionary<string, PropSignature>(StringComparer.Ordinal);
        foreach (var prop in target.Props)
            props[prop.Name] = prop;
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var ok = true;

        // Named slots first, so their props count as assigned.
        var slots = new List<(SlotNode Slot, string Prop)>();
        var defaultContent = new List<BladeNode>();
        foreach (var child in node.Children)
        {
            if (child is not SlotNode slot)
            {
                defaultContent.Add(child);
                continue;
            }
            var propName = ViewNames.PropName(slot.Name);
            if (!props.TryGetValue(propName, out var prop) || prop.Kind != PropKind.Slot)
            {
                Report(ViewDiagnosticKind.ComponentUsage, slot.NameStart, Math.Max(slot.Name.Length, 1),
                    $"<x-{node.Name}> has no slot named '{slot.Name}'. Declare it in the component: @props(Slot? {propName} = null)");
                ok = false;
                continue;
            }
            if (!assigned.Add(propName))
            {
                Report(ViewDiagnosticKind.ComponentUsage, slot.NameStart, slot.Name.Length, $"The slot '{slot.Name}' is filled twice");
                ok = false;
                continue;
            }
            slots.Add((slot, propName));
        }

        var propAttributes = new List<(ComponentAttribute Attribute, PropSignature Prop)>();
        var bagAttributes = new List<ComponentAttribute>();
        foreach (var attribute in node.Attributes)
        {
            var propName = ViewNames.PropName(attribute.Name);
            if (!props.TryGetValue(propName, out var prop))
            {
                bagAttributes.Add(attribute);
                continue;
            }
            if (!assigned.Add(propName))
            {
                Report(ViewDiagnosticKind.ComponentUsage, attribute.NameStart, attribute.Name.Length, $"The prop '{propName}' is passed twice");
                ok = false;
                continue;
            }
            var error = attribute.Kind switch
            {
                AttributeKind.Static when prop.Kind == PropKind.Slot =>
                    $"The prop '{propName}' is a slot: fill it with <x-slot:{attribute.Name}>...</x-slot>",
                AttributeKind.Static when prop.Kind != PropKind.String =>
                    $"The prop '{propName}' is not a string, so its value must be C#: write :{attribute.Name}=\"...\"",
                AttributeKind.Flag when prop.Kind != PropKind.Bool =>
                    $"The prop '{propName}' is not a bool, so it needs a value",
                _ => null,
            };
            if (error is not null)
            {
                Report(ViewDiagnosticKind.ComponentUsage, attribute.NameStart, attribute.Name.Length, error);
                ok = false;
                continue;
            }
            propAttributes.Add((attribute, prop));
        }

        foreach (var prop in target.Props)
        {
            if (!prop.HasDefault && !assigned.Contains(prop.Name))
            {
                Report(ViewDiagnosticKind.ComponentUsage, tagStart, tagLength,
                    $"<x-{node.Name}> requires the prop '{prop.Name}'" + (prop.Kind == PropKind.Slot ? $": add <x-slot:{prop.Name}>" : $": add {(prop.Kind == PropKind.String ? string.Empty : ":")}{KebabName(prop.Name)}=\"...\""));
                ok = false;
            }
        }
        if (!ok)
            return;

        var callerError = $"__callerError{_counter++}";
        code.Line($"var {callerError} = __ctx.ErrorMessage;");
        code.Line($"new global::{_template.Namespace}.{target.ClassName}");
        code.Line("{");
        code.Indent++;
        foreach (var (attribute, prop) in propAttributes)
        {
            var member = Identifier(prop.Name);
            switch (attribute.Kind)
            {
                case AttributeKind.Flag:
                    code.Line($"{member} = true,");
                    break;
                case AttributeKind.Bound:
                    CheckExpression(attribute.Value, $"The value of :{attribute.Name}");
                    code.Mapped(attribute.Value, $"{member} = ", ",");
                    break;
                default:
                    EmitText(code, attribute, $"{member} = ", ",");
                    break;
            }
        }
        if (bagAttributes.Count > 0)
        {
            code.Line($"Attributes = new {ViewsNs}.AttributeBag(");
            code.Line("[");
            code.Indent++;
            foreach (var attribute in bagAttributes)
                EmitBagEntry(code, attribute);
            code.Indent--;
            code.Line("]),");
        }
        var defaultEmpty = defaultContent.All(static n => n is TextNode t && string.IsNullOrWhiteSpace(t.Text));
        if (!defaultEmpty)
            EmitSlot(code, "Slot", defaultContent, [], isEmpty: false, callerError);
        foreach (var (slot, prop) in slots)
        {
            var empty = slot.Body.All(static n => n is TextNode t && string.IsNullOrWhiteSpace(t.Text));
            EmitSlot(code, Identifier(prop), slot.Body, slot.Attributes, empty, callerError);
        }
        code.Indent--;
        code.Line("}.Execute(__ctx);");
    }

    /// <param name="callerError">The local holding the caller's @error message at the component call: the slot is the
    /// caller's content, so it shows the caller's message wherever the component writes it (V1-N2).</param>
    private void EmitSlot(CodeBuilder code, string member, List<BladeNode> body, List<ComponentAttribute> attributes, bool isEmpty, string callerError)
    {
        code.Line($"{member} = new {ViewsNs}.Slot(() =>");
        code.Line("{");
        code.Indent++;
        var lambdaId = _counter++;
        code.Line($"var __lambdaOuter{lambdaId} = __ctx.ErrorMessage;");
        code.Line($"__ctx.ErrorMessage = {callerError};");
        EmitNodes(code, TrimSlot(body), extending: false);
        code.Line($"__ctx.ErrorMessage = __lambdaOuter{lambdaId};");
        code.Indent--;
        if (attributes.Count == 0)
        {
            code.Line($"}}, {(isEmpty ? "true" : "false")}, {ViewsNs}.AttributeBag.Empty),");
            return;
        }
        code.Line($"}}, {(isEmpty ? "true" : "false")}, new {ViewsNs}.AttributeBag(");
        code.Line("[");
        code.Indent++;
        foreach (var attribute in attributes)
            EmitBagEntry(code, attribute);
        code.Indent--;
        code.Line("])),");
    }

    /// <summary>
    /// Blade trims a slot's content. The literal whitespace at the start and end of the slot is removed at build
    /// time, so the slot still renders lazily; whitespace produced by an expression is kept.
    /// </summary>
    private static List<BladeNode> TrimSlot(List<BladeNode> body)
    {
        var merged = new List<BladeNode>(body.Count);
        foreach (var node in body)
        {
            if (node is TextNode text && merged.Count > 0 && merged[merged.Count - 1] is TextNode previous)
                merged[merged.Count - 1] = new TextNode(previous.Text + text.Text, previous.Start, text.End);
            else
                merged.Add(node);
        }
        if (merged.Count > 0 && merged[0] is TextNode first)
            merged[0] = new TextNode(first.Text.TrimStart(), first.Start, first.End);
        if (merged.Count > 0 && merged[merged.Count - 1] is TextNode last)
            merged[merged.Count - 1] = new TextNode(last.Text.TrimEnd(), last.Start, last.End);
        return merged;
    }

    private void EmitBagEntry(CodeBuilder code, ComponentAttribute attribute)
    {
        // The same rule AttributeBag applies at run time, checked here so a template never throws for it.
        if (attribute.Name.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '<' or '>' or '/' or '='))
            Report(ViewDiagnosticKind.Syntax, attribute.NameStart, attribute.Name.Length, $"'{attribute.Name}' is not a valid HTML attribute name");
        var name = Literal(attribute.Name);
        switch (attribute.Kind)
        {
            case AttributeKind.Flag:
                code.Line($"({name}, true),");
                break;
            case AttributeKind.Bound:
                CheckExpression(attribute.Value, $"The value of :{attribute.Name}");
                code.Mapped(attribute.Value, $"({name}, {ViewsNs}.AttributeValue.From(", ")),");
                break;
            default:
                EmitText(code, attribute, $"({name}, ", "),");
                break;
        }
    }

    /// <summary>A static attribute value: a string literal, or string.Concat of its text and {{ }} parts.</summary>
    private void EmitText(CodeBuilder code, ComponentAttribute attribute, string prefix, string suffix)
    {
        if (attribute.Parts.All(static p => p is string))
        {
            code.Line(prefix + Literal(string.Concat(attribute.Parts.Cast<string>())) + suffix);
            return;
        }
        code.Line(prefix + "string.Concat(");
        code.Line("[");
        code.Indent++;
        foreach (var part in attribute.Parts)
        {
            if (part is string text)
            {
                code.Line(Literal(text) + ",");
            }
            else
            {
                CheckExpression((Code)part, "{{ }}");
                code.Mapped((Code)part, $"{ViewsNs}.HtmlWriter.Format(", "),");
            }
        }
        code.Indent--;
        code.Line("])" + suffix);
    }

    private static string KebabName(string prop)
    {
        var builder = new StringBuilder();
        foreach (var c in prop)
        {
            if (char.IsUpper(c) && builder.Length > 0)
                builder.Append('-').Append(char.ToLowerInvariant(c));
            else
                builder.Append(c);
        }
        return builder.ToString();
    }

    // ---------------------------------------------------------------------------------------------- helpers

    private void Report(ViewDiagnosticKind kind, DirectiveNode node, string message)
        => Report(kind, node.Start, node.End - node.Start, message);

    private void Report(ViewDiagnosticKind kind, int start, int length, string message)
    {
        start = Math.Max(0, Math.Min(start, _text.Length));
        length = Math.Max(0, Math.Min(length, _text.Length - start));
        var span = new TextSpan(start, length);
        _diagnostics.Add(new TemplateDiagnostic(kind, _template.Path, start, length, _text.Lines.GetLinePositionSpan(span), message));
    }

    private static string Identifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    internal static string Literal(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\0': builder.Append("\\0"); break;
                default:
                    if (char.IsControl(c) || c is '\u2028' or '\u2029' or '\u0085')
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>A UTF-8 literal; in a Debug build a string literal encoded at run time (see <see cref="ViewOptions"/>).</summary>
    private string Utf8Literal(string value)
        => _template.HotReloadLiterals ? "global::System.Text.Encoding.UTF8.GetBytes(" + Literal(value) + ")" : Literal(value) + "u8";

    private static uint StableHash(string value)
    {
        var hash = 2166136261u;
        foreach (var c in value)
            hash = unchecked((hash ^ c) * 16777619u);
        return hash;
    }
}

/// <summary>Indented C# text with helpers for #line-mapped template code.</summary>
internal sealed class CodeBuilder
{
    private readonly StringBuilder _builder = new();
    private readonly string _path;
    private readonly SourceText _text;

    public CodeBuilder(string path, SourceText text, int indent)
    {
        _path = path;
        _text = text;
        Indent = indent;
    }

    public int Indent { get; set; }

    public void Line(string line)
    {
        if (line.Length > 0)
            _builder.Append(' ', Indent * 4);
        _builder.Append(line).Append('\n');
    }

    /// <summary>A preprocessor line, never indented.</summary>
    public void Raw(string line) => _builder.Append(line).Append('\n');

    /// <summary>
    /// Writes <paramref name="prefix"/>, the template code and <paramref name="suffix"/> on one line, mapped so a
    /// diagnostic or a sequence point in the code points at its place in the template. A multi-line expression keeps
    /// its line breaks, so its later lines keep their template columns.
    /// </summary>
    public void Mapped(Code code, string prefix, string suffix)
    {
        if (code.Text.Length == 0)
        {
            Line(prefix + suffix);
            return;
        }
        var start = Math.Min(code.Start, _text.Length);
        var span = _text.Lines.GetLinePositionSpan(new TextSpan(start, Math.Min(code.Text.Length, _text.Length - start)));
        var pad = Indent * 4;
        _builder.Append("#line (").Append(span.Start.Line + 1).Append(", ").Append(span.Start.Character + 1)
            .Append(") - (").Append(span.End.Line + 1).Append(", ").Append(span.End.Character + 1).Append(") ")
            // The offset is the 0-based column of the template code in the generated line: that is what the compiler
            // subtracts when it maps a position inside the code (checked by a test with an error mid-expression).
            .Append(pad + prefix.Length).Append(" \"").Append(_path).Append("\"\n");
        _builder.Append(' ', pad).Append(prefix).Append(code.Text).Append(suffix).Append('\n');
        _builder.Append("#line hidden\n");
    }

    public void Append(CodeBuilder other) => _builder.Append(other._builder);

    public override string ToString() => _builder.ToString();
}
