using System.Text.Json.Nodes;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: the configuration bootstrap and the config/env/about commands on a real application.</summary>
public sealed class ApplicationConsoleM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-app-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ApplicationBuilder Builder(IEnvironmentStore store) => Application.Configure()
        .WithEnvironmentFile()
        .WithBasePath(_root)
        .WithEnvironmentStore(store)
        .WithConfigFile("services", static () => new ConfigTree
        {
            ["billing"] = new ConfigTree { ["key"] = Env.Get("BILLING_KEY", "none"), ["retries"] = Env.Get("BILLING_RETRIES", 3) },
        });

    private void WriteEnv(string name, string contents) => File.WriteAllText(Path.Combine(_root, name), contents);

    private static ConfigRepository Config(Application app) => app.Services.GetRequiredService<ConfigRepository>();

    private static async Task<(int Code, string Output)> Run(Application app, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await app.Artisan.RunAsync(args, output, TextReader.Null);
        return (code, output.Fetch());
    }

    [Fact]
    public async Task The_env_file_feeds_the_configuration_and_real_variables_win()
    {
        WriteEnv(".env", "APP_NAME=\"Billing App\"\nAPP_ENV=local\nBILLING_KEY=from-dotenv\nBILLING_RETRIES=5\nAPP_DEBUG=true\n");
        var store = new InMemoryEnvironmentStore([new("BILLING_KEY", "from-process")]);
        await using var app = Builder(store).Build([]);
        var config = Config(app);

        Assert.Equal("Billing App", config.String("app.name"));
        Assert.Equal("local", config.String("app.env"));
        Assert.True(config.Boolean("app.debug"));
        Assert.Equal("from-process", config.String("services.billing.key"));
        // env() converts true/false/null/empty only, so a number stays a string and Config::integer refuses it, as in Laravel.
        Assert.Equal("5", config.Get("services.billing.retries"));
        Assert.Throws<ArgumentException>(() => config.Integer("services.billing.retries"));
        Assert.Equal("from-process", store.Get("BILLING_KEY"));
        Assert.Equal("5", store.Get("BILLING_RETRIES"));
        var state = app.Services.GetRequiredService<ConfigurationState>();
        Assert.Equal(Path.Combine(_root, ".env"), state.EnvironmentFile);
        Assert.False(state.LoadedFromCache);
    }

    [Fact]
    public async Task App_env_and_the_env_option_pick_the_environment_file()
    {
        WriteEnv(".env", "BILLING_KEY=base\n");
        WriteEnv(".env.staging", "BILLING_KEY=staging\n");
        WriteEnv(".env.testing", "BILLING_KEY=testing\nAPP_ENV=testing\n");

        await using (var app = Builder(new InMemoryEnvironmentStore([new("APP_ENV", "staging")])).Build([]))
            Assert.Equal("staging", Config(app).String("services.billing.key"));

        await using (var app = Builder(new InMemoryEnvironmentStore([new("APP_ENV", "staging")])).Build(["env", "--env=testing"]))
        {
            Assert.Equal("testing", Config(app).String("services.billing.key"));
            // App::environment(): --env wins over APP_ENV; patterns match as Str::is.
            Assert.Equal("testing", app.Environment.Name);
            Assert.Same(app.Environment, app.Services.GetRequiredService<ApplicationEnvironment>());
            Assert.True(app.Environment.Is("local", "testing"));
            Assert.True(app.Environment.Is("test*"));
            Assert.False(app.Environment.Is("Testing", "prod*", "*x"));
            Assert.True(app.Environment.RunningUnitTests());
            Assert.False(app.Environment.IsLocal() || app.Environment.IsProduction());
            var (code, output) = await Run(app, "env", "--env=testing");
            Assert.Equal(0, code);
            Assert.Equal("\n   INFO  The application environment is [testing].  \n\n", output);
        }

        await using (var app = Builder(new InMemoryEnvironmentStore([new("APP_ENV", "production")])).Build([]))
        {
            Assert.Equal("base", Config(app).String("services.billing.key"));
            Assert.True(app.Environment.IsProduction());
        }
    }

    [Fact]
    public async Task An_invalid_env_file_fails_startup_with_Laravels_message()
    {
        WriteEnv(".env", "BILLING_KEY=\"unterminated\n");
        var error = Assert.Throws<InvalidOperationException>(() => Builder(new InMemoryEnvironmentStore()).Build());
        Assert.StartsWith("The environment file is invalid!", error.Message, StringComparison.Ordinal);

        // From a command line the error is kept: the server refuses to start and every command exits with code 1.
        await using var app = Builder(new InMemoryEnvironmentStore()).Build(["env"]);
        Assert.StartsWith("The environment file is invalid!", Assert.Single(app.ValidationErrors), StringComparison.Ordinal);
        Assert.Equal(1, await app.RunConsoleAsync(["env"]));
    }

    [Fact]
    public async Task Config_cache_wins_over_the_env_file_until_it_is_cleared()
    {
        WriteEnv(".env", "BILLING_KEY=first\nONLY_IN_DOTENV=yes\n");
        await using (var app = Builder(new InMemoryEnvironmentStore()).Build([]))
        {
            var (code, output) = await Run(app, "config:cache");
            Assert.Equal(0, code);
            Assert.Contains("Configuration cached successfully.", output, StringComparison.Ordinal);
        }
        var cachePath = Path.Combine(_root, "bootstrap", "cache", "config.json");
        var cached = JsonNode.Parse(File.ReadAllText(cachePath))!;
        Assert.Equal("laranet-config", (string?)cached["format"]);
        Assert.Equal(1, (int?)cached["version"]);
        Assert.StartsWith("sha256:", (string?)cached["hash"], StringComparison.Ordinal);
        Assert.Equal("first", (string?)cached["items"]!["services"]!["billing"]!["key"]);

        // The .env file changes, but the cache wins, and .env is not read at all, so env() only sees real variables.
        WriteEnv(".env", "BILLING_KEY=second\nONLY_IN_DOTENV=yes\n");
        var store = new InMemoryEnvironmentStore();
        await using (var app = Builder(store).Build([]))
        {
            Assert.Equal("first", Config(app).String("services.billing.key"));
            Assert.Equal(3L, Config(app).Integer("services.billing.retries"));
            Assert.True(app.Services.GetRequiredService<ConfigurationState>().LoadedFromCache);
            Assert.Null(app.Services.GetRequiredService<ConfigurationState>().EnvironmentFile);
            Assert.Null(store.Get("ONLY_IN_DOTENV"));
            using (Env.UseStore(store))
                Assert.Null(Env.Get("ONLY_IN_DOTENV"));

            // config:cache rebuilds from .env, not from the cache it replaces.
            Assert.Equal(0, (await Run(app, "config:cache")).Code);
        }
        await using (var app = Builder(new InMemoryEnvironmentStore()).Build([]))
        {
            Assert.Equal("second", Config(app).String("services.billing.key"));
            var (code, output) = await Run(app, "config:clear");
            Assert.Equal(0, code);
            Assert.Contains("Configuration cache cleared successfully.", output, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(cachePath));

        WriteEnv(".env", "BILLING_KEY=third\n");
        await using (var app = Builder(new InMemoryEnvironmentStore()).Build([]))
            Assert.Equal("third", Config(app).String("services.billing.key"));
    }

    [Fact]
    public async Task A_corrupted_cache_is_refused()
    {
        WriteEnv(".env", "BILLING_KEY=first\n");
        await using (var app = Builder(new InMemoryEnvironmentStore()).Build([]))
            Assert.Equal(0, (await Run(app, "config:cache")).Code);
        // The hash catches a damaged or half-edited file. It is not a signature: whoever can write the file can recompute it.
        var cachePath = Path.Combine(_root, "bootstrap", "cache", "config.json");
        File.WriteAllText(cachePath, File.ReadAllText(cachePath).Replace("\"first\"", "\"forged\"", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => Builder(new InMemoryEnvironmentStore()).Build());
    }

    [Fact]
    public async Task Config_show_prints_a_file_or_a_key()
    {
        WriteEnv(".env", "BILLING_KEY=abc\n");
        await using var app = Builder(new InMemoryEnvironmentStore()).Build([]);

        var (code, output) = await Run(app, "config:show", "services");
        Assert.Equal(0, code);
        // ConfigShowCommand::formatKey shows nested keys with a ⇁ between the parts.
        Assert.Matches("^\n  services  \n  billing ⇁ key \\.+ abc  \n  billing ⇁ retries \\.+ 3  \n\n$", output);

        (code, output) = await Run(app, "config:show", "services.billing.key");
        Assert.Equal(0, code);
        Assert.Matches(@"services\.billing\.key \.+ abc", output);

        (code, output) = await Run(app, "config:show", "nope");
        Assert.Equal(1, code);
        Assert.Contains("Configuration file or key nope does not exist.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task About_reports_the_environment_and_cache_state()
    {
        WriteEnv(".env", "APP_NAME=Shop\nAPP_ENV=local\nAPP_DEBUG=true\n");
        await using var app = Builder(new InMemoryEnvironmentStore()).Build([]);

        var (code, output) = await Run(app, "about", "--json");
        Assert.Equal(0, code);
        var about = JsonNode.Parse(output)!;
        Assert.Equal("Shop", (string?)about["environment"]!["application_name"]);
        Assert.Equal("local", (string?)about["environment"]!["environment"]);
        Assert.True((bool?)about["environment"]!["debug_mode"]);
        Assert.False((bool?)about["cache"]!["config"]);

        (code, output) = await Run(app, "about", "--only=environment");
        Assert.Equal(0, code);
        Assert.Contains("Environment", output, StringComparison.Ordinal);
        Assert.Matches(@"Application Name \.+ Shop", output);
        Assert.DoesNotContain("Drivers", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_and_help_describe_the_registered_commands()
    {
        await using var app = Builder(new InMemoryEnvironmentStore()).WithCommand("billing:sync {account} {--dry-run}", static c =>
        {
            c.Line("syncing " + c.Argument("account") + (c.Flag("dry-run") ? " (dry run)" : ""));
            return Task.FromResult(0);
        }, "Sync an account").Build([]);

        var (code, output) = await Run(app, "list");
        Assert.Equal(0, code);
        foreach (var name in new[] { "about", "env", "down", "up", "key:generate", "config:cache", "route:list", "schedule:run", "make:controller", "queue:work", "cache:clear", "billing:sync" })
            Assert.Contains(" " + name + " ", output, StringComparison.Ordinal);

        (code, output) = await Run(app, "help", "billing:sync");
        Assert.Equal(0, code);
        Assert.Contains("Sync an account", output, StringComparison.Ordinal);
        Assert.Contains("billing:sync [options] [--] <account>", output, StringComparison.Ordinal);

        (code, output) = await Run(app, "billing:sync", "acme", "--dry-run");
        Assert.Equal(0, code);
        Assert.Equal("syncing acme (dry run)\n", output);

        Assert.Equal(0, await app.Artisan.CallAsync("billing:sync", [new("account", "zen")]));
        Assert.Equal("syncing zen\n", app.Artisan.Output());

        (code, output) = await Run(app, "billing:sync", "--help");
        Assert.Equal(0, code);
        Assert.Contains("billing:sync [options] [--] <account>", output, StringComparison.Ordinal);

        (code, output) = await Run(app, "--version");
        Assert.Equal(0, code);
        Assert.StartsWith("LaraNet ", output, StringComparison.Ordinal);

        (code, output) = await Run(app, "billing:sync", "acme", "--ansi");
        Assert.Equal(0, code);
        (code, output) = await Run(app, "env", "--ansi");
        Assert.Contains("\u001b[", output, StringComparison.Ordinal);
        (code, output) = await Run(app, "env", "--no-ansi");
        Assert.DoesNotContain("\u001b[", output, StringComparison.Ordinal);

        (code, output) = await Run(app, "billing:snyc");
        Assert.Equal(1, code);
        Assert.Contains("billing:sync", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_cache_keeps_every_value_type()
    {
        var items = new ConfigTree
        {
            ["app"] = new ConfigTree
            {
                ["int"] = 3, ["long"] = long.MaxValue, ["float"] = 1.5, ["whole_float"] = 2.0, ["true"] = true, ["null"] = null,
                ["text"] = "a/é\"", ["list"] = new List<object?> { 1, "two", null }, ["empty"] = new ConfigTree(),
            },
        };
        var config = new ConfigRepository(ConfigCache.Deserialize(ConfigCache.Serialize(items)));
        Assert.Equal(3L, config.Integer("app.int"));
        Assert.Equal(long.MaxValue, config.Integer("app.long"));
        Assert.Equal(1.5, config.Float("app.float"));
        Assert.Equal(2.0, config.Float("app.whole_float"));
        Assert.True(config.Boolean("app.true"));
        Assert.True(config.Has("app.null"));
        Assert.Null(config.Get("app.null"));
        Assert.Equal("a/é\"", config.String("app.text"));
        Assert.Equal([1L, "two", null], config.List("app.list"));
        Assert.Empty(config.Tree("app.empty"));

        // Values JSON cannot hold are refused, as Laravel's config:cache refuses closures.
        Assert.Contains("not serializable", Assert.Throws<InvalidOperationException>(() => ConfigCache.Serialize(new ConfigTree { ["app"] = new ConfigTree { ["callback"] = (Func<int>)(() => 1) } })).Message, StringComparison.Ordinal);
        Assert.Contains("not serializable", Assert.Throws<InvalidOperationException>(() => ConfigCache.Serialize(new ConfigTree { ["app"] = new ConfigTree { ["nan"] = double.NaN } })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_app_key_comes_from_the_configuration_and_survives_the_cache()
    {
        const string Key = "base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        const string Old = "base64:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=";
        WriteEnv(".env", $"APP_KEY={Key}\nAPP_PREVIOUS_KEYS={Old}\n");
        ApplicationBuilder WithKey() => Builder(new InMemoryEnvironmentStore()).WithServices(static s => s.AddAppKey());

        await using (var app = WithKey().Build([]))
        {
            var key = app.Services.GetRequiredService<AppKey>();
            Assert.Equal(Key, key.Current);
            Assert.Equal([Old], key.Previous);
            Assert.False(key.IsEphemeral);
            Assert.Equal(0, (await Run(app, "config:cache")).Code);
        }
        File.Delete(Path.Combine(_root, ".env"));
        await using (var app = WithKey().Build([]))
            Assert.Equal(Key, app.Services.GetRequiredService<AppKey>().Current);
    }
}
