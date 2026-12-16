using System;
using System.Collections.Generic;

namespace LaraNet.Generators.Views;

/// <summary>C# text taken from a template, with its offset so #line directives and diagnostics can point at it.</summary>
internal readonly struct Code
{
    public Code(string text, int start)
    {
        Text = text;
        Start = start;
    }

    public string Text { get; }

    public int Start { get; }

    public int End => Start + Text.Length;

    public bool IsBlank => string.IsNullOrWhiteSpace(Text);

    /// <summary>The same code without surrounding whitespace, keeping the offset exact.</summary>
    public Code Trim()
    {
        var text = Text;
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;
        var end = text.Length;
        while (end > start && char.IsWhiteSpace(text[end - 1]))
            end--;
        return new Code(text.Substring(start, end - start), Start + start);
    }

    public Code Slice(int start, int length) => new(Text.Substring(start, length), Start + start);
}

internal abstract class BladeNode
{
    protected BladeNode(int start, int end)
    {
        Start = start;
        End = end;
    }

    public int Start { get; }

    public int End { get; set; }
}

internal sealed class TextNode : BladeNode
{
    public TextNode(string text, int start, int end) : base(start, end) => Text = text;

    public string Text { get; }
}

internal sealed class EchoNode : BladeNode
{
    public EchoNode(Code expression, bool raw, int start, int end) : base(start, end)
    {
        Expression = expression;
        Raw = raw;
    }

    public Code Expression { get; }

    public bool Raw { get; }

    /// <summary>Where in the HTML the echo is written.</summary>
    public HtmlContext Context { get; init; }

    /// <summary>
    /// M14: <c>__</c> for <c>@lang(...)</c> and <c>trans_choice</c> for <c>@choice(...)</c>, whose arguments
    /// <see cref="Expression"/> holds; null for <c>{{ }}</c> and <c>{!! !!}</c>.
    /// </summary>
    public string? Helper { get; init; }
}

/// <summary>A directive without a body: @yield, @include, @class, @json, @model, ...</summary>
internal sealed class DirectiveNode : BladeNode
{
    public DirectiveNode(string name, Code? arguments, int start, int end) : base(start, end)
    {
        Name = name;
        Arguments = arguments;
    }

    public string Name { get; }

    public Code? Arguments { get; }

    /// <summary>Where in the HTML the directive is written (for @json).</summary>
    public HtmlContext Context { get; init; }

    /// <summary>The raw-text element (style, textarea, title, script) the directive is inside, if any.</summary>
    public string? RawElement { get; init; }
}

internal sealed class Branch
{
    public Branch(string kind, Code? condition, int start)
    {
        Kind = kind;
        Condition = condition;
        Start = start;
    }

    /// <summary>if, elseif, else, unless, isset, hasSection or sectionMissing.</summary>
    public string Kind { get; }

    public Code? Condition { get; }

    public int Start { get; }

    public List<BladeNode> Body { get; } = [];
}

internal sealed class ConditionalNode : BladeNode
{
    public ConditionalNode(int start) : base(start, start)
    {
    }

    public List<Branch> Branches { get; } = [];
}

internal sealed class ForeachNode : BladeNode
{
    public ForeachNode(Code header, bool isForelse, int start) : base(start, start)
    {
        Header = header;
        IsForelse = isForelse;
    }

    public Code Header { get; }

    public bool IsForelse { get; }

    public List<BladeNode> Body { get; } = [];

    public List<BladeNode>? Empty { get; set; }
}

/// <summary>@for and @while.</summary>
internal sealed class LoopNode : BladeNode
{
    public LoopNode(string kind, Code header, int start) : base(start, start)
    {
        Kind = kind;
        Header = header;
    }

    public string Kind { get; }

    public Code Header { get; }

    public List<BladeNode> Body { get; } = [];
}

internal sealed class SectionNode : BladeNode
{
    public SectionNode(string name, Code? inline, int start) : base(start, start)
    {
        Name = name;
        Inline = inline;
    }

    public string Name { get; }

    /// <summary>The expression of <c>@section('title', expression)</c>.</summary>
    public Code? Inline { get; }

    /// <summary>Closed with <c>@show</c>: defined and rendered in place.</summary>
    public bool Show { get; set; }

    /// <summary>Where in the HTML the section is (where @show renders it).</summary>
    public HtmlContext Context { get; init; }

    public List<BladeNode> Body { get; } = [];
}

internal sealed class PushNode : BladeNode
{
    public PushNode(string stack, bool prepend, int start) : base(start, start)
    {
        Stack = stack;
        Prepend = prepend;
    }

    public string Stack { get; }

    public bool Prepend { get; }

