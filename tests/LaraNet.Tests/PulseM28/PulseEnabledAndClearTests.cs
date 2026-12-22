using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using LaraNet.Tests.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PulseService = LaraNet.Pulse.Pulse;

namespace LaraNet.Tests.PulseM28;

/// <summary>
/// <c>PULSE_ENABLED</c> is what PHP makes of <c>env('PULSE_ENABLED', true)</c> (a configured value decides first);
/// <c>pulse:clear</c> and <c>pulse:purge</c> confirm in production like Laravel Pulse's <c>ConfirmableTrait</c>.
/// </summary>
[Collection("PulseM28")]
public sealed class PulseEnabledAndClearTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"laranet_pulse_clear_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_db); } catch { }
    }

    /// <summary>Laravel: <c>'enabled' =&gt; env('PULSE_ENABLED', true)</c>, then PHP's <c>(bool)</c>, in every environment (PHP's own results).</summary>
    [Theory]
    [MemberData(nameof(PhpEnabledMatrix.Rows), MemberType = typeof(PhpEnabledMatrix))]
    public void PULSE_ENABLED_is_what_PHP_makes_of_env_in_every_environment(string value, bool expected)
    {
        using var _ = Env.UseStore(Store(value));
        foreach (var environment in new[] { "local", "testing", "production", "staging" })
            Assert.Equal(PhpEnabledMatrix.Expected(value, expected, environment), new PulseOptions().ResolveEnabled(environment));
        // Through the new config path too: config/pulse.json's {"$env": "PULSE_ENABLED", "default": null}.
        var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
        {
            ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = Env.Get("PULSE_ENABLED") }),
        }));
        Assert.Equal(PhpEnabledMatrix.Expected(value, expected, "production"), new PulseOptions().ResolveEnabled("production", config));
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("testing", true)]
    [InlineData("production", false)]
    [InlineData("Production", false)]
    public void Unset_PULSE_ENABLED_keeps_the_environment_default_off_in_production(string environment, bool expected)
    {
        using var _ = Env.UseStore(Store(null));
        Assert.Equal(expected, new PulseOptions().ResolveEnabled(environment));
        var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
        {
            ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = null }),
        }));
        Assert.Equal(expected, new PulseOptions().ResolveEnabled(environment, config));
    }

    [Theory]
    // A configuration value decides, as in Laravel where a literal 'enabled' => false ignores PULSE_ENABLED; a null one does not.
    [InlineData("true", false, false)]
    [InlineData("false", true, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public void A_configured_value_decides_before_the_variable(string? value, bool configured, bool expected)
    {
        using var _ = Env.UseStore(Store(value));
        var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
        {
            ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = configured }),
        }));
        Assert.Equal(expected, new PulseOptions().ResolveEnabled("production", config));
        Assert.Equal(expected, new PulseOptions().ResolveEnabled("local", config));
    }

    [Fact]
    public void A_null_configured_value_leaves_it_to_the_variable_and_code_wins_over_both()
    {
        using var _ = Env.UseStore(Store("0"));
        var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
        {
            ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = null }),
        }));
        Assert.False(new PulseOptions().ResolveEnabled("local", config));
        Assert.True(new PulseOptions { Enabled = true }.ResolveEnabled("local", config));
        Assert.False(new PulseOptions { Enabled = false }.ResolveEnabled("local", new ConfigRepository()));
    }

    [Fact]
    public void A_config_string_is_cast_like_PHP_casts_it()
    {
        using var _ = Env.UseStore(Store(null));
        // "off" and "no" are on under the cast; in production LaraNet keeps them off (and says so), see EnabledNotice.
        foreach (var (configured, expected) in new[] { ("on", true), ("yes", true), ("off", false), ("no", false), ("", false), ("0", false) })
        {
            var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
            {
                ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = configured }),
            }));
            Assert.Equal(expected, new PulseOptions().ResolveEnabled("production", config));
            Assert.Equal(expected || configured is "off" or "no", new PulseOptions().ResolveEnabled("local", config));
        }
    }

    [Theory]
    [InlineData("pulse:clear")]
    [InlineData("pulse:purge")]
    public async Task Clear_in_production_needs_force(string command)
    {
        await using var sp = PulseApp("production");
        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
        var pulse = sp.GetRequiredService<PulseService>();
        Assert.Equal(0, await artisan.CallAsync("pulse:check --once"));
        Assert.NotEmpty(await pulse.Storage.ValuesAsync("system"));

        // Non-interactive, the confirmation answers no: nothing is deleted and the command fails.
        Assert.Equal(1, await artisan.CallAsync(command));
        Assert.NotEmpty(await pulse.Storage.ValuesAsync("system"));

        Assert.Equal(0, await artisan.CallAsync(command + " --force"));
        Assert.Empty(await pulse.Storage.ValuesAsync("system"));
    }

    [Fact]
    public async Task Clear_outside_production_does_not_ask()
    {
        await using var sp = PulseApp("local");
        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
        var pulse = sp.GetRequiredService<PulseService>();
        Assert.Equal(0, await artisan.CallAsync("pulse:check --once"));
        Assert.Equal(0, await artisan.CallAsync("pulse:clear"));
        Assert.Empty(await pulse.Storage.ValuesAsync("system"));
    }

    private static InMemoryEnvironmentStore Store(string? pulseEnabled)
        => new(pulseEnabled is null ? [] : [new KeyValuePair<string, string>("PULSE_ENABLED", pulseEnabled)]);

    private ServiceProvider PulseApp(string environment)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment(environment));
        services.AddSingleton<ICacheStore>(new ArrayStore());
        services.AddPulse(o =>
        {
            o.Enabled = true;
            o.ConnectionFactory = _ =>
            {
                var c = new SqliteConnection($"Data Source={_db}");
                c.Open();
                return c;
            };
        });
        return services.BuildServiceProvider();
    }
}
