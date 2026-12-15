using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using LaraNet.Core.Views;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, "Verification 4": every output-producing directive and expression of the dialect, placed in every
/// HTML context the tracker distinguishes, rendered with hostile payloads and parsed with AngleSharp. Each cell has one
/// rule: <see cref="Rule.Encoded"/> (checked by the parse), <see cref="Rule.BuildError"/>, <see cref="Rule.Throws"/>
/// at render, or <see cref="Rule.Raw"/> (<c>{!! !!}</c>, the documented opt-in).
/// </summary>
/// <remarks>
/// <para>"Encoded" is checked as a property: the parsed page has the same structure (elements, their attribute
/// names, comments and text nodes, in order) with every hostile payload as with a harmless one, so a payload can only
/// change text and attribute values. Where the browser decodes the value (text, attribute values, RCDATA), the cell
/// also checks that the decoded value is the payload, or for <c>@json</c> that it parses back to the payload.</para>
/// <para>The directive list comes from the parser's table (<c>BladeDirectives.Supported</c>): every directive must be
/// in <see cref="Constructs"/> or in <see cref="WritesNoOutput"/>, so a new directive fails
/// <see cref="EveryDirectiveHasARule"/> until it has one.</para>
/// </remarks>
public sealed class BladeOutputContextMatrixM10Tests
{
    // ------------------------------------------------------------------------------------------ contexts

    /// <summary>Every context the tracker distinguishes, and the elements whose content it tracks as text.</summary>
    public enum Place
    {
        Text,
        DoubleQuoted,
        SingleQuoted,
        Unquoted,
        BetweenAttributes,
        Script,
        TemplateScript,
        Style,
        Textarea,
        Title,
        Comment,
        // Foreign content (V5-1). In SVG and MathML, title, style and script hold markup, not raw text, so the hole is
        // put in an attribute of an element inside them: a tracker that took them for raw text would get it wrong.
        // Integration points (SVG's title and foreignObject, MathML's mtext) return to HTML rules.
        SvgTitle,
        SvgStyle,
        SvgScript,
        MathStyle,
        SvgForeignObjectStyle,
        MathText,
    }

    /// <summary>The HTML place whose rules a foreign-content place follows.</summary>
    private static Place Effective(Place place) => place switch
    {
        Place.SvgTitle or Place.SvgStyle => Place.DoubleQuoted,
        Place.SvgScript => Place.Unquoted,
        Place.MathStyle => Place.SingleQuoted,
        Place.SvgForeignObjectStyle => Place.Style,
        Place.MathText => Place.Text,
        _ => place,
    };

    private static string Wrap(Place place, string hole) => place switch
    {
        Place.Text => "<div id=\"t\">" + hole + "</div>",
        Place.DoubleQuoted => "<div id=\"t\" data-x=\"" + hole + "\">k</div>",
        Place.SingleQuoted => "<div id=\"t\" data-x='" + hole + "'>k</div>",
        Place.Unquoted => "<div id=\"t\" data-x=" + hole + ">k</div>",
        Place.BetweenAttributes => "<div id=\"t\" " + hole + ">k</div>",
        Place.Script => "<script id=\"t\">" + hole + "</script>",
        Place.TemplateScript => "<script id=\"t\" type=\"text/x-template\">" + hole + "</script>",
        Place.Style => "<style id=\"t\">" + hole + "</style>",
        Place.Textarea => "<textarea id=\"t\">" + hole + "</textarea>",
        Place.Title => "<title id=\"t\">" + hole + "</title>",
        Place.Comment => "<p>a</p><!--" + hole + "--><p>b</p>",
        Place.SvgTitle => "<svg><title><a id=\"t\" data-x=\"" + hole + "\">k</a></title></svg>",
        Place.SvgStyle => "<svg><style><rect id=\"t\" data-x=\"" + hole + "\">k</rect></style></svg>",
        Place.SvgScript => "<svg><script><a id=\"t\" data-x=" + hole + ">k</a></script></svg>",
        Place.MathStyle => "<math><style><mi id=\"t\" data-x='" + hole + "'>k</mi></style></math>",
        Place.SvgForeignObjectStyle => "<svg><foreignObject><style id=\"t\">" + hole + "</style></foreignObject></svg>",
        _ => "<math><mtext id=\"t\">" + hole + "</mtext></math>",
    };