    public List<BladeNode> Body { get; } = [];
}

internal enum AttributeKind
{
    /// <summary>name="text", possibly with {{ }} inside.</summary>
    Static,
    /// <summary>:name="expression".</summary>
    Bound,
    /// <summary>name, without a value.</summary>
    Flag,
}

internal sealed class ComponentAttribute
{
    public ComponentAttribute(string name, int nameStart, AttributeKind kind, Code value, List<object> parts)
    {
        Name = name;
        NameStart = nameStart;
        Kind = kind;
        Value = value;
        Parts = parts;
    }

    /// <summary>The attribute name without the leading ':' of a bound attribute.</summary>
    public string Name { get; }

    public int NameStart { get; }

    public AttributeKind Kind { get; }

    /// <summary>The text between the quotes.</summary>
    public Code Value { get; }

    /// <summary>For a static value: strings and <see cref="Code"/> for each {{ }} inside it.</summary>
    public List<object> Parts { get; }
}

internal sealed class ComponentNode : BladeNode
{
    public ComponentNode(string name, List<ComponentAttribute> attributes, int start, int end) : base(start, end)
    {
        Name = name;
        Attributes = attributes;
    }

    /// <summary>The name after <c>x-</c>, for example <c>alert</c> or <c>forms.input</c>.</summary>
    public string Name { get; }

    public List<ComponentAttribute> Attributes { get; }

    /// <summary>The content, including <see cref="SlotNode"/>s.</summary>
    public List<BladeNode> Children { get; } = [];

    /// <summary>The end of the opening tag, for underlining it.</summary>
    public int TagEnd { get; set; }

    /// <summary>Where in the HTML the component's output goes.</summary>
    public HtmlContext Context { get; init; }
}

internal sealed class SlotNode : BladeNode
{
    public SlotNode(string name, int nameStart, List<ComponentAttribute> attributes, int start, int end) : base(start, end)
    {
        Name = name;
        NameStart = nameStart;
        Attributes = attributes;
    }

    public string Name { get; }

    public int NameStart { get; }

    public List<ComponentAttribute> Attributes { get; }

    public List<BladeNode> Body { get; } = [];
}

internal enum BladeErrorKind
{
    /// <summary>LN100: malformed syntax.</summary>
    Syntax,
    /// <summary>LN101: unknown or unsupported directive.</summary>
    UnknownDirective,
    /// <summary>LN106: a directive in the wrong place.</summary>
    Placement,
    /// <summary>LN109: output in an HTML context it cannot be made safe for.</summary>
    UnsafeContext,
}

internal readonly struct BladeError
{
    public BladeError(BladeErrorKind kind, string message, int start, int length)
    {
        Kind = kind;
        Message = message;
        Start = start;
        Length = Math.Max(length, 1);
    }

    public BladeErrorKind Kind { get; }

    public string Message { get; }

    public int Start { get; }

    public int Length { get; }
}

/// <summary>The directives of the dialect, the Blade directives it leaves out, and the CSS at-rules kept as text.</summary>
internal static class BladeDirectives
{
    internal enum Arguments
    {
        None,
        Optional,
        Required,
    }

