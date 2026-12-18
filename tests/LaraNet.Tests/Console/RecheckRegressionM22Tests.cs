using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Scheduling;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22 review recheck (R1–R5): key:generate without .env loading, --version after a command, the allow-list's end of
/// options and its framework-only make:*, and a shell line continuation.
/// </summary>
public sealed class RecheckRegressionM22Tests : IDisposable
{
    private const string OldKey = "base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-recheck-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string EnvPath => Path.Combine(_root, ".env");

    // An application whose startup checks fail: a route middleware that is not registered.
    private ApplicationBuilder Broken() => Application.Configure().WithBasePath(_root)
        .WithEnvironmentStore(new InMemoryEnvironmentStore([KeyValuePair.Create("APP_ENV", "local")]))
        .WithRoutes(static routes => routes.Map(static r => r.Middleware<M62UnregisteredMiddleware>().Group(static g => g.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home"))))));

    private static async Task<(int Code, string Output)> Run(Application app, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        output.ErrorOutput = output;
        var code = await app.Artisan.RunAsync(args, output, new StringReader(""));
        return (code, output.Fetch());
    }

    // ----- R1 -----

    [Fact]
    public async Task Key_generate_leaves_an_env_file_the_application_does_not_load_untouched()
    {
        // The default builder does not read .env, so the application runs in production and has no app.key.
        var original = $"APP_ENV=local\nAPP_KEY={OldKey}\n";
        File.WriteAllText(EnvPath, original);
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore()).Build([]);
        Assert.True(app.Environment.IsProduction());

        foreach (var args in new[] { ["key:generate", "-n"], new[] { "key:generate", "--force" } })
        {
            var (code, output) = await Run(app, args);
            Assert.Equal(1, code);
            Assert.Contains("does not load .env", output, StringComparison.Ordinal);
            Assert.Matches("base64:[A-Za-z0-9+/]{43}=", output);
            Assert.Equal(original, File.ReadAllText(EnvPath));
        }
    }

    [Fact]
    public async Task Key_generate_replaces_an_existing_key_line_and_asks_first_in_production()
    {
        // .env is loaded, but a real (empty) APP_KEY wins over the file's, so app.key is empty while the line holds a key.
        var original = $"APP_ENV=production\nAPP_KEY={OldKey}\nOTHER=1\n";
        File.WriteAllText(EnvPath, original);
        await using var app = Application.Configure().WithBasePath(_root)
            .WithEnvironmentStore(new InMemoryEnvironmentStore([KeyValuePair.Create("APP_KEY", "")]))
            .WithEnvironmentFile().Build([]);
        Assert.True(app.Environment.IsProduction());

        var (code, output) = await Run(app, "key:generate", "-n");
        Assert.Equal(0, code);
        Assert.Contains("Command cancelled.", output, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(EnvPath));

        (code, _) = await Run(app, "key:generate", "--force");
        Assert.Equal(0, code);
        Assert.Matches("^APP_ENV=production\nAPP_KEY=base64:[A-Za-z0-9+/]{43}=\nOTHER=1\n$", File.ReadAllText(EnvPath));
    }

    // ----- R2 -----

    [Fact]
    public async Task Version_after_a_command_prints_the_version_and_runs_nothing()
    {
        var ran = 0;
        await using var app = Broken()
            .WithSchedule(s => s.Call(() => Interlocked.Increment(ref ran)).Name("billing").EveryMinute())
            .Build(["schedule:run"]);
        Assert.NotEmpty(app.ValidationErrors);

        // Symfony's doRun checks --version/-V (and -Vq, --version=…) before it looks at the command.
        foreach (var args in new[] { ["schedule:run", "-V"], ["schedule:run", "--version"], ["schedule:run", "-Vq"], new[] { "-v", "schedule:run", "--version=1" } })
        {
            Assert.True(app.RunsDespiteFailedChecks(args), string.Join(' ', args));
            var (code, output) = await Run(app, args);
            Assert.Equal(0, code);
            Assert.StartsWith("LaraNet", output, StringComparison.Ordinal);
            Assert.DoesNotContain("Running", output, StringComparison.Ordinal);
        }
        Assert.Equal(0, ran);

        // After "--", -V is an argument, not the option.
        Assert.False(app.RunsDespiteFailedChecks(["schedule:run", "--", "-V"]));
    }

    // ----- R3 -----

    [Fact]
    public async Task The_allow_list_reads_the_command_line_as_Artisan_does()
    {
        await using var app = Broken()
            .WithCommand("billing:run {value?}", static _ => Task.FromResult(0))
            .Build(["billing:run"]);
        Assert.NotEmpty(app.ValidationErrors);
        Assert.False(app.RunsDespiteFailedChecks(["billing:run", "--", "--help"]));
        Assert.False(app.RunsDespiteFailedChecks(["billing:run", "--", "-V"]));
        // The command is the first argument, not the first token: a leading global option does not hide it.
        Assert.False(app.RunsDespiteFailedChecks(["-v", "billing:run"]));
        Assert.False(app.RunsDespiteFailedChecks(["--no-ansi", "schedule:run"]));
        Assert.True(app.RunsDespiteFailedChecks(["billing:run", "--help"]));
        Assert.True(app.RunsDespiteFailedChecks(["-v", "list"]));
    }

    // ----- R4 -----

    [Fact]
    public async Task Only_the_frameworks_generators_skip_the_startup_checks()
    {
        await using var app = Broken()
            .WithCommand("make:invoices", static _ => Task.FromResult(0), "Bill every customer")
            .Build(["make:invoices"]);
        Assert.NotEmpty(app.ValidationErrors);
        Assert.False(app.RunsDespiteFailedChecks(["make:invoices"]));
        Assert.True(app.RunsDespiteFailedChecks(["make:controller", "Invoices"]));
        Assert.True(app.RunsDespiteFailedChecks(["route:list"]));
    }

    [Fact]
    public async Task An_application_command_that_replaces_a_framework_one_is_checked()
    {
        await using var app = Broken()
            .WithCommand("down", static _ => Task.FromResult(0), "The application's own down")
            .Build(["down"]);
        Assert.False(app.RunsDespiteFailedChecks(["down"]));
        Assert.True(app.RunsDespiteFailedChecks(["up"]));
    }

    // ----- R5 -----

    [Fact]
    public void A_line_continuation_between_words_is_not_an_argument()
    {
        // As `sh -c`: backslash-newline joins the lines; a trailing backslash stays literal.
        Assert.Equal(["a", "b"], ShellWords.Split("a \\\nb"));
        Assert.Equal(["ab"], ShellWords.Split("a\\\nb"));
        Assert.Equal(["a", "c\\"], ShellWords.Split("a c\\"));
        Assert.Equal(["a b"], ShellWords.Split("a\\ b"));
    }
}