    private static readonly Place[] AttributeValues = [Place.DoubleQuoted, Place.SingleQuoted];
    private static readonly Place[] InTag = [Place.DoubleQuoted, Place.SingleQuoted, Place.Unquoted, Place.BetweenAttributes];

    // ------------------------------------------------------------------------------------------ payloads

    /// <summary>The harmless payload whose page structure every hostile payload must keep.</summary>
    private const string Safe = "safe";

    public static readonly string[] Payloads =
    [
        "x\" onmouseover=\"alert(1)",
        "x' onmouseover='alert(1)",
        "x onmouseover=alert(1) y",
        "\"><img src=x onerror=alert(1)>",
        "</script><script>alert(1)</script>",
        "--><img src=x onerror=alert(1)><!--",
        "</textarea></title></style><img src=x onerror=alert(1)>",
        "Tom & Jerry &amp; &lt;b&gt;",
        "<b title=\"q'q\" onclick='x'>n</b>",
    ];

    // ------------------------------------------------------------------------------------------ constructs

    public enum Rule { Encoded, BuildError, Throws, Raw }

    /// <summary>
    /// One output-producing directive or expression: the templates that put it at a hole, its rule in each place, and
    /// the directives of the parser's table it covers.
    /// </summary>
    public sealed record Construct(
        string Name,
        string[] Directives,
        Func<Func<string, string>, (string Name, string Text)[]> Templates,
        Func<Place, Rule> RuleFor,
        Action<IDocument, Place, string>? CheckValue = null)
    {
        public override string ToString() => Name;
    }

    private const string Page = "@model(string)\n";

    /// <summary>Markup with its own quotes and the payload in an attribute and in text, for the insertion constructs.</summary>
    private const string Inner = "<i class=\"in\" title='{{ Model }}'>{{ Model }} it's \"q\"</i>";

    private static Rule EncodedUnlessInTag(Place place, Rule inTag) => InTag.Contains(place) ? inTag : Rule.Encoded;

    /// <summary>Like <c>{{ }}</c>: encoded everywhere except an unquoted value or between attributes.</summary>
    private static Rule Echo(Place place) => place is Place.Unquoted or Place.BetweenAttributes ? Rule.BuildError : Rule.Encoded;

    /// <summary>
    /// Directives that write an element (@csrf, @method, @vite): only in text. Inside a script, a comment, or the
    /// raw text of style, textarea and title, no element would be created (phase 2 review P2-6).
    /// </summary>
    private static Rule OnlyInText(Place place)
        => InTag.Contains(place) || place is Place.Script or Place.Comment or Place.Style or Place.Textarea or Place.Title ? Rule.BuildError : Rule.Encoded;

    private static Rule OnlyBetweenAttributes(Place place) => place == Place.BetweenAttributes ? Rule.Encoded : Rule.BuildError;

    /// <summary>Insertions: encoded in a quoted attribute (attribute-value mode), LN109 or CS0619 unquoted or between attributes.</summary>
    private static Rule Insertion(Place place) => place is Place.Unquoted or Place.BetweenAttributes ? Rule.BuildError : Rule.Encoded;

