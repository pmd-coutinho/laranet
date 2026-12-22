using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using LaraNet.Telescope;
using Xunit;

namespace LaraNet.Tests.Configuration;

/// <summary><c>config/*.json</c>: loading, the <c>$env</c> syntax, the merge order, the cache and the refusals.</summary>
public sealed class JsonConfigFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laranet-json-config-" + Guid.NewGuid().ToString("N"));

    public JsonConfigFilesTests() => Directory.CreateDirectory(Path.Combine(_root, "config"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(_root, "config", file), text);

    private ConfigRepository Boot(IEnvironmentStore? store = null, IEnumerable<(string Name, Func<ConfigTree> Define)>? files = null)
        => ConfigurationBootstrapper.Bootstrap(new ApplicationPaths(_root), store ?? new InMemoryEnvironmentStore(), extraFiles: files, loadEnvironmentFile: false).Repository;

    // ----- env syntax -----

    [Fact]
    public void An_env_reference_reads_the_variable_converted_like_env_and_falls_back_to_the_typed_default()
    {
        Write("demo.json", """{ "name": {"$env": "DEMO_NAME", "default": "fallback"}, "on": {"$env": "DEMO_ON", "default": true}, "port": {"$env": "DEMO_PORT", "default": 8080}, "none": {"$env": "DEMO_NONE"} }""");

        var unset = Boot();
        Assert.Equal("fallback", unset.Get("demo.name"));
        Assert.Equal(true, unset.Get("demo.on"));
        Assert.Equal(8080, Convert.ToInt32(unset.Get("demo.port")));
        Assert.Null(unset.Get("demo.none"));

        var set = Boot(new InMemoryEnvironmentStore([
            new("DEMO_NAME", "\"quoted\""), new("DEMO_ON", "(false)"), new("DEMO_PORT", "9090"), new("DEMO_NONE", "empty"),
        ]));
        Assert.Equal("quoted", set.Get("demo.name"));
        Assert.Equal(false, set.Get("demo.on"));
        Assert.Equal("9090", set.Get("demo.port"));   // env() gives strings, as in Laravel
        Assert.Equal("", set.Get("demo.none"));
    }

    [Theory]
    [InlineData("""{ "a": {"$env": "X", "other": 1} }""")]
    [InlineData("""{ "a": {"$env": 5} }""")]
    [InlineData("""{ "a": {"$env": "not a name"} }""")]
    [InlineData("""{ "a": {"$env": ""} }""")]
    [InlineData("""{ "$env": "X" }""")]
    public void A_malformed_env_reference_fails_startup_naming_the_file(string json)
    {
        Write("demo.json", json);
        var error = Assert.Throws<InvalidOperationException>(() => Boot());
        Assert.Contains("demo.json", error.Message);
    }

    // ----- format -----

    [Fact]
    public void Comments_trailing_commas_a_BOM_and_nesting_are_accepted()
    {
        File.WriteAllBytes(Path.Combine(_root, "config", "demo.json"),
            [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("// head\n{ /* c */ \"a\": { \"b\": [1, 2,], \"c\": 1.5, }, }")]);
        var config = Boot();
        Assert.Equal(1.5, config.Get("demo.a.c"));
        Assert.Equal(2, ((IEnumerable<object?>)config.Get("demo.a.b")!).Count());
    }

    [Fact]
    public void Invalid_JSON_fails_with_the_file_name_and_the_position()
    {
        Write("broken.json", "{\n  \"a\": 1,\n  \"b\": ]\n}");
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("config/broken.json", message);
        Assert.Contains("line 3", message);
        Assert.Matches(@"position \d+", message);
    }

    [Fact]
    public void An_oversized_file_is_refused_before_it_is_parsed()
    {
        Write("big.json", "{\"a\": \"" + new string('x', JsonConfigFiles.MaxFileBytes) + "\"}");
        var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
        Assert.Contains("big.json", message);
        Assert.Contains("larger", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Duplicate_keys_a_non_object_root_and_a_wrapped_file_are_refused()
    {
        Write("demo.json", """{ "a": 1, "a": 2 }""");
        Assert.Contains("demo.json", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
        Write("demo.json", "[1, 2]");
        Assert.Contains("demo.json", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
        Write("demo.json", """{ "demo": { "a": 1 } }""");
        Assert.Contains("demo.json", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
    }

    [Fact]
    public void Only_files_directly_in_config_are_read_and_a_bad_name_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config", "nested"));
        File.WriteAllText(Path.Combine(_root, "config", "nested", "deep.json"), """{ "a": 1 }""");
        Write("notes.txt", "not json");
        Write(".hidden.json", "not json either");
        Write("demo.json", """{ "a": 1 }""");
        var config = Boot();
        Assert.Equal(1, Convert.ToInt32(config.Get("demo.a")));
        Assert.Null(config.Get("deep.a"));
        Assert.Null(config.Get("nested.deep.a"));

        Write("..sneaky.x.json", "{}");
        File.Move(Path.Combine(_root, "config", "..sneaky.x.json"), Path.Combine(_root, "config", "a..b.json"));
        Assert.Throws<InvalidOperationException>(() => Boot());
    }

    [Fact]
    public void A_symbolic_link_that_leaves_the_config_folder_is_refused()
    {
        var outside = Path.Combine(Path.GetTempPath(), "laranet-json-outside-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(outside, """{ "secret": 1 }""");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "config", "stolen.json"), outside);
            var message = Assert.Throws<InvalidOperationException>(() => Boot()).Message;
            Assert.Contains("stolen.json", message);
            Assert.Contains("symbolic link", message);
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public void A_config_folder_that_is_a_link_leaving_the_base_path_is_refused()
    {
        var outside = Path.Combine(Path.GetTempPath(), "laranet-json-outdir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "demo.json"), """{ "a": 1 }""");
        try
        {
            Directory.Delete(Path.Combine(_root, "config"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "config"), outside);
            Assert.Contains("symbolic link", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public void An_error_never_prints_the_value_of_a_secret()
    {
        Write("demo.json", "{ \"password\": \"hunter2-secret\" \"oops\": 1 }");
        Assert.DoesNotContain("hunter2-secret", Assert.Throws<InvalidOperationException>(() => Boot()).Message);
    }

    // ----- merge order and the cache -----

    private sealed class DemoFile : IConfigFile
    {
        public static string Name => "demo";
        public static ConfigTree Define() => new()
        {
            ["a"] = "class", ["b"] = "class", ["nested"] = new ConfigTree { ["x"] = "class", ["y"] = "class" },
        };
    }

    [Fact]
    public void JSON_wins_over_an_IConfigFile_class_key_by_key_and_leaves_the_rest()
    {
        Write("demo.json", """{ "b": "json", "c": "json", "nested": { "y": "json" } }""");
        var config = Boot(files: [(DemoFile.Name, DemoFile.Define)]);
        Assert.Equal("class", config.Get("demo.a"));
        Assert.Equal("json", config.Get("demo.b"));
        Assert.Equal("json", config.Get("demo.c"));
        Assert.Equal("class", config.Get("demo.nested.x"));
        Assert.Equal("json", config.Get("demo.nested.y"));
    }

    [Fact]
    public void A_null_in_JSON_replaces_the_class_value_and_a_list_replaces_wholesale()
    {
        Write("demo.json", """{ "a": null, "nested": { "x": [1] } }""");
        var config = Boot(files: [(DemoFile.Name, DemoFile.Define)]);
        Assert.True(config.Has("demo.a"));
        Assert.Null(config.Get("demo.a"));
        Assert.Single((IEnumerable<object?>)config.Get("demo.nested.x")!);
    }

    [Fact]
    public void Code_options_win_over_JSON()
    {
        Write("pulse.json", """{ "path": "from-json", "ingest": { "buffer": 111 } }""");
        var config = Boot();
        var options = new PulseOptions();
        options.ApplyConfig(config);
        Assert.Equal("from-json", options.Path);
        Assert.Equal(111, options.IngestBuffer);
        // The AddPulse(configure) callback runs after ApplyConfig, so a value set there overrides the file.
        options.Path = "from-code";
        Assert.Equal("from-code", options.Path);
        Write("pulse.json", """{ "enabled": false }""");
        Assert.True(new PulseOptions { Enabled = true }.ResolveEnabled("local", Boot()));
    }

    [Fact]
    public void The_cache_holds_the_JSON_values_and_wins_over_the_files_afterwards()
    {
        Write("demo.json", """{ "a": {"$env": "DEMO_A", "default": "one"} }""");
        var paths = new ApplicationPaths(_root);
        var first = ConfigurationBootstrapper.Bootstrap(paths, new InMemoryEnvironmentStore([new("DEMO_A", "cached")]), loadEnvironmentFile: false).Repository;
        ConfigCache.Write(paths.CachedConfigPath, first.All());

        Write("demo.json", """{ "a": "edited after caching" }""");
        var (cached, state) = ConfigurationBootstrapper.Bootstrap(paths, new InMemoryEnvironmentStore(), loadEnvironmentFile: false);
        Assert.True(state.LoadedFromCache);
        Assert.Equal("cached", cached.Get("demo.a"));
        // A cache with an unreadable JSON file next to it still loads: the files are not read.
        Write("demo.json", "{ broken");
        Assert.Equal("cached", ConfigurationBootstrapper.Bootstrap(paths, new InMemoryEnvironmentStore(), loadEnvironmentFile: false).Repository.Get("demo.a"));
    }

    // ----- behaviour -----

    [Fact]
    public void Pulse_enabled_false_in_JSON_turns_Pulse_off_and_a_null_leaves_it_to_the_variable()
    {
        Write("pulse.json", """{ "enabled": false }""");
        Assert.False(new PulseOptions().ResolveEnabled("local", Boot()));

        Write("pulse.json", """{ "enabled": {"$env": "PULSE_ENABLED", "default": null} }""");
        Assert.True(new PulseOptions().ResolveEnabled("local", Boot()));
        Assert.False(new PulseOptions().ResolveEnabled("production", Boot()));
        Assert.True(new PulseOptions().ResolveEnabled("production", Boot(new InMemoryEnvironmentStore([new("PULSE_ENABLED", "1")]))));
        Assert.False(new PulseOptions().ResolveEnabled("local", Boot(new InMemoryEnvironmentStore([new("PULSE_ENABLED", "false")]))));
    }

    [Fact]
    public void Pulse_recorder_toggles_and_sample_rates_come_from_JSON()
    {
        Write("pulse.json", """{ "recorders": { "slow_queries": { "enabled": false, "threshold": 42 }, "exceptions": { "sample_rate": 0.25 } } }""");
        var options = new PulseOptions();
        options.ApplyConfig(Boot());
        Assert.False(options.Recorders.SlowQueries.Enabled);
        Assert.Equal(42, options.Recorders.SlowQueries.ThresholdMs);
        Assert.Equal(0.25, options.Recorders.Exceptions.SampleRate);
        Assert.True(options.Recorders.SlowRequests.Enabled);
    }

    [Fact]
    public void A_Telescope_watcher_toggle_in_JSON_changes_the_options()
    {
        Write("telescope.json", """{ "path": "spy", "watchers": { "query": { "enabled": false, "slow_ms": 7 }, "mail": false, "model": { "enabled": true, "hydrations": true } } }""");
        var options = new TelescopeOptions();
        Assert.True(options.Watchers.Query.Enabled);
        options.ApplyConfig(Boot());
        Assert.Equal("spy", options.Path);
        Assert.False(options.Watchers.Query.Enabled);
        Assert.Equal(7, options.Watchers.Query.SlowMs);
        Assert.False(options.Watchers.Mail);
        Assert.True(options.Watchers.Model.Hydrations);
        Assert.True(options.Watchers.Cache.Enabled);
    }

    [Theory]
    [MemberData(nameof(PhpEnabledMatrix.Rows), MemberType = typeof(PhpEnabledMatrix))]
    public void TELESCOPE_ENABLED_is_what_PHP_makes_of_env_in_every_environment(string value, bool expected)
    {
        var store = new InMemoryEnvironmentStore([new("TELESCOPE_ENABLED", value)]);
        using var _ = Env.UseStore(store);
        foreach (var environment in new[] { "local", "testing", "production", "staging" })
            Assert.Equal(PhpEnabledMatrix.Expected(value, expected, environment), new TelescopeOptions().ResolveEnabled(environment));
        Write("telescope.json", """{ "enabled": {"$env": "TELESCOPE_ENABLED", "default": null} }""");
        Assert.Equal(PhpEnabledMatrix.Expected(value, expected, "production"), new TelescopeOptions().ResolveEnabled("production", Boot(store)));
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("production", false)]
    [InlineData("staging", false)]
    public void Unset_TELESCOPE_ENABLED_keeps_the_environment_default(string environment, bool expected)
    {
        using var _ = Env.UseStore(new InMemoryEnvironmentStore());
        Assert.Equal(expected, new TelescopeOptions().ResolveEnabled(environment));
        Assert.Equal(expected, new TelescopeOptions { Enabled = null }.ResolveEnabled(environment));
    }
}
