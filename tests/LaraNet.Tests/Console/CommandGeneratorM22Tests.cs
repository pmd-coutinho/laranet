using System.Collections.Immutable;
using LaraNet.Core.Cli;
using LaraNet.Generators.Console;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>A command this test assembly's own build generates a registration for (no reflection).</summary>
[Signature("m22:greet {name : Who to greet} {--shout : Use capitals} {--times=1 : How often}", Description = "Greet someone", Aliases = "m22:hello")]
public sealed class GreetCommandM22(GreetingFormatterM22 formatter) : Command
{
    public override Task<int> HandleAsync()
    {
        var text = formatter.Format(Argument("name")!);
        if (Flag("shout"))
            text = text.ToUpperInvariant();
        for (var i = 0; i < int.Parse(Option("times")!, System.Globalization.CultureInfo.InvariantCulture); i++)
            Line(text);
        return Task.FromResult(Success);
    }
}

/// <summary>A service the generated factory injects.</summary>
public sealed class GreetingFormatterM22
{
    public string Format(string name) => $"Hello, {name}!";
}

/// <summary>M22: the command generator: registrations, constructor injection, and LN340–LN345.</summary>
public sealed class CommandGeneratorM22Tests
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Errors, string Source) Run(string source)
    {
        _ = typeof(Command);
        var compilation = CSharpCompilation.Create(
            "ConsoleApp",
            [CSharpSyntaxTree.ParseText("using System; using System.Threading.Tasks; using LaraNet.Core.Cli; using LaraNet.Core.Configuration; namespace App;\n" + source, Parse, path: "/app/Commands.cs")],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => TestMetadataReferences.FromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new CommandGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        return (diagnostics, errors, string.Join("\n", output.SyntaxTrees.Skip(1).Select(static t => t.ToString())));
    }

    [Fact]
    public void A_nested_command_is_checked_against_its_own_signature()
    {
        // LN345 must not read the nested command's Option("verbose-report") against the outer command's signature.
        var (diagnostics, errors, _) = Run("""
            [Signature("outer:run {name}")]
            public sealed class Outer : Command
            {
                public override Task<int> HandleAsync() => Task.FromResult(Argument("name") is null ? 1 : 0);

                [Signature("inner:run {--verbose-report}")]
                public sealed class Inner : Command
                {
                    public override Task<int> HandleAsync() => Task.FromResult(Flag("verbose-report") ? 0 : 1);
                }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
    }

    [Fact]
    public void A_config_file_is_found_from_its_own_base_list_only()
    {
        // N7: the generator's syntax filter looks for IConfigFile in the class's own base list (cheap in the IDE).
        var (_, errors, source) = Run("""
            public sealed class DirectConfig : LaraNet.Core.Configuration.IConfigFile
            {
                public static string Name => "direct";
                public static ConfigTree Define() => new();
            }
            public abstract class ConfigBase : IConfigFile
            {
                public static string Name => "base";
                public static ConfigTree Define() => new();
            }
            public sealed class IndirectConfig : ConfigBase
            {
            }
            """);
        Assert.Empty(errors);
        Assert.Contains("ConfigFiles.Register<global::App.DirectConfig>()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IndirectConfig", source, StringComparison.Ordinal);
    }

    [Fact]
    public void A_command_and_a_config_file_are_registered_at_build_time()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class Mailer { }
            [Signature("mail:send {user} {--queue=default}", Description = "Send mail", Hidden = true)]
            public sealed class SendMail(Mailer mailer, IServiceProvider? optional = null) : Command
            {
                public override Task<int> HandleAsync() => Task.FromResult(Argument("user") is null || Option("queue") is null || Flag("verbose") ? 1 : 0);
            }
            public sealed class MailConfig : IConfigFile
            {
                public static string Name => "mail";
                public static ConfigTree Define() => new() { ["default"] = "smtp" };
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]", source, StringComparison.Ordinal);
        Assert.Contains("CommandRegistry.Add(", source, StringComparison.Ordinal);
        Assert.Contains("new global::App.SendMail(", source, StringComparison.Ordinal);
        Assert.Contains("GetRequiredService<global::App.Mailer>", source, StringComparison.Ordinal);
        Assert.Contains("ConfigFiles.Register<global::App.MailConfig>()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SignatureParser", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[Signature("mail:send {user?} {other}")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }""", "LN340", "Cannot add a required argument \"other\" after an optional one \"user\".")]
    [InlineData("""[Signature("")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }""", "LN340", "Unable to determine command name from signature.")]
    [InlineData("""[Signature("mail:send {--verbose}")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }""", "LN341", "An option named \"verbose\" already exists.")]
    [InlineData("""[Signature("mail:send {--q|queue}")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }""", "LN341", "An option with shortcut \"q\" already exists.")]
    [InlineData("""[Signature("mail:send")] public sealed class C { }""", "LN342", "")]
    [InlineData("""[Signature("mail:send")] public abstract class C : Command { }""", "LN342", "")]
    [InlineData("""[Signature("mail:send")] public sealed class C : Command { public C() { } public C(int x) { } public override Task<int> HandleAsync() => Task.FromResult(0); }""", "LN344", "")]
    [InlineData("""[Signature("mail:send {user}")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(Argument("nope") is null ? 0 : 1); }""", "LN345", "'nope'")]
    [InlineData("""[Signature("mail:send {user}")] public sealed class C : Command { public override Task<int> HandleAsync() => Task.FromResult(Flag("force") ? 0 : 1); }""", "LN345", "'force'")]
    public void Invalid_commands_are_reported_at_build_time(string source, string id, string message)
    {
        var (diagnostics, _, _) = Run(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Two_commands_with_one_name_are_reported()
    {
        var (diagnostics, _, _) = Run("""
            [Signature("mail:send")] public sealed class A : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }
            [Signature("mail:send {user?}")] public sealed class B : Command { public override Task<int> HandleAsync() => Task.FromResult(0); }
            """);
        Assert.Equal("LN343", Assert.Single(diagnostics).Id);
    }

    [Fact]
    public async Task The_generated_registration_runs_with_injected_services()
    {
        var descriptor = Assert.Single(CommandRegistry.All, static d => d.Name == "m22:greet");
        Assert.Equal(typeof(GreetCommandM22), descriptor.Type);
        Assert.Equal("Greet someone", descriptor.Description);
        Assert.Equal(["m22:hello"], descriptor.Aliases);

        var services = new ServiceCollection().AddSingleton<GreetingFormatterM22>().BuildServiceProvider();
        var artisan = new Artisan(services, CommandRegistry.All);
        var output = ConsoleOutput.Buffered();
        Assert.Equal(0, await artisan.RunAsync(["m22:hello", "Taylor", "--shout", "--times=2"], output, TextReader.Null));
        Assert.Equal("HELLO, TAYLOR!\nHELLO, TAYLOR!\n", output.Fetch());

        Assert.Equal(0, await artisan.CallAsync("m22:greet", [new("name", "Abigail")]));
        Assert.Equal("Hello, Abigail!\n", artisan.Output());

        output = ConsoleOutput.Buffered();
        Assert.Equal(1, await artisan.RunAsync(["m22:greet"], output, TextReader.Null));
        Assert.Contains("Not enough arguments (missing: \"name\").", output.Fetch(), StringComparison.Ordinal);
    }
}