    public static readonly Construct[] Constructs =
    [
        new("{{ }}", [],
            wrap => [("page", Page + wrap("{{ Model }}"))],
            place => place is Place.Unquoted or Place.BetweenAttributes ? Rule.BuildError : Rule.Encoded,
            CheckEcho),
        new("{!! !!}", [],
            wrap => [("page", Page + wrap("{!! Model !!}"))],
            _ => Rule.Raw),
        new("@json", ["json"],
            wrap => [("page", Page + wrap("@json(Model)"))],
            place => place is Place.Unquoted or Place.BetweenAttributes ? Rule.BuildError : Rule.Encoded,
            CheckJson),
        new("@class", ["class"],
            wrap => [("page", Page + wrap("@class([Model, (\"on\", Model.Length > 0)])"))],
            OnlyBetweenAttributes,
            (document, place, payload) => Assert.Equal(payload + " on", Target(document).GetAttribute("class"))),
        new("@style", ["style"],
            wrap => [("page", Page + wrap("@style([Model])"))],
            OnlyBetweenAttributes,
            (document, place, payload) => Assert.Equal(payload.TrimEnd().TrimEnd(';') + ";", Target(document).GetAttribute("style"))),
        .. new[] { "checked", "selected", "disabled", "readonly", "required" }.Select(static name => new Construct("@" + name, [name],
            wrap => [("page", Page + wrap("@" + name + "(Model.Length > 0)"))],
            OnlyBetweenAttributes,
            (document, place, payload) => Assert.True(Target(document).HasAttribute(name)))),
        new("@verbatim", ["verbatim", "endverbatim"],
            wrap => [("page", Page + wrap("@verbatim{{ Model }}@endverbatim"))],
            _ => Rule.Encoded),
        new("{{ Attributes }}", [],
            wrap => [("components.c", wrap("{{ Attributes }}")), ("page", Page + "<x-c data-a=\"{{ Model }}\" />")],
            place => place switch
            {
                Place.DoubleQuoted or Place.SingleQuoted => Rule.Throws,
                Place.Unquoted => Rule.BuildError,
                _ => Rule.Encoded,
            },
            (document, place, payload) =>
            {
                if (place == Place.BetweenAttributes)
                    Assert.Equal(payload, Target(document).GetAttribute("data-a"));
            }),
        new("component tag", [],
            wrap => [("components.w", "<span class=\"w\">{{ Slot }}</span>"), ("page", Page + wrap("<x-w>" + Inner + "</x-w>"))],
            place => InTag.Contains(place) ? Rule.BuildError : Rule.Encoded),
        new("{{ Slot }}", [],
            wrap => [("components.c", wrap("{{ Slot }}")), ("page", Page + "<x-c>" + Inner + "</x-c>")],
            Insertion),
        new("@yield", ["yield", "extends", "section", "endsection"],
            wrap => [("layouts.l", wrap("@yield('s')")), ("page", Page + "@extends('layouts.l')\n@section('s')" + Inner + "@endsection")],
            Insertion),
        new("@yield with a default", ["yield"],
            wrap => [("page", Page + wrap("@yield('none', Model)"))],
            Insertion,
            CheckEcho),
        new("@section(name, value)", ["section"],
            wrap => [("layouts.l", wrap("@yield('s')")), ("page", Page + "@extends('layouts.l')\n@section('s', Model)")],
            Insertion,
            CheckEcho),
        new("@show", ["show", "section"],
            wrap => [("page", Page + wrap("@section('s')" + Inner + "@show"))],
            Insertion),
        new("@parent", ["parent", "show"],
            wrap => [("layouts.l", Page + "@section('s')" + Inner + "@show"), ("page", Page + "@extends('layouts.l', Model)\n@section('s')" + wrap("@parent") + "@endsection")],
            Insertion),
        new("@include", ["include"],
            wrap => [("partials.p", Page + Inner), ("page", Page + wrap("@include('partials.p')"))],
            Insertion),
        new("@stack", ["stack", "push", "endpush"],
            wrap => [("page", Page + "@push('st')" + Inner + "@endpush\n" + wrap("@stack('st')"))],
            place => InTag.Contains(place) ? Rule.BuildError : Rule.Encoded),
        new("@stack through @include", ["stack"],
            wrap => [("partials.p", "@stack('st')"), ("page", Page + "@push('st')" + Inner + "@endpush\n" + wrap("@include('partials.p')"))],
            place => place switch
            {
                Place.DoubleQuoted or Place.SingleQuoted => Rule.Throws,
                Place.Unquoted or Place.BetweenAttributes => Rule.BuildError,
                _ => Rule.Encoded,
            }),
        new("@push at the hole", ["push", "endpush"],
            wrap => [("page", Page + wrap("@push('st')" + Inner + "@endpush") + "<section>@stack('st')</section>")],
            _ => Rule.Encoded),
        // Browser directives and helpers (phase 2). The test environment returns the payload as the CSRF token, old
        // input, validation error, session value and route, and has a signed-in user who passes every policy.
        new("@csrf", ["csrf"],
            wrap => [("page", Page + wrap("@csrf"))],
            OnlyInText,
            (document, place, payload) =>
            {
                if (place == Place.Text)
                    Assert.Equal(payload, document.QuerySelector("input[name=_token]")!.GetAttribute("value"));
            }),
        new("@method", ["method"],
            wrap => [("page", Page + wrap("@method('PUT')"))],
            OnlyInText),
        new("@vite", ["vite"],
            wrap => [("page", Page + wrap("@vite('resources/js/app.js')"))],
            OnlyInText),
        // @vite in a section that a layout yields at the hole (phase 2 review P2-2): its tags are trusted raw markup,
        // so inside a quoted attribute value it throws instead of ending the attribute.
        new("@vite through @yield", ["vite", "yield"],
            wrap => [("layouts.l", wrap("@yield('s')")), ("page", Page + "@extends('layouts.l')\n@section('s')@vite('resources/js/app.js')@endsection")],
            place => place switch
            {
                Place.Unquoted or Place.BetweenAttributes => Rule.BuildError,
                Place.DoubleQuoted or Place.SingleQuoted => Rule.Throws,
                _ => Rule.Encoded,
            }),
        // M11: the Inertia root view's page element and SSR head write elements, like @vite.
        new("@inertia", ["inertia"],
            wrap => [("page", Page + wrap("@inertia"))],
            OnlyInText),
        new("@inertiaHead", ["inertiaHead"],
            wrap => [("page", Page + wrap("@inertiaHead"))],
            OnlyInText),
        new("@inertia through @yield", ["inertia", "yield"],
            wrap => [("layouts.l", wrap("@yield('s')")), ("page", Page + "@extends('layouts.l')\n@section('s')@inertia@endsection")],
            place => place switch
            {
                Place.Unquoted or Place.BetweenAttributes => Rule.BuildError,
                Place.DoubleQuoted or Place.SingleQuoted => Rule.Throws,
                _ => Rule.Encoded,
            }),
        new("@error", ["error", "enderror"],
            wrap => [("page", Page + wrap("@error('f'){{ message }}@enderror"))],
            Echo, CheckEcho),
        new("@auth", ["auth", "endauth"],
            wrap => [("page", Page + wrap("@auth{{ Model }}@else{{ Model.Length }}@endauth"))],
            Echo, CheckEcho),
        new("@guest", ["guest", "endguest"],
            wrap => [("page", Page + wrap("@guest{{ Model.Length }}@else{{ Model }}@endguest"))],
            Echo, CheckEcho),
        new("@can", ["can", "endcan"],
            wrap => [("page", Page + wrap("@can(\"edit\", Model){{ Model }}@endcan"))],
            Echo, CheckEcho),
        new("@cannot", ["cannot", "endcannot"],
            wrap => [("page", Page + wrap("@cannot(\"edit\", Model){{ Model.Length }}@else{{ Model }}@endcannot"))],
            Echo, CheckEcho),
        new("old()", [],
            wrap => [("page", Page + wrap("{{ old(\"f\") }}"))],
            Echo, CheckEcho),
        new("session()", [],
            wrap => [("page", Page + wrap("{{ session(\"status\") }}"))],
            Echo, CheckEcho),
        new("route()", [],
            wrap => [("page", Page + wrap("{{ route(\"posts.show\", (\"post\", Model)) }}"))],
            Echo,
            (document, place, payload) => CheckEcho(document, place, "/posts/" + payload)),
        // M14: translation helpers, with the payload as a replacement in a framework line.
        new("@lang", ["lang"],
            wrap => [("page", Page + wrap("@lang('validation.required', (\"attribute\", Model))"))],
            Echo,
            (document, place, payload) => CheckEcho(document, place, "The " + payload + " field is required.")),
        new("@choice", ["choice"],
            wrap => [("page", Page + wrap("@choice('validation.required', 2, (\"attribute\", Model))"))],
            Echo,
            (document, place, payload) => CheckEcho(document, place, "The " + payload + " field is required.")),
        new("__()", [],
            wrap => [("page", Page + wrap("{{ __(\"validation.accepted\", (\"attribute\", Model)) }}"))],
            Echo,
            (document, place, payload) => CheckEcho(document, place, "The " + payload + " field must be accepted.")),
        // M14 review m7: __html keeps the line's own markup (a framework line has none) and encodes each replacement,
        // so in every context it is as safe as {{ }}; in a quoted attribute the whole text is encoded.
        new("__html()", [],
            wrap => [("page", Page + wrap("{{ __html(\"validation.accepted\", (\"attribute\", Model)) }}"))],
            Echo,
            (document, place, payload) => CheckEcho(document, place, "The " + payload + " field must be accepted.")),
        new("@prepend at the hole", ["prepend", "endprepend"],
            wrap => [("page", Page + wrap("@prepend('st')" + Inner + "@endprepend") + "<section>@stack('st')</section>")],
            _ => Rule.Encoded),
    ];

