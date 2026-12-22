using System.Text;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Pulse;
using LaraNet.Telescope;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Configuration;

/// <summary>The review round on <c>config/*.json</c>: upgrades from the old reference copies, ambiguous <c>*_ENABLED</c> values, link and message hardening.</summary>
[Collection("PulseM28")]
public sealed class ConfigReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laranet-config-review-" + Guid.NewGuid().ToString("N"));

    public ConfigReviewTests() => Directory.CreateDirectory(Path.Combine(_root, "config"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(_root, "config", file), text);

    private static InMemoryEnvironmentStore Store(params (string, string)[] values) => new(values.Select(v => new KeyValuePair<string, string>(v.Item1, v.Item2)));

    private ConfigRepository Boot(IEnvironmentStore? store = null)
        => ConfigurationBootstrapper.Bootstrap(new ApplicationPaths(_root), store ?? Store(), loadEnvironmentFile: false).Repository;

    // ----- 1. the old reference copies -----

    // The files the starter kit shipped before config/*.json was loaded (conditional lines chosen for the sqlite kit).
    private const string OldApp = """{ "name": "LaraNet", "env": "local", "debug": true, "url": "http://localhost:5000", "locale": "en", "fallback_locale": "en" }""";

    [Fact]
    public void The_old_kit_app_json_with_APP_ENV_production_stops_startup_and_names_the_file_and_the_fix()
    {
        Write("app.json", OldApp);
        var error = Assert.Throws<InvalidOperationException>(() => Boot(Store(("APP_ENV", "production"), ("APP_DEBUG", "false"))));
        Assert.Contains("config/app.json", error.Message);
        Assert.Contains("$env", error.Message);
        Assert.Contains("delete", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_old_kit_app_json_is_refused_even_when_the_environment_agrees_with_it_or_says_nothing()
    {
        Write("app.json", OldApp);
        Assert.Contains("leftover reference copy", Assert.Throws<InvalidOperationException>(() => Boot(Store(("APP_ENV", "local")))).Message);
        Assert.Contains("leftover reference copy", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
    }

    // The files exactly as the old kit shipped them (git show 7da7ca4^:src/LaraNet.Templates/content/laranet-vue/config/<name>.json).
    public static TheoryData<string, string> OldKitFiles => new()
    {
        { "auth", """{ "defaults": { "guard": "web", "passwords": "users" }, "passwords": { "users": { "provider": "users", "table": "password_reset_tokens", "expire": 60, "throttle": 60 } }, "password_timeout": 10800, "timebox_duration": 500 }""" },
        { "cache", """{ "default": "file", "stores": { "array": { "driver": "array" }, "file": { "driver": "file", "path": "storage/framework/cache/data" } } }""" },
        { "database", """{ "default": "sqlite", "connections": { "sqlite": { "driver": "sqlite", "database": "database/database.sqlite" }, "pgsql": { "driver": "pgsql", "host": "127.0.0.1", "port": 5432, "database": "laranet", "username": "postgres", "password": "" } } }""" },
        { "fortify", """{ "registration": true, "reset_passwords": true, "email_verification": true, "two_factor_authentication": { "enabled": true, "confirm": true, "confirm_password": true } }""" },
        { "mail", """{ "default": "log", "from": { "address": "hello@example.com", "name": "LaraNet" } }""" },
        { "queue", """{ "default": "database", "connections": { "sync": { "driver": "sync" }, "database": { "driver": "database", "table": "jobs", "queue": "default", "retry_after": 90 } } }""" },
        { "session", """{ "driver": "database", "lifetime": 120, "cookie": "laranet_session", "same_site": "lax", "lottery": [2, 100] }""" },
    };

    [Theory]
    [MemberData(nameof(OldKitFiles))]
    public void Every_other_old_kit_file_is_refused_too_not_loaded_with_its_stale_literals(string name, string json)
    {
        Write(name + ".json", json);
        var error = Assert.Throws<InvalidOperationException>(() => Boot());
        Assert.Contains($"config/{name}.json", error.Message);
        Assert.Contains("older starter kit", error.Message);
    }

    [Theory]
    [MemberData(nameof(OldKitFiles))]
    public void An_old_kit_file_is_recognised_by_its_contents_not_its_layout_but_a_changed_value_is_the_applications_own(string name, string json)
    {
        // Comments, key order and spacing do not matter: the same settings are still the old copy.
        var reordered = "// copied from the kit\n" + json.Replace(" ", "");
        Write(name + ".json", reordered);
        Assert.Contains("older starter kit", Assert.Throws<InvalidOperationException>(() => Boot()).Message);

        // One value changed or one key added: the application wrote this file, so it loads as written.
        var edited = json.Contains("\"lifetime\": 120") ? json.Replace("\"lifetime\": 120", "\"lifetime\": 121")
            : json.Contains("\"retry_after\": 90") ? json.Replace("\"retry_after\": 90", "\"retry_after\": 91")
            : json.Contains("\"table\": \"jobs\"") ? json.Replace("\"table\": \"jobs\"", "\"table\": \"my_jobs\"")
            : json.TrimEnd().TrimEnd('}') + ", \"extra\": 1 }";
        Write(name + ".json", edited);
        Assert.NotNull(Boot());
    }

    // Files an application writes itself in Laravel's shape, including values the old copies also held, are never "old copies".
    public static TheoryData<string, string> LaravelShapedFiles => new()
    {
        // docs/guide/sessions.md
        { "session", """{ "driver": "file", "lifetime": 120, "expire_on_close": false, "encrypt": false, "files": "storage/framework/sessions", "cookie": "laranet_session", "same_site": "lax" }""" },
        { "session", """{ "driver": "database", "lifetime": 120 }""" },
        { "queue", """{ "default": "database", "connections": { "sync": { "driver": "sync" }, "database": { "driver": "database", "connection": null, "table": "jobs", "queue": "default", "retry_after": 90, "after_commit": false } } }""" },
        { "database", """{ "default": "sqlite", "connections": { "sqlite": { "driver": "sqlite", "database": "database/app.sqlite", "foreign_keys": true } } }""" },
        { "database", """{ "default": "pgsql", "connections": { "pgsql": { "driver": "pgsql", "host": "db", "port": 5432, "database": "shop", "username": "shop", "password": "secret" } } }""" },
        { "cache", """{ "default": "array", "stores": { "array": { "driver": "array", "serialize": false } } }""" },
        { "mail", """{ "default": "log", "from": { "address": "hello@example.com", "name": "Shop" } }""" },
        { "auth", """{ "defaults": { "guard": "web", "passwords": "users" }, "password_timeout": { "$env": "AUTH_PASSWORD_TIMEOUT", "default": 10800 } }""" },
        { "fortify", """{ "registration": true, "reset_passwords": true, "email_verification": true }""" },
    };

    [Theory]
    [MemberData(nameof(LaravelShapedFiles))]
    public void Laravel_shaped_files_an_application_wrote_itself_load_even_in_production(string name, string json)
    {
        Write(name + ".json", json);
        Assert.NotNull(Boot(Store(("APP_ENV", "production"), ("AUTH_PASSWORD_TIMEOUT", "5"))));
    }

    [Fact]
    public void A_Laravel_default_auth_file_keeps_its_password_timeout_value()
    {
        Write("auth.json", """{ "password_timeout": { "$env": "AUTH_PASSWORD_TIMEOUT", "default": 10800 } }""");
        Assert.Equal(7, Convert.ToInt32(Boot(Store(("AUTH_PASSWORD_TIMEOUT", "7"))).Get("auth.password_timeout")));
    }

    // The old template rewrote 5000 in every file (--defaultPort), and people edited name and url: app.json is recognised by shape.
    public static TheoryData<string> OldAppVariants => new()
    {
        """{ "name": "LaraNet", "env": "local", "debug": true, "url": "http://localhost:8080", "locale": "en", "fallback_locale": "en" }""", // --defaultPort 8080
        """{ "name": "MyShop", "env": "local", "debug": true, "url": "http://localhost:5000", "locale": "en", "fallback_locale": "en" }""",
        """{ "name": "LaraNet", "env": "local", "debug": true, "url": "https://shop.test", "locale": "en", "fallback_locale": "en" }""",
        """{ "name": "LaraNet", "env": "local", "debug": true, "url": "http://localhost:5000", "locale": "en", "fallback_locale": "en", "timezone": "UTC" }""",
        """{ "name": "LaraNet", "env": "production", "debug": false, "url": "http://localhost:5000", "locale": "pt", "fallback_locale": "en" }""",
    };

    [Theory]
    [MemberData(nameof(OldAppVariants))]
    public void An_old_app_json_is_refused_by_shape_with_no_environment_variable_set_and_with_one(string json)
    {
        Write("app.json", json);
        Assert.Contains("older starter kit", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
        Assert.Contains("config/app.json", Assert.Throws<InvalidOperationException>(() => Boot(Store(("APP_ENV", "production")))).Message);
    }

    [Fact]
    public void A_hand_written_Laravel_shaped_app_json_that_reads_env_and_debug_from_the_environment_loads()
    {
        Write("app.json", """{ "name": "Shop", "env": {"$env": "APP_ENV", "default": "production"}, "debug": {"$env": "APP_DEBUG", "default": false}, "url": "https://shop.test", "locale": "en", "fallback_locale": "en", "timezone": "UTC" }""");
        var config = Boot(Store(("APP_ENV", "production")));
        Assert.Equal("production", config.Get("app.env"));
        Assert.Equal("Shop", config.Get("app.name"));
        // Without the variables the defaults apply: production, debug off.
        Assert.Equal("production", Boot().Get("app.env"));
        // Missing keys (no locale values written out) are the application's own file too.
        Write("app.json", """{ "name": "Shop", "timezone": "UTC" }""");
        Assert.Equal("Shop", Boot(Store(("APP_ENV", "production"))).Get("app.name"));
    }

    [Fact]
    public void The_current_kit_files_with_their_env_syntax_load()
    {
        Write("app.json", """{ "name": {"$env": "APP_NAME", "default": "LaraNet"}, "url": {"$env": "APP_URL", "default": "http://localhost:5000"}, "locale": {"$env": "APP_LOCALE", "default": "en"}, "fallback_locale": {"$env": "APP_FALLBACK_LOCALE", "default": "en"} }""");
        Write("session.json", """{ "driver": {"$env": "SESSION_DRIVER", "default": "database"}, "lifetime": {"$env": "SESSION_LIFETIME", "default": 120}, "cookie": "laranet_session", "same_site": "lax", "lottery": [2, 100] }""");
        Write("fortify.json", """{ "registration": true, "two_factor_authentication": { "enabled": true, "confirm": true, "confirm_password": true } }""");
        Write("database.json", """{ "default": {"$env": "DB_CONNECTION", "default": "sqlite"}, "connections": { "sqlite": { "url": {"$env": "DB_CONNECTION_STRING"}, "database": {"$env": "DB_DATABASE", "default": "database/database.sqlite"} } } }""");
        var config = Boot(Store(("APP_NAME", "Shop"), ("APP_ENV", "production")));
        Assert.Equal("Shop", config.Get("app.name"));
        Assert.Equal("production", config.Get("app.env"));
        Assert.Equal("database", config.Get("session.driver"));
    }

    [Fact]
    public void A_literal_env_that_differs_from_the_environment_stops_startup_and_one_that_agrees_does_not()
    {
        Write("app.json", """{ "env": "local" }""");
        var error = Assert.Throws<InvalidOperationException>(() => Boot(Store(("APP_ENV", "production"))));
        Assert.Contains("config/app.json", error.Message);
        Assert.Contains("APP_ENV", error.Message);
        // The host's own environment variables count when APP_ENV is not set.
        Assert.Throws<InvalidOperationException>(() => Boot(Store(("DOTNET_ENVIRONMENT", "Production"))));
        Assert.Throws<InvalidOperationException>(() => Boot(Store(("ASPNETCORE_ENVIRONMENT", "Production"))));

        Assert.Equal("local", Boot(Store(("APP_ENV", "LOCAL"))).Get("app.env"));
        Assert.Equal("local", Boot(Store()).Get("app.env"));
        Write("app.json", """{ "env": {"$env": "APP_ENV", "default": "production"} }""");
        Assert.Equal("production", Boot(Store(("APP_ENV", "production"))).Get("app.env"));
    }

    [Fact]
    public void A_literal_debug_that_differs_from_APP_DEBUG_stops_startup()
    {
        Write("app.json", """{ "debug": true }""");
        var error = Assert.Throws<InvalidOperationException>(() => Boot(Store(("APP_DEBUG", "false"))));
        Assert.Contains("APP_DEBUG", error.Message);
        Assert.True(Boot(Store(("APP_DEBUG", "true"))).Get("app.debug") is true);
        Assert.True(Boot(Store()).Get("app.debug") is true);
    }

    private Application Build(IEnvironmentStore store, params string[] args) => Application.Configure()
        .WithBasePath(_root)
        .WithEnvironmentStore(store)
        .Build(args);

    [Fact]
    public async Task The_console_refuses_every_command_including_about_and_the_server_does_not_build()
    {
        Write("app.json", OldApp);
        var store = Store(("APP_ENV", "production"), ("APP_DEBUG", "false"));
        await using (var app = Build(store, "about"))
        {
            var message = Assert.Single(app.ValidationErrors);
            Assert.Contains("config/app.json", message);
            Assert.Equal(1, await app.RunConsoleAsync(["about"]));
            // Nothing is reported as local or debug: the configuration that would say so never loaded.
            Assert.Equal("production", app.Services.GetRequiredService<ConfigurationState>().Environment);
            Assert.False(app.Services.GetRequiredService<ConfigRepository>().Has("app.debug"));
        }
        await using (var app = Build(store, "db:seed"))
            Assert.Equal(1, await app.RunConsoleAsync(["db:seed"]));
        Assert.Throws<InvalidOperationException>(() => Application.Configure().WithBasePath(_root).WithEnvironmentStore(store).Build());
    }

    // ----- 4. ambiguous negatives -----

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("no")]
    [InlineData("No")]
    [InlineData("disabled")]
    [InlineData("n")]
    [InlineData("f")]
    [InlineData(" false ")]
    [InlineData("false ")]
    [InlineData(" 0 ")]
    [InlineData("\"false\"")]
    public void An_ambiguous_negative_warns_that_it_is_on_and_in_production_keeps_the_feature_off(string value)
    {
        using var _ = Env.UseStore(Store(("PULSE_ENABLED", value), ("TELESCOPE_ENABLED", value)));
        var pulse = new PulseOptions();
        var telescope = new TelescopeOptions();

        var warning = pulse.EnabledNotice("local", null);
        Assert.NotNull(warning);
        Assert.False(warning.Error);
        Assert.Contains("ON", warning.Message);
        Assert.Contains("false or 0", warning.Message);
        Assert.True(pulse.ResolveEnabled("local"));
        Assert.True(telescope.ResolveEnabled("local"));
        Assert.True(telescope.ResolveEnabled("staging"));

        var error = pulse.EnabledNotice("production", null);
        Assert.NotNull(error);
        Assert.True(error.Error);
        Assert.Contains("stays OFF", error.Message);
        Assert.False(pulse.ResolveEnabled("production"));
        Assert.False(telescope.ResolveEnabled("production"));
        Assert.False(telescope.ResolveEnabled("Production"));
        Assert.True(telescope.EnabledNotice("production", null)!.Error);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("(false)")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("on")]
    public void A_clear_value_gives_no_notice_and_keeps_Laravels_answer_in_production(string value)
    {
        using var _ = Env.UseStore(Store(("PULSE_ENABLED", value)));
        var options = new PulseOptions();
        Assert.Null(options.EnabledNotice("production", null));
        var expected = value is "true" or "1" or "yes" or "on";
        Assert.Equal(expected, options.ResolveEnabled("production"));
    }

    [Fact]
    public void An_ambiguous_value_in_config_json_and_code_options_are_handled()
    {
        Write("pulse.json", """{ "enabled": {"$env": "PULSE_ENABLED", "default": null} }""");
        var config = Boot(Store(("PULSE_ENABLED", "off")));
        Assert.True(new PulseOptions().EnabledNotice("production", config)!.Error);
        Assert.False(new PulseOptions().ResolveEnabled("production", config));
        Assert.True(new PulseOptions().ResolveEnabled("local", config));
        // Code decides over everything and has nothing to warn about.
        Assert.True(new PulseOptions { Enabled = true }.ResolveEnabled("production", config));
        Assert.Null(new PulseOptions { Enabled = true }.EnabledNotice("production", config));
    }

    [Fact]
    public void The_notice_shows_in_startup_notices_and_in_about_for_both_packages()
    {
        using var _ = Env.UseStore(Store(("PULSE_ENABLED", "off"), ("TELESCOPE_ENABLED", "no")));
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("production"));
        services.AddSingleton(new ConfigRepository());
        services.AddLogging();
        services.AddPulse(o => o.ConnectionFactory = _ => throw new InvalidOperationException("never opened"));
        services.AddTelescope(o => o.ConnectionFactory = _ => throw new InvalidOperationException("never opened"));
        using var provider = services.BuildServiceProvider();

        var notices = StartupNotices.All(provider);
        Assert.Equal(2, notices.Count);
        Assert.All(notices, n => Assert.True(n.Error));
        Assert.Contains(notices, n => n.Message.StartsWith("PULSE_ENABLED", StringComparison.Ordinal));
        Assert.Contains(notices, n => n.Message.StartsWith("TELESCOPE_ENABLED", StringComparison.Ordinal));

        var about = provider.GetServices<LaraNet.Core.Cli.AboutSection>().ToDictionary(s => s.Section, s => s.Data(provider).ToDictionary(p => p.Key, p => p.Value));
        Assert.Equal("OFF", about["Pulse"]["Enabled"]);
        Assert.Contains("stays OFF", about["Pulse"]["Error"]);
        Assert.Equal("OFF", about["Telescope"]["Enabled"]);
        Assert.Contains("TELESCOPE_ENABLED", about["Telescope"]["Error"]);
    }

    [Fact]
    public void A_cached_null_decides_nothing_and_does_not_read_the_variable_again()
    {
        using var _ = Env.UseStore(Store(("PULSE_ENABLED", "1")));
        var tree = new ConfigTree { ["pulse"] = new ConfigTree { ["enabled"] = null } };
        var cached = new ConfigRepository(tree) { LoadedFromCache = true };
        var live = new ConfigRepository(tree);
        Assert.False(new PulseOptions().ResolveEnabled("production", cached));
        Assert.True(new PulseOptions().ResolveEnabled("local", cached));
        // Not cached, the variable is read (the file's null means "leave it to the variable").
        Assert.True(new PulseOptions().ResolveEnabled("production", live));
    }

    // ----- 6. links, 7. messages, 8. UTF-8 and numbers, 13. env objects -----

    [Fact]
    public void A_link_through_a_linked_subfolder_that_leaves_config_is_refused()
    {
        var outside = Directory.CreateTempSubdirectory("laranet-config-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.json"), """{ "stolen": 1 }""");
            Directory.CreateSymbolicLink(Path.Combine(_root, "config", "sub"), outside);
            File.CreateSymbolicLink(Path.Combine(_root, "config", "leak.json"), "sub/secret.json");
            var error = Assert.Throws<InvalidOperationException>(() => Boot());
            Assert.Contains("leak.json", error.Message);
            Assert.Contains("leaves the config folder", error.Message);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public void A_dangling_link_in_config_is_reported_by_file_name_without_the_absolute_path()
    {
        File.CreateSymbolicLink(Path.Combine(_root, "config", "gone.json"), "nowhere.json");
        var error = Assert.Throws<InvalidOperationException>(() => Boot());
        Assert.Contains("config/gone.json", error.Message);
        Assert.Contains("does not exist", error.Message);
        Assert.DoesNotContain(_root, error.Message);
    }

    [Fact]
    public void config_cache_says_when_the_cached_env_comes_from_a_literal_with_no_APP_ENV_set()
    {
        Write("app.json", """{ "env": "local", "debug": true }""");
        Boot(Store()); // makes this empty environment the one the notice reads
        var notice = LegacyConfigFiles.CacheNotice(new ApplicationPaths(_root));
        Assert.NotNull(notice);
        Assert.Contains("config/app.json", notice);
        Assert.Contains("APP_ENV", notice);
        Write("app.json", """{ "env": {"$env": "APP_ENV", "default": "production"}, "debug": {"$env": "APP_DEBUG", "default": false} }""");
        Assert.Null(LegacyConfigFiles.CacheNotice(new ApplicationPaths(_root)));
        File.Delete(Path.Combine(_root, "config", "app.json"));
        Assert.Null(LegacyConfigFiles.CacheNotice(new ApplicationPaths(_root)));
    }

    [Fact]
    public void The_Kubernetes_ConfigMap_layout_with_data_links_still_loads()
    {
        var config = Path.Combine(_root, "config");
        var stamp = Path.Combine(config, "..2026_01_01");
        Directory.CreateDirectory(stamp);
        File.WriteAllText(Path.Combine(stamp, "demo.json"), """{ "a": 7 }""");
        Directory.CreateSymbolicLink(Path.Combine(config, "..data"), "..2026_01_01");
        File.CreateSymbolicLink(Path.Combine(config, "demo.json"), "..data/demo.json");
        Assert.Equal(7, Convert.ToInt32(Boot().Get("demo.a")));
    }

    [Fact]
    public void A_linked_folder_that_stays_inside_config_is_followed()
    {
        var config = Path.Combine(_root, "config");
        Directory.CreateDirectory(Path.Combine(config, "real"));
        File.WriteAllText(Path.Combine(config, "real", "x.json"), """{ "a": 3 }""");
        Directory.CreateSymbolicLink(Path.Combine(config, "alias"), Path.Combine(config, "real"));
        File.CreateSymbolicLink(Path.Combine(config, "demo.json"), "alias/x.json");
        Assert.Equal(3, Convert.ToInt32(Boot().Get("demo.a")));
    }

    [Theory]
    [InlineData("{ \"password\": trhunter2SECRET }")]
    [InlineData("{ \"password\": nhunter2SECRET }")]
    [InlineData("{ \"password\": fhunter2SECRET }")]
    [InlineData("{ \"password\": tru }")]
    [InlineData("{ \"password\": hunter2SECRET }")]
    [InlineData("{ \"password\": \"hunter2SECRET\" \"x\": 1 }")]
    [InlineData("{ \"password\": \"hunter2SECRET\\q\" }")]
    [InlineData("{ \"hunter2SECRET\" }")]
    [InlineData("{ \"password\": [\"hunter2SECRET\" }")]
    public void An_error_never_quotes_more_than_a_short_fixed_token_of_the_file(string json)
    {
        Write("leak.json", json);
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("config/leak.json is not valid JSON at line 1", message);
        Assert.DoesNotContain("hunter2", message);
        Assert.DoesNotContain("SECRET", message);
    }

    [Fact]
    public void Invalid_UTF8_in_a_string_names_the_file()
    {
        File.WriteAllBytes(Path.Combine(_root, "config", "demo.json"), [.. "{ \"a\": \"x"u8.ToArray(), 0xC3, 0x28, .. "\" }"u8.ToArray()]);
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("config/demo.json", message);
        Assert.Contains("UTF-8", message);
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public void A_number_outside_the_range_of_a_double_is_refused_with_the_file_and_the_key(string number)
    {
        Write("demo.json", "{ \"a\": { \"b\": " + number + " } }");
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("config/demo.json", message);
        Assert.Contains("[a.b]", message);
    }

    [Theory]
    [InlineData("""{ "a": {"$env": "X", "$env": "Y"} }""")]
    [InlineData("""{ "a": {"$env": "X", "default": 1, "default": 2} }""")]
    public void A_repeated_env_or_default_inside_an_env_object_is_refused(string json)
    {
        Write("demo.json", json);
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("config/demo.json", message);
        Assert.Contains("twice", message);
    }

    // ----- unit -----

    [Fact]
    public void RealPath_resolves_every_component()
    {
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(Path.Combine(real, "inner"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), real);
        var resolved = RealPath.Resolve(Path.Combine(_root, "alias", "inner", "..", "inner", "new.txt"));
        Assert.Equal(Path.Combine(RealPath.Resolve(real), "inner", "new.txt"), resolved);
        Assert.True(RealPath.IsInside(_root, Path.Combine(_root, "alias", "inner")));
    }

    [Fact]
    public void Env_ambiguity_is_only_about_strings_that_the_cast_reads_as_true()
    {
        Assert.True(Env.IsAmbiguousNegative("off"));
        Assert.True(Env.IsAmbiguousNegative(" FALSE "));
        // env() already turned an unquoted false into the boolean; the string "false" is what a quoted one leaves.
        Assert.True(Env.IsAmbiguousNegative("false"));
        Assert.False(Env.IsAmbiguousNegative("0"));
        Assert.False(Env.IsAmbiguousNegative(false));
        Assert.False(Env.IsAmbiguousNegative(null));
        Assert.False(Env.IsAmbiguousNegative("true"));
        Assert.False(Env.IsAmbiguousNegative(Encoding.UTF8.GetString("yes"u8)));
    }
}
