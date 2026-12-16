using System.Net;
using System.Reflection;
using System.Text;
using AngleSharp.Html.Parser;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 2: the browser directives and helpers (@csrf, @method, @error, old(), session(), route(), user(),
/// @auth, @guest, @can, @cannot, @vite). The first group renders with a fake <see cref="ViewEnvironment"/>; the
/// second renders through <see cref="WebViews.View"/> on M9's web group over Kestrel.
/// </summary>
public sealed class BladeWebDirectivesM10Tests
{
    private static readonly HtmlParser Parser = new();

    private sealed class FakeEnvironment : ViewEnvironment
    {
        public string Token { get; init; } = "token";
        public Dictionary<string, string> OldInput { get; init; } = [];
        public Dictionary<string, string> Errors { get; init; } = [];
        public Dictionary<string, string> Values { get; init; } = [];
        public object? SignedIn { get; init; }
        public Func<string, object?, bool> Policy { get; init; } = static (_, _) => false;
        public List<string[]> ViteCalls { get; } = [];

        public override string CsrfToken => Token;
        public override string? Old(string field, string? fallback) => OldInput.TryGetValue(field, out var value) ? value : fallback;
        public override string? Error(string field) => Errors.GetValueOrDefault(field);
        public override string? Session(string key) => Values.GetValueOrDefault(key);
        public override object? User => SignedIn;
        public override bool Can<TResource>(string ability, TResource resource) => Policy(ability, resource);
        public override string Route(string name, (string Name, object? Value)[] values)
            => "/" + name + string.Concat(values.Select(static v => "/" + v.Name + "=" + v.Value));
        public override string ViteTags(string[] entries)
        {
            ViteCalls.Add(entries);
            return "<script type=\"module\" src=\"/build/app.js\"></script>";
        }
    }

    private static string Render(ViewEnvironment environment, object? model, params (string Name, string Text)[] templates)
    {
        var assembly = Compile(templates);
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output, environment))
        {
            View(assembly, "Views_Page", model).Execute(context);
            context.Complete();
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    // ------------------------------------------------------------------------------------------ @csrf and @method

    [Fact]
    public void Csrf_WritesTheTokenEncodedInAHiddenField()
    {
        var html = Render(new FakeEnvironment { Token = "a\"b<c" }, null, ("page", "<form method=\"post\">@csrf</form>"));
        Assert.Equal("<form method=\"post\"><input type=\"hidden\" name=\"_token\" value=\"a&quot;b&lt;c\"></form>", html);
        Assert.Equal("a\"b<c", Parser.ParseDocument(html).QuerySelector("input[name=_token]")!.GetAttribute("value"));
    }

    [Theory]
    [InlineData("@method('PUT')", "PUT")]
    [InlineData("@method(\"patch\")", "PATCH")]
    [InlineData("@method('Delete')", "DELETE")]
    public void Method_WritesTheSpoofedVerb(string directive, string verb)
        => Assert.Equal($"<form><input type=\"hidden\" name=\"_method\" value=\"{verb}\"></form>",
            Render(new FakeEnvironment(), null, ("page", $"<form>{directive}</form>")));

    [Theory]
    [InlineData("@method('GET')")]
    [InlineData("@method('POST')")]
    [InlineData("@method('PUT', 'x')")]
    [InlineData("@method(Model)")]
    public void Method_OnlyTakesAVerbAFormCannotSend(string directive)
    {
        var error = Assert.Single(Run(("page", $"<form>{directive}</form>")).Diagnostics);
        Assert.Equal("LN100", error.Id);
    }

    [Theory]
    [InlineData("<input @csrf>")]
    [InlineData("<a href=\"@csrf\">x</a>")]
    [InlineData("<script>@csrf</script>")]
    [InlineData("<form>@method('PUT')<input value=@method('PUT')></form>")]
    [InlineData("<head @vite('resources/js/app.js')></head>")]
    [InlineData("<!-- @vite('resources/js/app.js') -->")]
    // P2-6: raw-text and escapable raw-text elements hold text, not elements.
    [InlineData("<textarea>@csrf</textarea>")]
    [InlineData("<title>@vite('resources/js/app.js')</title>")]
    [InlineData("<style>@method('PUT')</style>")]
    [InlineData("<TEXTAREA name=\"a\">x @method('PUT')</TEXTAREA>")]
    public void ElementWritingDirectives_OnlyGoInText(string template)
    {
        var error = Assert.Single(Run(("page", template)).Diagnostics);
        Assert.Equal("LN109", error.Id);
    }

    [Fact]
    public void ElementWritingDirectives_InsideSvgTitle_AreText()
        // Inside <svg>, <title> holds markup, and after </textarea> the parser is back in text.
        => Assert.Empty(Run(("page", "<textarea></textarea><form>@csrf</form><svg><title>x</title></svg>@vite('resources/js/app.js')")).Diagnostics);

    // ------------------------------------------------------------------------------------------ @error, old(), session()

    [Fact]
    public void Error_ShowsTheFirstMessageAsMessage_AndOldInputWinsOverTheValue()
    {
        var environment = new FakeEnvironment
        {
            Errors = { ["title"] = "The <title> is required." },
            OldInput = { ["title"] = "Kept \"title\"" },
        };
        const string Template = """
            @model(string)
            <input name="title" value="{{ old("title", Model) }}"><input name="body" value="{{ old("body", Model) }}">
            @error('title')<p class="error">{{ message }}</p>@else<p class="ok">title</p>@enderror
            @error("body")<p class="error">{{ message }}</p>@else<p class="ok">body</p>@enderror
            """;
        var document = Parser.ParseDocument(Render(environment, "stored", ("page", Template)));
        Assert.Equal(["Kept \"title\"", "stored"], document.QuerySelectorAll("input").Select(static i => i.GetAttribute("value")));
        Assert.Equal("The <title> is required.", Assert.Single(document.QuerySelectorAll("p.error")).TextContent);
        Assert.Equal("body", Assert.Single(document.QuerySelectorAll("p.ok")).TextContent);
    }

    [Fact]
    public void Error_TakesAStringExpression_ForAComponentProp()
    {
        var environment = new FakeEnvironment { Errors = { ["email"] = "Bad email." } };
        var html = Render(environment, null,
            ("page", "<x-field name=\"email\" /><x-field name=\"name\" />"),
            ("components.field", "@props(string name)\n<input name=\"{{ name }}\">@error(name)<em>{{ name }}: {{ message }}</em>@enderror"));
        Assert.Equal("<input name=\"email\"><em>email: Bad email.</em><input name=\"name\">", html);
    }

    [Theory]
    [InlineData("@error()")]
    [InlineData("@error('title', 'x')")]
    [InlineData("@error('')")]
    public void Error_NeedsOneFieldName(string directive)
    {
        var result = Run(("page", $"<p>{directive}{{{{ message }}}}@enderror</p>"));
        Assert.Contains(result.Diagnostics, static d => d.Id == "LN100");
    }

    [Fact]
    public void Message_IsEmptyOutsideAnErrorBlock()
        => Assert.Equal("[x]",
            Render(new FakeEnvironment { Errors = { ["a"] = "A" } }, null, ("page", "[{{ message }}@error('b')y@enderror@error('a')x@enderror{{ message }}]")));

    [Fact]
    public void Error_Nests_AndEachBlockSeesItsOwnMessage()
        => Assert.Equal("<p>A<b>B</b>A</p>",
            Render(new FakeEnvironment { Errors = { ["a"] = "A", ["b"] = "B" } }, null,
                ("page", "@error('a')<p>{{ message }}@error('b')<b>{{ message }}</b>@enderror{{ message }}</p>@enderror")));

    [Fact]
    public void Error_ASlotOrSectionInsideTheBlock_SeesTheBlocksMessage()
    {
        var environment = new FakeEnvironment { Errors = { ["a"] = "A", ["c"] = "C" } };
        // The component renders its slot inside its own @error: the slot still shows the caller's message.
        Assert.Equal("<i>C:A</i>", Render(environment, null,
            ("page", "@error('a')<x-c>{{ message }}</x-c>@enderror"),
            ("components.c", "@error('c')<i>{{ message }}:{{ Slot }}</i>@enderror")));
        Assert.Equal("<b>A</b>", Render(environment, null,
            ("layouts.l", "@error('c')<b>@yield('s')</b>@enderror"),
            ("page", "@extends('layouts.l')\n@error('a')@section('s'){{ message }}@endsection@enderror")));
    }

    [Theory]
    // P2-7: Blade's single quotes are a C# character literal; the error says to use double quotes.
    [InlineData("<input value=\"{{ old('email') }}\">", 22)]
    [InlineData("<input value=\"{{ old('e') }}\">", 22)]
    [InlineData("@if (session('status') is { } s){{ s }}@endif", 14)]
    [InlineData("<a href=\"{{ route('home') }}\">x</a>", 19)]
    public void HelperArguments_InSingleQuotes_AreABuildErrorThatSaysToUseDoubleQuotes(string template, int column)
    {
        var error = Assert.Single(Run(("page", template)).Diagnostics);
        Assert.Equal("LN100", error.Id);
        Assert.Contains("C# strings take double quotes, as in old(\"email\")", error.GetMessage());
        Assert.Equal(column, error.Location.GetLineSpan().StartLinePosition.Character + 1);
    }

    [Fact]
    public void Error_AComponentDoesNotSeeTheCallersMessage_ButItsSlotDoes()
    {
        // V1-N2: as in Blade, the message belongs to the template that wrote the @error.
        var environment = new FakeEnvironment { Errors = { ["a"] = "A", ["c"] = "C" } };
        Assert.Equal("<span>[]</span>", Render(environment, null,
            ("page", "@error('a')<x-c />@enderror"),
            ("components.c", "<span>[{{ message }}]</span>")));
        Assert.Equal("<i>[A]</i><b>[A]C</b>A", Render(environment, null,
            ("page", "@error('a')<x-d>[{{ message }}]</x-d>{{ message }}@enderror"),
            ("components.d", "<i>{{ Slot }}</i>@error('c')<b>{{ Slot }}{{ message }}</b>@enderror")));
        Assert.Equal("<b>[]C</b>", Render(environment, null,
            ("page", "<x-d>[{{ message }}]</x-d>"),
            ("components.d", "@error('c')<b>{{ Slot }}{{ message }}</b>@enderror")));
    }

    [Fact]
    public void Session_ReadsAFlashValue()
        => Assert.Equal("<p>Saved &amp; done</p>",
            Render(new FakeEnvironment { Values = { ["status"] = "Saved & done" } }, null,
                ("page", "@if (session(\"status\") is { } status)<p>{{ status }}</p>@endif@if (session(\"other\") is { } other)<p>{{ other }}</p>@endif")));

    // ------------------------------------------------------------------------------------------ route(), user(), @auth, @can

    [Fact]
    public void Route_PassesTheNameAndValues_AndTheResultIsEncoded()
        => Assert.Equal("<a href=\"/posts.edit/post=a&amp;b/page=2\">x</a>",
            Render(new FakeEnvironment(), "a&b", ("page", "@model(string)\n<a href=\"{{ route(\"posts.edit\", (\"post\", Model), (\"page\", 2)) }}\">x</a>")));

    [Fact]
    public void AuthAndGuest_FollowTheSignedInUser()
    {
        const string Template = "@auth<b>{{ user<string>() }}</b>@else<i>guest</i>@endauth@guest<u>sign in</u>@endguest";
        Assert.Equal("<i>guest</i><u>sign in</u>", Render(new FakeEnvironment(), null, ("page", Template)));
        Assert.Equal("<b>Ada &lt;3</b>", Render(new FakeEnvironment { SignedIn = "Ada <3" }, null, ("page", Template)));
    }

    [Fact]
    public void User_IsNullForAnotherType()
        => Assert.Equal("none", Render(new FakeEnvironment { SignedIn = 42 }, null, ("page", "{{ user<string>() ?? \"none\" }}")));

    [Fact]
    public void CanAndCannot_RunThePolicyWithTheAbilityAndResource()
    {
        var seen = new List<(string, object?)>();
        var environment = new FakeEnvironment { Policy = (ability, resource) => { seen.Add((ability, resource)); return ability == "edit"; } };
        var html = Render(environment, "post-1", ("page", """
            @model(string)
            @can("edit", Model)<a>edit</a>@endcan@can("delete", Model)<a>delete</a>@else<s>no delete</s>@endcan@cannot("delete", Model)<i>cannot delete</i>@endcannot
            """));
        Assert.Equal("<a>edit</a><s>no delete</s><i>cannot delete</i>", html);
        Assert.Equal([("edit", (object?)"post-1"), ("delete", "post-1"), ("delete", "post-1")], seen);
    }

    [Theory]
    [InlineData("@can()x@endcan")]
    [InlineData("@can(\"edit\" Model)x@endcan")]
    [InlineData("@cannot(\"edit\", //x\n)x@endcannot")]
    public void Can_NeedsCSharpArguments(string template)
        => Assert.Contains(Run(("page", "@model(string)\n" + template)).Diagnostics, static d => d.Id == "LN100");

    [Theory]
    [InlineData("old")]
    [InlineData("route")]
    [InlineData("session")]
    [InlineData("user")]
    [InlineData("message")]
    public void HelperNames_CanBeTemplateLocals_WhichShadowTheHelper(string name)
        // P2-1: the helpers are members of Template, so a local of the same name hides them (as in any C# method).
        => Assert.Equal("<i>a</i><i>b</i>", Render(new FakeEnvironment(), new[] { "a", "b" },
            ("page", $"@model(string[])\n@foreach (var {name} in Model)<i>{{{{ {name} }}}}</i>@endforeach")));

    [Fact]
    public void HelperNames_CanBeLocalsOfAnErrorBlockOrASection()
        => Assert.Equal("<b>x</b><b>y</b>", Render(new FakeEnvironment { Errors = { ["a"] = "A" } }, new[] { "x", "y" },
            ("layouts.l", "@yield('s')"),
            ("page", "@model(string[])\n@extends('layouts.l')\n@section('s')@error('a')@foreach (var old in Model)<b>{{ old }}</b>@endforeach@enderror@endsection")));

    [Fact]
    public void ACSharpErrorNearAHelper_IsReportedAtTheTemplate()
    {
        // A member that does not exist is LN104 at the template; a type error stays a C# error, mapped by #line.
        var missing = Assert.Single(Run(("page", "<p>\n@foreach (var user in new[] { 1 }){{ user.Nope }}@endforeach</p>")).Diagnostics);
        Assert.Equal(("LN104", Root + "page.blade.html", 2), (missing.Id, missing.Location.GetLineSpan().Path, missing.Location.GetLineSpan().StartLinePosition.Line + 1));
        var result = Run(("page", "<p>\n@foreach (var old in new[] { 1 })@if (old)x@endif@endforeach</p>"));
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0029", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal((Root + "page.blade.html", 2), (span.Path, span.StartLinePosition.Line + 1));
    }

    // ------------------------------------------------------------------------------------------ route names (LN110)

    private const string NamedRoutes = """
        using LaraNet.Core.Web;
        namespace LaraNet.Generated
        {
            public static class AppRoutes
            {
                public static void Define(LaraNet.Core.Routing.IRouter router)
                {
                    router.Get("/", static (_, _) => default).Name("home");
                    router.Web().Group(web =>
                    {
                        web.Get("/posts", static (_, _) => default).Name("posts.index");
                        web.Get("/posts/{post}/edit", static (_, _) => default).Name("posts.edit");
                    });
                }
            }
        }
        """;

    [Fact]
    public void RouteNames_AreCheckedAgainstTheNamedRoutes()
    {
        Assert.Empty(RunWithoutTestTypes(NamedRoutes, ("page", "<a href=\"{{ route(\"home\") }}\">{{ route(\"posts.edit\", (\"post\", 1)) }}</a>")).Diagnostics);

        var result = RunWithoutTestTypes(NamedRoutes, ("page", "<nav>\n  <a href=\"{{ route(\"posts.indx\") }}\">Posts</a>\n</nav>"));
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("LN110", error.Id);
        var span = error.Location.GetLineSpan();
        Assert.Equal((Root + "page.blade.html", 2, 21), (span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
        Assert.Contains("No route is named 'posts.indx'", error.GetMessage());
        Assert.Contains("home, posts.edit, posts.index", error.GetMessage());
        Assert.Empty(result.CompileErrors);
    }

    [Theory]
    // No named routes in the project (they are defined in another one): nothing to check against.
    [InlineData("")]
    // A name that is not a constant: the set of names is unknown.
    [InlineData("using LaraNet.Core.Web; namespace LaraNet.Generated { public static class R { public static void D(LaraNet.Core.Routing.IRouter r, string n) { r.Get(\"/\", static (_, _) => default).Name(\"home\"); r.Get(\"/x\", static (_, _) => default).Name(n); } } }")]
    public void RouteNames_AreNotCheckedWhenTheNamesAreNotAllKnown(string routes)
        => Assert.Empty(RunWithoutTestTypes(DefaultModels + routes, ("page", "<a href=\"{{ route(\"anything\") }}\">x</a>")).Diagnostics);

    [Theory]
    // P2-3: the static form, named arguments and ?. name routes too.
    [InlineData("RouteNaming.Name(r.Get(\"/\", static (_, _) => default), \"home\");")]
    [InlineData("r.Get(\"/\", static (_, _) => default).Name(name: \"home\");")]
    [InlineData("RouteNaming.Name(name: \"home\", router: r.Get(\"/\", static (_, _) => default));")]
    [InlineData("var x = r.Get(\"/\", static (_, _) => default); x?.Name(\"home\");")]
    public void RouteNames_AreFoundWhateverTheCallSyntax(string naming)
    {
        var routes = $"using LaraNet.Core.Web; namespace LaraNet.Generated {{ public static class R {{ public static void D(LaraNet.Core.Routing.IRouter r) {{ {naming} }} }} }}";
        Assert.Empty(RunWithoutTestTypes(routes, ("page", "<a href=\"{{ route(\"home\") }}\">x</a>")).Diagnostics);
        Assert.Equal("LN110", Assert.Single(RunWithoutTestTypes(routes, ("page", "<a href=\"{{ route(\"hom\") }}\">x</a>")).Diagnostics).Id);
    }

    [Theory]
    // Name used as a method group: the names it gives are unknown.
    [InlineData("System.Func<LaraNet.Core.Routing.IRouter, string, LaraNet.Core.Routing.IRouter> f = RouteNaming.Name; f(r.Get(\"/x\", static (_, _) => default), \"x\");")]
    // A name built at run time.
    [InlineData("r.Get(\"/x\", static (_, _) => default).Name(\"x\" + r.GetHashCode());")]
    public void RouteNames_AreNotCheckedWhenANameIsNotAConstantCall(string naming)
    {
        var routes = $"using LaraNet.Core.Web; namespace LaraNet.Generated {{ public static class R {{ public static void D(LaraNet.Core.Routing.IRouter r) {{ r.Get(\"/\", static (_, _) => default).Name(\"home\"); {naming} }} }} }}";
        var result = RunWithoutTestTypes(routes, ("page", "<a href=\"{{ route(\"anything\") }}\">x</a>"));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void RouteNames_AreNotCheckedWhenAReferencedAssemblyMayMapRoutes()
    {
        // P2-3: routes named in another project of the solution are not in this compilation.
        var library = CSharpCompilation.Create("Modules",
            [CSharpSyntaxTree.ParseText("namespace Modules { public static class Blog { public static void Map(LaraNet.Core.Routing.IRouter r) { } } }")],
            Compilation().References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(library.Emit(image).Success);
        var compilation = Compilation(NamedRoutes, withTestTypes: false).AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        var result = Run(compilation, ("page", "<a href=\"{{ route(\"blog.index\") }}\">x</a>"));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
        // A referenced assembly with no routing surface changes nothing.
        var plain = CSharpCompilation.Create("Plain", [CSharpSyntaxTree.ParseText("namespace Plain { public static class P { public static int X(LaraNet.Core.Views.Template t) => 0; } }")],
            Compilation().References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var plainImage = new MemoryStream();
        Assert.True(plain.Emit(plainImage).Success);
        compilation = Compilation(NamedRoutes, withTestTypes: false).AddReferences(MetadataReference.CreateFromImage(plainImage.ToArray()));
        Assert.Equal("LN110", Assert.Single(Run(compilation, ("page", "<a href=\"{{ route(\"blog.index\") }}\">x</a>")).Diagnostics).Id);
    }

    [Fact]
    public void RouteNames_OnlyLiteralNamesAreChecked()
        => Assert.Empty(RunWithoutTestTypes(NamedRoutes, ("page", "@model(string)\n<a href=\"{{ route(Model) }}\">x</a>")).Diagnostics);

    [Theory]
    [InlineData("old")]
    [InlineData("route")]
    [InlineData("session")]
    [InlineData("user")]
    [InlineData("message")]
    public void HelperNames_CannotBeProps(string name)
    {
        var error = Assert.Single(Run(("page", "<x-c />"), ("components.c", $"@props(string? {name} = null)\n<p>x</p>")).Diagnostics);
        Assert.Equal("LN100", error.Id);
        Assert.Contains($"'{name}' is reserved", error.GetMessage());
    }

    // ------------------------------------------------------------------------------------------ @vite

    [Theory]
    [InlineData("@vite('resources/js/app.js')", new[] { "resources/js/app.js" })]
    [InlineData("@vite('resources/css/app.css', \"resources/js/app.js\")", new[] { "resources/css/app.css", "resources/js/app.js" })]
    [InlineData("@vite(['resources/css/app.css', 'resources/js/app.js'])", new[] { "resources/css/app.css", "resources/js/app.js" })]
    public void Vite_PassesTheEntriesAndWritesTheTags(string directive, string[] entries)
    {
        var environment = new FakeEnvironment();
        var html = Render(environment, null, ("page", $"<head>{directive}</head>"));
        Assert.Equal("<head><script type=\"module\" src=\"/build/app.js\"></script></head>", html);
        Assert.Equal(entries, Assert.Single(environment.ViteCalls));
    }

    [Theory]
    [InlineData("@vite()")]
    [InlineData("@vite(Model)")]
    [InlineData("@vite('')")]
    [InlineData("@vite('a' 'b')")]
    public void Vite_TakesQuotedEntries(string directive)
    {
        var error = Assert.Single(Run(("page", $"<head>{directive}</head>")).Diagnostics);
        Assert.Equal("LN100", error.Id);
    }

    // ------------------------------------------------------------------------------------------ without a request

    private const string CallsRenderWithoutARequest = DefaultModels + """
        namespace LaraNet.Generated { public static class Caller { public static LaraNet.Core.Http.Response Go() => Views_Page.Render(); } }
        """;

    [Theory]
    // P2-4: the view, its layout, a partial or a component reads the request.
    [InlineData("page", "<form>@csrf</form>")]
    [InlineData("page", "@extends('layouts.l')")]
    [InlineData("page", "@include('partials.p')")]
    [InlineData("page", "<x-c />")]
    [InlineData("page", "<a href=\"{{ route ( \"home\") }}\">x</a>")]
    [InlineData("page", "@if (user<string>() is null)x@endif")]
    [InlineData("page", "@error('a')x@enderror")]
    // V1-N1: calls inside an interpolation are calls.
    [InlineData("page", "{{ $\"to {route(\"home\")}\" }}")]
    [InlineData("page", "<x-c2 :t='$@\"{session(\"s\")}\"' />")]
    public void RenderWithoutTheRequest_IsACompileError_ForAViewThatReadsIt(string _, string page)
    {
        var result = Run(CallsRenderWithoutARequest,
            ("page", page),
            ("layouts.l", "<p>{{ old(\"a\") }}</p>"),
            ("partials.p", "@auth x @endauth"),
            ("components.c", "@vite('resources/js/app.js')"),
            ("components.c2", "@props(string? t = null)\n<b>{{ t }}</b>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0619", error.Id);
        Assert.Contains("Render it with Render(request, ...)", error.GetMessage());
    }

    [Theory]
    [InlineData("<p>{{ Old }} rerouted(1) user.Name</p>")]
    [InlineData("<x-plain />@include('partials.plain')")]
    // V1-N1: a helper name in a string, a character or a comment is not a call.
    [InlineData("<p>{{ \"Use the route(name) helper\" }} {{ 1 /* session( */ }} {{ @\"old(\" }} {{ '(' }} {{ $\"user(\" }}</p>")]
    [InlineData("@if (\"old(\".Length > 0 /* route( */)x@endif<x-plain :title='\"route(\"' />")]
    public void RenderWithoutTheRequest_StaysForAViewThatDoesNotReadIt(string page)
    {
        var result = Run(CallsRenderWithoutARequest.Replace("namespace LaraNet.Generated {", "namespace LaraNet.Generated { public static class Holder { public static string Old => \"\"; }"),
            ("page", "@use(LaraNet.Generated)\n" + page.Replace("{{ Old }}", "{{ Holder.Old }}")),
            ("partials.plain", "<b>x</b>"),
            ("components.plain", "@props(string? title = null)\n<i>y</i>"));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void WithoutARequest_RequestValuesAreMissing_AndCsrfSaysHowToRender()
    {
        Assert.Equal("<p>fallback</p>", RenderPage(null, ("page", "<p>{{ old(\"x\", \"fallback\") }}{{ session(\"s\") }}@auth!@endauth@error('x')!@enderror</p>")));
        var error = Assert.Throws<InvalidOperationException>(() => RenderPage(null, ("page", "<form>@csrf</form>")));
        Assert.Contains("request.View", error.Message);
    }

    // ------------------------------------------------------------------------------------------ through the web group

    private static Template Page(Assembly assembly, object? model = null) => View(assembly, "Views_Page", model);

    [Fact]
    public async Task WebView_ReadsTheSessionToken_TheSessionUser_AndNamedRoutes()
    {
        _ = typeof(PoC.Data.AuthenticatedAuthor);
        var assembly = Compile(("page", "<p class=\"who\">@auth{{ user<PoC.Data.AuthenticatedAuthor>()!.Name }}@else guest @endauth</p>" +
            "<a href=\"{{ route(\"login\") }}\">login</a><form method=\"post\" action=\"/echo\">@csrf</form>"));
        // P2-5: larger than the buffer's first block, with multi-byte characters: Content-Length counts bytes.
        var big = Compile(("page", "@csrf@for (var i = 0; i < 3000; i++)<p>é€😀{{ i }}</p>@endfor"));
        await using var app = BrowserM9Tests.BuildSampleApp(routes: router => router.Web().Group(web =>
        {
            web.Get("/page", (_, request) => ValueTask.FromResult(request.View(Page(assembly))));
            web.Get("/big", (_, request) => ValueTask.FromResult(request.View(Page(big))));
            web.Post("/echo", static (_, _) => ValueTask.FromResult(Response.Text("accepted")));
        }));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var guest = await browser.GetAsync("/page"))
        {
            Assert.Equal("text/html; charset=utf-8", guest.Content.Headers.ContentType!.ToString());
            var document = Parser.ParseDocument(browser.LastBody!);
            Assert.Equal("guest", document.QuerySelector("p.who")!.TextContent.Trim());
            Assert.Equal("/login", document.QuerySelector("a")!.GetAttribute("href"));
        }
        // The token @csrf wrote is the session's: the POST passes VerifyCsrfToken.
        using (var echo = await browser.PostFormAsync("/echo"))
            Assert.Equal(HttpStatusCode.OK, echo.StatusCode);
        await BrowserM9Tests.LoginAsync(browser);
        await browser.GetAsync("/page");
        Assert.Equal("Ada Lovelace", Parser.ParseDocument(browser.LastBody!).QuerySelector("p.who")!.TextContent);

        using var page = await client.GetAsync("/big");
        var bytes = await page.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 16 * 1024);
        Assert.NotEqual(true, page.Headers.TransferEncodingChunked);
        Assert.Equal(bytes.Length, page.Content.Headers.ContentLength);
        Assert.EndsWith("<p>é€😀2999</p>", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task WebView_CanRunsTheApplicationPolicy_ForTheSessionUser()
    {
        _ = typeof(PoC.Data.EditablePost);
        var assembly = Compile(("page", "@model(PoC.Data.EditablePost)\n<p>@can(PoC.Data.PostAbilities.EditDraft, Model)edit@else read-only@endcan</p>"));
        var post = new PoC.Data.EditablePost(7, "s", "T", "B", PoC.Data.PostStatus.Draft, AuthorId: 1);
        await using var app = BrowserM9Tests.BuildSampleApp(routes: router => router.Web().Group(web =>
            web.Get("/page", (_, request) => ValueTask.FromResult(request.View(Page(assembly, post))))));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);

        var guest = new Browser(client);
        await guest.GetAsync("/page");
        Assert.Equal("<p> read-only</p>", guest.LastBody);
        var ada = new Browser(client);
        await BrowserM9Tests.LoginAsync(ada);
        await ada.GetAsync("/page");
        Assert.Equal("<p>edit</p>", ada.LastBody);
        var grace = new Browser(client);
        await BrowserM9Tests.LoginAsync(grace, "grace@laranet.dev");
        await grace.GetAsync("/page");
        Assert.Equal("<p> read-only</p>", grace.LastBody);
    }

    [Fact]
    public async Task WebView_RenderErrorsBecomeThe500Page_WithNoPartialOutput()
    {
        var assembly = Compile(("page", "<p>before</p>{{ ((string?)null)!.Length }}<p>after</p>"));
        await using var app = BrowserM9Tests.BuildSampleApp(routes: router => router.Web().Group(web =>
            web.Get("/page", (_, request) => ValueTask.FromResult(request.View(Page(assembly))))));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        using var response = await browser.GetAsync("/page");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Correlation-Id"));
        Assert.Contains("500 | Server Error", browser.LastBody);
        Assert.DoesNotContain("before", browser.LastBody);
        Assert.DoesNotContain("NullReference", browser.LastBody);
    }

    [Fact]
    public async Task WebView_ViteWritesDevServerTags_ThenManifestTags()
    {
        var assembly = Compile(("page", "<head>@vite(['resources/css/app.css', 'resources/js/app.js'])</head>"));
        var publicDir = Directory.CreateTempSubdirectory("laranet-vite-view-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(publicDir, "build", ".vite"));
            await File.WriteAllTextAsync(Path.Combine(publicDir, "build", ".vite", "manifest.json"), """
                {
                  "resources/css/app.css": { "file": "assets/app-1a2b.css", "src": "resources/css/app.css", "isEntry": true },
                  "resources/js/app.js": { "file": "assets/app-3c4d.js", "src": "resources/js/app.js", "isEntry": true, "imports": ["_shared.js"] },
                  "_shared.js": { "file": "assets/shared-5e6f.js" }
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(publicDir, "hot"), "http://127.0.0.1:5173");
            await using var app = BrowserM9Tests.BuildSampleApp(
                services: s => s.AddVite(new ViteOptions { PublicPath = publicDir }),
                routes: router => router.Web().Group(web =>
                    web.Get("/page", (_, request) => ValueTask.FromResult(request.View(Page(assembly))))));
            await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
            using var client = Browser.CreateClient(host.BaseAddress);
            var browser = new Browser(client);

            await browser.GetAsync("/page");
            var dev = Parser.ParseDocument(browser.LastBody!);
            Assert.Equal(["/@vite/client", "/resources/js/app.js"], dev.QuerySelectorAll("script").Select(static s => s.GetAttribute("src")));
            Assert.Equal("/resources/css/app.css", dev.QuerySelector("link[rel=stylesheet]")!.GetAttribute("href"));

            File.Delete(Path.Combine(publicDir, "hot"));
            await browser.GetAsync("/page");
            var document = Parser.ParseDocument(browser.LastBody!);
            Assert.Equal("/build/assets/app-1a2b.css", document.QuerySelector("link[rel=stylesheet]")!.GetAttribute("href"));
            Assert.Equal("/build/assets/shared-5e6f.js", document.QuerySelector("link[rel=modulepreload]")!.GetAttribute("href"));
            Assert.Equal("/build/assets/app-3c4d.js", Assert.Single(document.QuerySelectorAll("script")).GetAttribute("src"));
            Assert.Single(document.QuerySelectorAll("link[rel=stylesheet]"));
        }
        finally
        {
            Directory.Delete(publicDir, recursive: true);
        }
    }

    [Fact]
    public void ErrorPage_HidesTheMessageOfA500()
    {
        Assert.Equal(new ErrorPage(500, "Server Error", "Something went wrong on our side."), ErrorPage.For(500, "secret detail"));
        Assert.Equal(new ErrorPage(403, "Forbidden", "Only the author."), ErrorPage.For(403, "Only the author."));
        Assert.Equal("Page Expired", ErrorPage.For(419, null).Title);
    }
}