    /// <summary>
    /// Directives that write no output of their own: control flow and loops (their branches hold template text and
    /// other constructs, which are checked above), declarations, and block ends.
    /// </summary>
    public static readonly HashSet<string> WritesNoOutput = new(StringComparer.Ordinal)
    {
        "if", "elseif", "else", "endif", "unless", "endunless", "isset", "endisset", "hasSection", "sectionMissing",
        "foreach", "endforeach", "forelse", "empty", "endforelse", "for", "endfor", "while", "endwhile", "break",
        "continue", "stop", "props", "model", "use",
    };

    // ------------------------------------------------------------------------------------------ the properties

    public static TheoryData<string, Place> Cells()
    {
        var data = new TheoryData<string, Place>();
        foreach (var construct in Constructs)
            foreach (var place in Enum.GetValues<Place>())
                data.Add(construct.Name, place);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void EveryOutputIsEncodedRejectedOrDocumentedRaw(string name, Place place)
    {
        var construct = Constructs.Single(c => c.Name == name);
        var templates = construct.Templates(hole => Wrap(place, hole));
        var rule = construct.RuleFor(Effective(place));
        if (rule == Rule.BuildError)
        {
            AssertBuildError(Run(templates), ExpectedError(construct, Effective(place)), $"{name} in {place}");
            return;
        }
        var assembly = Compiled(templates);
        foreach (var payload in Payloads)
        {
            switch (rule)
            {
                case Rule.Throws:
                    var error = Assert.Throws<InvalidOperationException>(() => Render(assembly, payload));
                    Assert.Contains("attribute value", error.Message);
                    break;
                case Rule.Raw:
                    // The documented opt-in: the value is written as it is, wherever it is.
                    Assert.Contains(payload, Render(assembly, payload));
                    break;
                default:
                    var html = Render(assembly, payload);
                    var document = Parse(html);
                    Assert.True(Structure(Parse(Render(assembly, Safe))) == Structure(document),
                        $"{name} in {place}: the payload {payload} changed the page's structure:\n{html}");
                    construct.CheckValue?.Invoke(document, Effective(place), payload);
                    break;
            }
        }
    }

    /// <summary>
    /// The one diagnostic a rejected cell must give: CS0619 for a value between attributes that is not an
    /// <c>AttributeBag</c> (<c>WriteAttributes&lt;T&gt;</c> is obsolete-as-error), LN109 everywhere else.
    /// </summary>
    private static string ExpectedError(Construct construct, Place place)
        => place == Place.BetweenAttributes && construct.Name is "{{ }}" or "{{ Slot }}" or "@error" or "@auth" or "@guest" or "@can"
            or "@cannot" or "old()" or "session()" or "route()" or "__()" or "__html()"
            ? "CS0619"
            : "LN109";

    internal static void AssertBuildError(BladeGeneratorHarness.Result result, string id, string cell)
    {
        if (id == "LN109")
        {
            Assert.True(result.Diagnostics.Length > 0 && result.Diagnostics.All(static d => d.Id == "LN109"),
                $"{cell}: expected only LN109, got [{string.Join(", ", result.Diagnostics.Select(static d => d.Id))}]");
            Assert.True(result.CompileErrors.IsEmpty, $"{cell}: unexpected compile errors: {string.Join(", ", result.CompileErrors)}");
        }
        else
        {
            Assert.True(result.Diagnostics.IsEmpty, $"{cell}: unexpected diagnostics: {string.Join(", ", result.Diagnostics)}");
            Assert.True(result.CompileErrors.Length > 0 && result.CompileErrors.All(d => d.Id == id),
                $"{cell}: expected only {id}, got [{string.Join(", ", result.CompileErrors.Select(static d => d.Id))}]");
        }
    }

    [Fact]
    public void EveryDirectiveHasARule()
    {
        var table = typeof(LaraNet.Generators.Views.BladeViewGenerator).Assembly
            .GetType("LaraNet.Generators.Views.BladeDirectives", throwOnError: true)!
            .GetField("Supported", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null) as System.Collections.IDictionary;
        var directives = table!.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);
        var covered = Constructs.SelectMany(static c => c.Directives).ToHashSet(StringComparer.Ordinal);
        var missing = directives.Where(d => !covered.Contains(d) && !WritesNoOutput.Contains(d)).Order().ToArray();
        Assert.True(missing.Length == 0, "Directives with no rule in the output-context matrix: @" + string.Join(", @", missing));
        Assert.All(covered.Concat(WritesNoOutput), d => Assert.Contains(d, directives));
        Assert.All(WritesNoOutput, d => Assert.DoesNotContain(d, covered));
    }

