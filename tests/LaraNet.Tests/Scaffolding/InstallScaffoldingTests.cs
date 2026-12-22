using System.Text.Json.Nodes;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using LaraNet.Telescope;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Scaffolding;

/// <summary>
/// <c>pulse:install</c> and <c>telescope:install</c> write files into the application: they must compile there (the
/// starter kits build with warnings as errors), use the application's namespace, and carry Laravel's config defaults.
/// </summary>
[Collection("PulseM28")]
public sealed class InstallScaffoldingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-install-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Pulse_install_writes_Laravel_defaults_and_a_provider_that_compiles_in_the_app_namespace()
    {
        File.WriteAllText(Path.Combine(_root, "Shop.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Acme.Shop</RootNamespace></PropertyGroup></Project>");
        await using var sp = PulseApp();
        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());

        Assert.Equal(0, await artisan.CallAsync("pulse:install"));

        // The installed file is loaded as it is (config/pulse.json defines pulse.*), with no environment variable set.
        var config = LoadInstalled("pulse");
        // Laravel: 'enabled' => env('PULSE_ENABLED', true). Null leaves it to PULSE_ENABLED and APP_ENV (off in production).
        Assert.True(config.Has("pulse.enabled"));
        Assert.Null(config.Get("pulse.enabled"));
        Assert.Equal("pulse", config.Get("pulse.path"));
        Assert.Null(config.Get("pulse.domain"));
        Assert.Equal("storage", config.Get("pulse.ingest.driver"));
        Assert.Equal(5000, Convert.ToInt32(config.Get("pulse.ingest.buffer")));
        Assert.Equal(1000, Convert.ToInt32(config.Get("pulse.storage.database.chunk")));
        foreach (var recorder in new[] { "slow_requests", "slow_queries", "slow_jobs", "slow_outgoing_requests" })
            Assert.Equal(1000, Convert.ToInt32(config.Get($"pulse.recorders.{recorder}.threshold")));

        var provider = File.ReadAllText(Path.Combine(_root, "app", "Providers", "PulseServiceProvider.cs"));
        Assert.Contains("namespace Acme.Shop.App.Providers;", provider);
        AssertCompilesInApp(provider, """
            using Acme.Shop.App.Providers;
            using LaraNet.Core.Auth;
            using Microsoft.Extensions.DependencyInjection;

            public sealed record AppUser(string Email);

            public static class Wiring
            {
                public static void Register(IServiceCollection services) =>
                    services.AddGate<AppUser>(gate => PulseServiceProvider.ConfigureGate(gate, user => user.Email == "admin@example.com"));
            }
            """);
    }

    [Fact]
    public async Task Pulse_installed_config_leaves_Pulse_on_in_local_and_off_in_production()
    {
        await using (var sp = PulseApp())
            Assert.Equal(0, await new Artisan(sp, sp.GetServices<CommandDescriptor>()).CallAsync("pulse:install"));

        var config = LoadInstalled("pulse");
        Assert.True(config.Has("pulse.enabled"));
        Assert.Null(config.Get("pulse.enabled"));
        var options = new PulseOptions();
        options.ApplyConfig(config);
        if (Environment.GetEnvironmentVariable("PULSE_ENABLED") is { Length: > 0 })
            return; // An explicit PULSE_ENABLED decides, as in Laravel; the defaults below need it unset.
        Assert.True(options.ResolveEnabled("local", config));
        Assert.False(options.ResolveEnabled("production", config));
    }

    [Fact]
    public async Task Pulse_install_keeps_edited_files_unless_force_is_passed()
    {
        await using var sp = PulseApp();
        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
        Assert.Equal(0, await artisan.CallAsync("pulse:install"));
        var configPath = Path.Combine(_root, "config", "pulse.json");
        var providerPath = Path.Combine(_root, "app", "Providers", "PulseServiceProvider.cs");
        File.WriteAllText(configPath, "{ \"pulse\": { \"path\": \"edited\" } }");
        File.WriteAllText(providerPath, "// edited");

        // --force is defined on the command; without it on the command line nothing is overwritten.
        Assert.Equal(0, await artisan.CallAsync("pulse:install"));
        Assert.Contains("edited", File.ReadAllText(configPath));
        Assert.Equal("// edited", File.ReadAllText(providerPath));

        Assert.Equal(0, await artisan.CallAsync("pulse:install --force"));
        Assert.DoesNotContain("edited", File.ReadAllText(configPath));
        Assert.Contains("class PulseServiceProvider", File.ReadAllText(providerPath));
    }

    [Fact]
    public async Task Telescope_install_writes_a_provider_that_compiles_in_the_app_namespace()
    {
        // No <RootNamespace>: the project file's name is the namespace, as for make:*.
        File.WriteAllText(Path.Combine(_root, "BlogApp.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var db = $"Data Source=telescope_install_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(db);
        keepAlive.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddSingleton(new ApplicationPaths(_root));
        services.AddTelescope(o => o.ConnectionFactory = _ => new SqliteConnection(db));
        await using var sp = services.BuildServiceProvider();

        Assert.Equal(0, await new Artisan(sp, sp.GetServices<CommandDescriptor>()).CallAsync("telescope:install"));

        var config = LoadInstalled("telescope");
        // Laravel: 'enabled' => env('TELESCOPE_ENABLED', true); null leaves it to TELESCOPE_ENABLED and APP_ENV.
        Assert.True(config.Has("telescope.enabled"));
        Assert.Null(config.Get("telescope.enabled"));
        Assert.Equal("telescope", config.Get("telescope.path"));

        var provider = File.ReadAllText(Path.Combine(_root, "app", "Providers", "TelescopeServiceProvider.cs"));
        Assert.Contains("namespace BlogApp.App.Providers;", provider);
        AssertCompilesInApp(provider, """
            using BlogApp.App.Providers;
            using LaraNet.Core.Auth;
            using Microsoft.Extensions.DependencyInjection;

            public sealed record AppUser(string Email);

            public static class Wiring
            {
                public static void Register(IServiceCollection services) =>
                    services.AddGate<AppUser>(gate => TelescopeServiceProvider.ConfigureGate(gate, user => user.Email == "admin@example.com"));
            }
            """);
    }

    [Fact]
    public void Application_namespace_matches_the_make_generators()
    {
        var paths = new ApplicationPaths(_root);
        // The temp folder is named "laranet-install-XXXX": the hyphens become underscores, as dotnet new does.
        Assert.Equal(Path.GetFileName(_root).Replace('-', '_'), ApplicationNamespace.Root(paths));
        File.WriteAllText(Path.Combine(_root, "Store.csproj"), "<Project><PropertyGroup><RootNamespace> Acme.Store </RootNamespace></PropertyGroup></Project>");
        Assert.Equal("Acme.Store", ApplicationNamespace.Root(paths));
        Assert.Equal("Acme.Store.App.Providers", ApplicationNamespace.Providers(paths));
    }

    /// <summary>
    /// Project and folder names that are not C# identifiers become safe namespaces the way <c>dotnet new</c> derives
    /// them: split on '.', replace other characters with '_', and prefix '_' to an empty segment or one starting with a digit.
    /// </summary>
    [Theory]
    [InlineData("my-app", "my_app")]
    [InlineData("1app", "_1app")]
    [InlineData("api-x", "api_x")]
    [InlineData("My.Shop", "My.Shop")]
    [InlineData("acme.2024.web", "acme._2024.web")]
    [InlineData("my app+v2", "my_app_v2")]
    public void Application_namespace_makes_project_names_safe(string project, string expected)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(dir, project + ".csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Assert.Equal(expected, ApplicationNamespace.Root(new ApplicationPaths(dir)));
        Assert.Equal(expected + ".App.Providers", ApplicationNamespace.Providers(new ApplicationPaths(dir)));

        // Without a project file the folder name is used the same way.
        var folder = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"), project)).FullName;
        Assert.Equal(expected, ApplicationNamespace.Root(new ApplicationPaths(folder)));
    }

    [Theory]
    [InlineData("my-app")]
    [InlineData("Acme..Shop")]
    [InlineData("Acme.1Shop")]
    [InlineData("Acme.class")]
    public async Task Pulse_install_refuses_an_invalid_RootNamespace_before_writing(string rootNamespace)
    {
        File.WriteAllText(Path.Combine(_root, "Shop.csproj"), $"<Project><PropertyGroup><RootNamespace>{rootNamespace}</RootNamespace></PropertyGroup></Project>");
        Assert.False(ApplicationNamespace.TryRoot(new ApplicationPaths(_root), out _, out var error));
        Assert.Contains("is not a valid C# namespace", error);
        Assert.Throws<InvalidOperationException>(() => ApplicationNamespace.Root(new ApplicationPaths(_root)));

        await using var sp = PulseApp();
        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
        Assert.Equal(1, await artisan.CallAsync("pulse:install"));
        Assert.False(File.Exists(Path.Combine(_root, "app", "Providers", "PulseServiceProvider.cs")));
        Assert.False(File.Exists(Path.Combine(_root, "config", "pulse.json")));

        // make:* checks the same way instead of writing a class that cannot compile.
        await using var make = new ServiceCollection().AddSingleton(new ApplicationPaths(_root)).BuildServiceProvider();
        Assert.Equal(1, await new Artisan(make, MakeCommands.All()).CallAsync("make:model Post"));
        Assert.False(Directory.Exists(Path.Combine(_root, "app", "Models")));
    }

    [Fact]
    public async Task Installers_write_providers_that_compile_for_a_hyphenated_project()
    {
        File.WriteAllText(Path.Combine(_root, "my-app.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await using (var sp = PulseApp())
            Assert.Equal(0, await new Artisan(sp, sp.GetServices<CommandDescriptor>()).CallAsync("pulse:install"));

        var db = $"Data Source=telescope_install_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(db);
        keepAlive.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddSingleton(new ApplicationPaths(_root));
        services.AddTelescope(o => o.ConnectionFactory = _ => new SqliteConnection(db));
        await using (var sp = services.BuildServiceProvider())
            Assert.Equal(0, await new Artisan(sp, sp.GetServices<CommandDescriptor>()).CallAsync("telescope:install"));

        var pulse = File.ReadAllText(Path.Combine(_root, "app", "Providers", "PulseServiceProvider.cs"));
        var telescope = File.ReadAllText(Path.Combine(_root, "app", "Providers", "TelescopeServiceProvider.cs"));
        Assert.Contains("namespace my_app.App.Providers;", pulse);
        Assert.Contains("namespace my_app.App.Providers;", telescope);
        AssertCompilesInApp([pulse, telescope], """
            using my_app.App.Providers;
            using LaraNet.Core.Auth;
            using Microsoft.Extensions.DependencyInjection;

            public sealed record AppUser(string Email);

            public static class Wiring
            {
                public static void Register(IServiceCollection services)
                {
                    services.AddGate<AppUser>(gate => PulseServiceProvider.ConfigureGate(gate, user => user.Email == "admin@example.com"));
                    services.AddGate<AppUser>(gate => TelescopeServiceProvider.ConfigureGate(gate, user => user.Email == "admin@example.com"));
                }
            }
            """);
    }

    /// <summary>The installed <c>config/{name}.json</c>, parsed as the framework loads it (no environment variable set).</summary>
    private ConfigRepository LoadInstalled(string name)
    {
        using var _ = Env.UseStore(new InMemoryEnvironmentStore());
        var tree = JsonConfigFiles.Parse(File.ReadAllBytes(Path.Combine(_root, "config", name + ".json")), name + ".json");
        return new ConfigRepository(new ConfigTree { [name] = tree });
    }

    private ServiceProvider PulseApp()
    {
        var db = Path.Combine(_root, "pulse.db");
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddSingleton(new ApplicationPaths(_root));
        services.AddSingleton<ICacheStore>(new ArrayStore());
        services.AddPulse(o =>
        {
            o.Enabled = true;
            o.ConnectionFactory = _ =>
            {
                var c = new SqliteConnection($"Data Source={db}");
                c.Open();
                return c;
            };
        });
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Compiles the generated file with the starter kit's settings (implicit usings, nullable, warnings as errors) against
    /// the real LaraNet assemblies, together with app code that calls it.
    /// </summary>
    private static void AssertCompilesInApp(string generated, string app) => AssertCompilesInApp([generated], app);

    private static void AssertCompilesInApp(string[] generated, string app)
    {
        const string implicitUsings = """
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """;
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = new[] { implicitUsings, app }.Concat(generated).Select(s => CSharpSyntaxTree.ParseText(s, parse));
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal)
                || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll" or "Microsoft.Extensions.DependencyInjection.Abstractions.dll");
        var references = platform
            .Append(typeof(LaraNet.Core.Auth.Gate).Assembly.Location)
            .Append(typeof(PulseOptions).Assembly.Location)
            .Append(typeof(TelescopeOptions).Assembly.Location)
            .Select(TestMetadataReferences.FromFile);
        var compilation = CSharpCompilation.Create("ScaffoldedApp", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));
        var problems = compilation.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning).ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