    public static readonly Dictionary<string, Arguments> Supported = new(StringComparer.Ordinal)
    {
        // Control flow
        ["if"] = Arguments.Required,
        ["elseif"] = Arguments.Required,
        ["else"] = Arguments.None,
        ["endif"] = Arguments.None,
        ["unless"] = Arguments.Required,
        ["endunless"] = Arguments.None,
        ["isset"] = Arguments.Required,
        ["endisset"] = Arguments.None,
        ["hasSection"] = Arguments.Required,
        ["sectionMissing"] = Arguments.Required,
        ["foreach"] = Arguments.Required,
        ["endforeach"] = Arguments.None,
        ["forelse"] = Arguments.Required,
        ["empty"] = Arguments.None,
        ["endforelse"] = Arguments.None,
        ["for"] = Arguments.Required,
        ["endfor"] = Arguments.None,
        ["while"] = Arguments.Required,
        ["endwhile"] = Arguments.None,
        ["break"] = Arguments.Optional,
        ["continue"] = Arguments.Optional,
        // Layouts
        ["extends"] = Arguments.Required,
        ["section"] = Arguments.Required,
        ["endsection"] = Arguments.None,
        ["show"] = Arguments.None,
        ["stop"] = Arguments.None,
        ["yield"] = Arguments.Required,
        ["parent"] = Arguments.None,
        ["include"] = Arguments.Required,
        ["push"] = Arguments.Required,
        ["endpush"] = Arguments.None,
        ["prepend"] = Arguments.Required,
        ["endprepend"] = Arguments.None,
        ["stack"] = Arguments.Required,
        // Components and typing
        ["props"] = Arguments.Required,
        ["model"] = Arguments.Required,
        ["use"] = Arguments.Required,
        // Helpers
        ["class"] = Arguments.Required,
        ["style"] = Arguments.Required,
        ["checked"] = Arguments.Required,
        ["selected"] = Arguments.Required,
        ["disabled"] = Arguments.Required,
        ["readonly"] = Arguments.Required,
        ["required"] = Arguments.Required,
        ["json"] = Arguments.Required,
        ["verbatim"] = Arguments.None,
        ["endverbatim"] = Arguments.None,
        // Browser (M9): forms, validation errors, the session user and Vite
        ["csrf"] = Arguments.None,
        ["method"] = Arguments.Required,
        ["error"] = Arguments.Required,
        ["enderror"] = Arguments.None,
        ["auth"] = Arguments.None,
        ["endauth"] = Arguments.None,
        ["guest"] = Arguments.None,
        ["endguest"] = Arguments.None,
        ["can"] = Arguments.Required,
        ["endcan"] = Arguments.None,
        ["cannot"] = Arguments.Required,
        ["endcannot"] = Arguments.None,
        ["vite"] = Arguments.Required,
        // Localization (M14): echoes of __() and trans_choice()
        ["lang"] = Arguments.Required,
        ["choice"] = Arguments.Required,
        // Inertia (M11): the root view's page element and SSR head
        ["inertia"] = Arguments.Optional,
        ["inertiaHead"] = Arguments.None,
    };


    /// <summary>Blade directives the dialect does not support, with the reason the build error gives.</summary>
    public static readonly Dictionary<string, string> LeftOut = new(StringComparer.Ordinal)
    {
        ["canany"] = "use @can with || inside one condition, or @if",
        ["endcanany"] = "use @can with || inside one condition, or @if",
        ["php"] = "templates do not run statements; compute values in the view model",
        ["endphp"] = "templates do not run statements; compute values in the view model",
        ["switch"] = "use @if/@elseif or a C# switch expression inside {{ }}",
        ["case"] = "use @if/@elseif or a C# switch expression inside {{ }}",
        ["default"] = "use @if/@elseif or a C# switch expression inside {{ }}",
        ["endswitch"] = "use @if/@elseif or a C# switch expression inside {{ }}",
        ["includeIf"] = "views are checked at build time, so an include can never be missing; use @include",
        ["includeWhen"] = "use @if around @include",
        ["includeUnless"] = "use @unless around @include",
        ["includeFirst"] = "views are checked at build time; use @include",
        ["each"] = "use @foreach with @include",
        ["once"] = "not supported yet; push from a layout instead",
        ["pushOnce"] = "not supported yet; push from a layout instead",
        ["prependOnce"] = "not supported yet; push from a layout instead",
        ["pushIf"] = "use @if around @push",
        ["hasstack"] = "not supported yet",
        ["overwrite"] = "close the section with @endsection",
        ["append"] = "close the section with @endsection and use @parent",
        ["endempty"] = "use @if; @empty only separates the empty branch of @forelse",
        ["env"] = "pass environment-dependent values in the view model",
        ["production"] = "pass environment-dependent values in the view model",
        ["session"] = "sessions arrive with browser support (M9)",
        ["inject"] = "pass services' results in the view model",
        ["aware"] = "pass values to nested components as props",
        ["fragment"] = "not supported",
        ["endlang"] = "the @lang ... @endlang block is not supported; use @lang('key') or {{ __(\"key\") }}",
        ["dd"] = "not supported",
        ["dump"] = "not supported",
        ["livewire"] = "not supported",
    };

    /// <summary>CSS at-rules: <c>@media</c> in a style element stays text instead of failing as an unknown directive.</summary>
    public static readonly HashSet<string> CssAtRules = new(StringComparer.Ordinal)
    {
        "media", "import", "keyframes", "supports", "charset", "layer", "container", "page", "namespace",
        "property", "scope", "document", "viewport", "tailwind", "apply", "theme", "utility", "variant", "source",
        "plugin", "config", "reference", "custom",
    };

    /// <summary>Directives that close or continue a block. Seen out of place they end the enclosing block.</summary>
    public static readonly HashSet<string> Closers = new(StringComparer.Ordinal)
    {
        "elseif", "else", "endif", "endunless", "endisset", "endforeach", "empty", "endforelse", "endfor",
        "endwhile", "endsection", "show", "stop", "endpush", "endprepend", "enderror", "endauth", "endguest", "endcan",
        "endcannot",
    };
}