    [Fact]
    public void EveryContextOfTheTrackerHasAPlace()
    {
        // Text covers the tracker's Text context and the elements it tracks as text (style, textarea, title, and a
        // script that holds markup); Script, Comment and the four tag contexts have their own places.
        var contexts = typeof(LaraNet.Generators.Views.BladeViewGenerator).Assembly
            .GetType("LaraNet.Generators.Views.HtmlContext", throwOnError: true)!.GetEnumNames();
        Assert.Equal(["Text", "Tag", "UnquotedAttribute", "DoubleQuotedAttribute", "SingleQuotedAttribute", "Script", "Comment"], contexts);
        Assert.Equal(17, Enum.GetValues<Place>().Length);
    }

    // ------------------------------------------------------------------------------------------ value checks

    private static IElement Target(IDocument document) => document.GetElementById("t")!;

    /// <summary>Where the browser decodes it, the value is the payload.</summary>
    private static void CheckEcho(IDocument document, Place place, string payload)
    {
        switch (place)
        {
            case Place.Text:
            case Place.Textarea:
            case Place.Title:
                Assert.Equal(payload, Target(document).TextContent);
                break;
            case Place.DoubleQuoted:
            case Place.SingleQuoted:
                Assert.Equal(payload, Target(document).GetAttribute("data-x"));
                break;
        }
    }

