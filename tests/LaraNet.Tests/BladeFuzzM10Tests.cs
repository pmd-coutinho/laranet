using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// A generator fuzzer (review finding P2-10). Random pages are built from directives, including the phase 2 ones,
/// echoes, quotes, raw-text elements, component tags, comment markers and awkward characters. They render through a
/// fixed layout, partial and component. Every page must generate without a generator exception or a hang, and every
/// compiler error must be reported at a template, not in the generated C#.
/// </summary>
/// <remarks>
/// The suite runs <see cref="DefaultIterations"/> pages per seed. Set <c>LARANET_FUZZ_ITERATIONS</c> for a longer
/// run, as the review did with 3,000 per seed.
/// </remarks>
public sealed class BladeFuzzM10Tests
{
    private const int DefaultIterations = 150;

    private static readonly string[] Alphabet =
    [
        // Text and markup, including raw-text elements and attribute contexts.
        "<p>", "</p>", "<div class=\"", "\">", "<a href='", "'>", "</a>", "<input value=", " ", ">", "<", "\"", "'", "=",
        "<textarea>", "</textarea>", "<title>", "</title>", "<style>", "</style>", "<script>", "</script>",
        "<svg>", "</svg>", "<!--", "-->", "text", "&amp;", "\r\n", "\n", "\u2028", "\uD800", "\0", "}}", "{{", "{!!", "!!}",
        // Echoes and C#.
        "{{ Model }}", "{{ 1 + }}", "{!! \"<b>\" !!}", "{{-- c --}}", "{{ message }}", "{{ old(\"a\") }}", "{{ old('a') }}",
        "{{ route(\"home\") }}", "{{ session(\"s\") }}", "{{ user<string>() }}", "{{ loop.Index }}", "{{ __w }}", "{{ x // c }}",
        // Phase 1 directives.
        "@if (true)", "@elseif (false)", "@else", "@endif", "@unless (false)", "@endunless", "@foreach (var i in new[] { 1, 2 })",
        "@endforeach", "@forelse (var j in new int[0])", "@empty", "@endforelse", "@for (var k = 0; k < 2; k++)", "@endfor",
        "@section('s')", "@endsection", "@yield('s')", "@include('partials.p')", "@extends('layouts.l')", "@push('st')",
        "@endpush", "@stack('st')", "@json(Model)", "@class(['a' => true])", "@checked(true)", "@model(string)", "@use(System)",
        "<x-c>", "</x-c>", "<x-c :title=\"Model\" />", "<x-slot:title>", "</x-slot>", "@@if", "@verbatim", "@endverbatim",
        // Phase 2 directives and helpers.
        "@csrf", "@method('PUT')", "@method('GET')", "@method()", "@error('a')", "@error(\"b\")", "@error()", "@enderror",
        "@auth", "@guest", "@endauth", "@endguest", "@can(\"edit\", Model)", "@cannot(\"edit\", Model)", "@endcan",
        "@endcannot", "@vite('resources/js/app.js')", "@vite(['a.css', 'b.js'])", "@vite()",
        "@foreach (var old in new[] { \"x\" })", "@foreach (var user in new[] { 1 })", "@foreach (var route in new[] { 1 })",
    ];

    private static readonly (string Name, string Text)[] Fixed =
    [
        ("layouts.l", "<html><head>@vite('resources/js/app.js')</head><body>@yield('s')@stack('st')</body></html>"),
        ("partials.p", "<form>@csrf @error('a'){{ message }}@enderror</form>"),
        ("components.c", "@props(Slot? title = null)\n<div>{{ title }}{{ Slot }}</div>"),
    ];

    private static readonly Lazy<CSharpCompilation> Base = new(() => Compilation(DefaultModels));

    public static TheoryData<int> Seeds => [1, 7];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task RandomTemplates_GenerateWithoutCrashing_AndEveryErrorIsAtATemplate(int seed)
    {
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("LARANET_FUZZ_ITERATIONS"), out var n) ? n : DefaultIterations;
        var random = new Random(seed);
        var problems = new List<string>();
        for (var i = 0; i < iterations && problems.Count < 5; i++)
        {
            var page = new StringBuilder();
            var length = random.Next(1, 24);
            for (var p = 0; p < length; p++)
                page.Append(Alphabet[random.Next(Alphabet.Length)]);
            var text = page.ToString();
            var run = Task.Run(() => Check(text));
            if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))) != run)
                problems.Add($"#{i} hangs: {Escape(text)}");
            else if (await run is { } problem)
                problems.Add($"#{i} {problem}: {Escape(text)}");
        }
        Assert.True(problems.Count == 0, $"seed {seed}:\n" + string.Join("\n", problems));
    }

    private static string? Check(string page)
    {
        var driver = Driver(Templates([.. Fixed, ("page", page)]))
            .RunGeneratorsAndUpdateCompilation(Base.Value, out var output, out var diagnostics);
        if (driver.GetRunResult().Results[0].Exception is { } exception)
            return "generator exception " + exception.GetType().Name + ": " + exception.Message;
        if (diagnostics.FirstOrDefault(static d => d.Id.StartsWith("CS", StringComparison.Ordinal)) is { } failed)
            return "generator failure " + failed;
        var unmapped = output.GetDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .FirstOrDefault(static d => !d.Location.GetMappedLineSpan().Path.EndsWith(".blade.html", StringComparison.Ordinal));
        return unmapped is null ? null : "error outside the templates " + unmapped;
    }

    private static string Escape(string text) => text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0").Replace("\u2028", "\\u2028").Replace("\uD800", "\\uD800");
}
