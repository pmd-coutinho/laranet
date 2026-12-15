using System.Text;
using LaraNet.Core.Views;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M11: the root view's <c>@inertia</c> and <c>@inertiaHead</c> directives. Where they may appear is in the
/// output-context matrix (<see cref="BladeOutputContextMatrixM10Tests"/>); these cover their arguments, what they
/// write, and the errors at render time.
/// </summary>
public sealed class InertiaDirectivesM11Tests
{
    private sealed class RootEnvironment(string? body, string? head) : ViewEnvironment
    {
        public List<string> Ids { get; } = [];
        public override string CsrfToken => "token";
        public override string? Old(string field, string? fallback) => fallback;
        public override string? Error(string field) => null;
        public override string? Session(string key) => null;
        public override object? User => null;
        public override bool Can<TResource>(string ability, TResource resource) => false;
        public override string Route(string name, (string Name, object? Value)[] values) => "/";
        public override string ViteTags(string[] entries) => "";

        public override string? InertiaBody(string id)
        {
            Ids.Add(id);
            return body;
        }

        public override string? InertiaHead() => head;
    }

    private static string Render(ViewEnvironment environment, string template)
    {
        var assembly = Compile(("page", template));
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output, environment))
        {
            View(assembly, "Views_Page", null).Execute(context);
            context.Complete();
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    [Theory]
    [InlineData("@inertia", "app")]
    [InlineData("@inertia()", "app")]
    [InlineData("@inertia('root')", "root")]
    [InlineData("@inertia(\"my-app_2:x.y\")", "my-app_2:x.y")]
    public void Inertia_WritesTheEnvironmentsMarkup_ForTheId(string directive, string id)
    {
        var environment = new RootEnvironment("<div id=\"x\"></div>", "<title>t</title>");
        var html = Render(environment, $"<head>@inertiaHead</head><body>{directive}</body>");
        Assert.Equal("<head><title>t</title></head><body><div id=\"x\"></div></body>", html);
        Assert.Equal([id], environment.Ids);
    }

    [Theory]
    [InlineData("@inertia(Model)")]
    [InlineData("@inertia('')")]
    [InlineData("@inertia('1app')")]
    [InlineData("@inertia('a b')")]
    [InlineData("@inertia('a\"b')")]
    [InlineData("@inertia('a', 'b')")]
    public void Inertia_TakesOneQuotedId(string directive)
    {
        var error = Assert.Single(Run(("page", $"<body>{directive}</body>")).Diagnostics);
        Assert.Equal("LN100", error.Id);
    }

    [Fact]
    public void InertiaHead_TakesNoArguments_SoParenthesesAfterItAreText()
        // As for @csrf: a directive without arguments ends at its name.
        => Assert.Equal("<head><title>t</title>('x')</head>",
            Render(new RootEnvironment("", "<title>t</title>"), "<head>@inertiaHead('x')</head>"));

    [Theory]
    [InlineData("<div @inertia></div>")]
    [InlineData("<div class=\"@inertia\"></div>")]
    [InlineData("<script>@inertia</script>")]
    [InlineData("<title>@inertiaHead</title>")]
    [InlineData("<!-- @inertiaHead -->")]
    public void TheDirectives_OnlyGoInText(string template)
    {
        var error = Assert.Single(Run(("page", template)).Diagnostics);
        Assert.Equal("LN109", error.Id);
    }

    [Fact]
    public void OutsideAnInertiaRender_TheDirectivesThrow()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Render(new RootEnvironment(null, null), "<body>@inertia</body>"));
        Assert.Contains("only valid in the Inertia root view", error.Message);
        error = Assert.Throws<InvalidOperationException>(() => Render(new RootEnvironment(null, null), "<head>@inertiaHead</head>"));
        Assert.Contains("@inertiaHead", error.Message);
    }

    [Fact]
    public void ARootView_ReadsTheRequest_SoRenderWithoutOneIsACompileError()
    {
        var result = Run(DefaultModels + """
            namespace LaraNet.Generated { public static class Caller { public static LaraNet.Core.Http.Response Go() => Views_Page.Render(); } }
            """, ("page", "<body>@inertia</body>"));
        Assert.Empty(result.Diagnostics);
        Assert.Equal("CS0619", Assert.Single(result.CompileErrors).Id);
    }
}