    /// <summary>Where it is read, the JSON parses back to the payload.</summary>
    private static void CheckJson(IDocument document, Place place, string payload)
    {
        var text = place switch
        {
            Place.DoubleQuoted or Place.SingleQuoted => Target(document).GetAttribute("data-x"),
            Place.Comment => null,
            _ => Target(document).TextContent,
        };
        if (text is not null)
            Assert.Equal(payload, JsonSerializer.Deserialize<string>(text));
    }

    // ------------------------------------------------------------------------------------------ helpers

    private static readonly ConcurrentDictionary<string, Assembly> Cache = new();
    private static readonly HtmlParser Parser = new();

    private static Assembly Compiled((string Name, string Text)[] templates)
        => Cache.GetOrAdd(string.Join("\u0001", templates.Select(static t => t.Name + "\u0002" + t.Text)), _ => Compile(templates));

    private static string Render(Assembly assembly, string model)
    {
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output, new HostileEnvironment(model)))
        {
            View(assembly, "Views_Page", model).Execute(context);
            context.Complete();
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    /// <summary>A request whose every value is the payload, with a signed-in user who passes every policy.</summary>
    private sealed class HostileEnvironment(string payload) : ViewEnvironment
    {
        public override string CsrfToken => payload;
        public override string? Old(string field, string? fallback) => payload;
        public override string? Error(string field) => payload;
        public override string? Session(string key) => payload;
        public override object? User => payload;
        public override bool Can<TResource>(string ability, TResource resource) => true;
        public override string Route(string name, (string Name, object? Value)[] values) => "/posts/" + values[0].Value;
        public override string ViteTags(string[] entries) => "<script type=\"module\" src=\"/build/assets/app.js\"></script>";
        public override string InertiaBody(string id) => "<script data-page=\"" + id + "\" type=\"application/json\">{}</script><div id=\"" + id + "\"></div>";
        public override string InertiaHead() => "<meta name=\"ssr\" content=\"1\">";
    }

    private static IDocument Parse(string html) => Parser.ParseDocument(html);

    /// <summary>The page's shape without its values: elements with their attribute names, comments and text nodes.</summary>
    private static string Structure(IDocument document)
    {
        var builder = new StringBuilder();
        Walk(document.DocumentElement, builder);
        return builder.ToString();

        static void Walk(INode node, StringBuilder builder)
        {
            switch (node)
            {
                case IElement element:
                    builder.Append('<').Append(element.LocalName);
                    foreach (var attribute in element.Attributes)
                        builder.Append(' ').Append(attribute.Name);
                    builder.Append('>');
                    foreach (var child in element.ChildNodes)
                        Walk(child, builder);
                    builder.Append("</>");
                    break;
                case IComment:
                    builder.Append("<!---->");
                    break;
                case IText:
                    builder.Append('#');
                    break;
            }
        }
    }
}
