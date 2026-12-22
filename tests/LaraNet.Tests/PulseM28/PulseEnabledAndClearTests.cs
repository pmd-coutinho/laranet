using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PulseService = LaraNet.Pulse.Pulse;

namespace LaraNet.Tests.PulseM28;

/// <summary>
/// <c>PULSE_ENABLED</c> reads like Laravel's <c>env()</c> booleans and, once set, decides before the config value;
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

    [Theory]
    // Switched on, whatever the environment.
    [InlineData("true", "production", true)]
    [InlineData("TRUE", "production", true)]
    [InlineData("(true)", "production", true)]
    [InlineData("1", "production", true)]
    [InlineData("on", "production", true)]
    [InlineData("On", "production", true)]
    [InlineData("yes", "production", true)]
    [InlineData(" YES ", "production", true)]
    // Switched off, whatever the environment.
    [InlineData("false", "local", false)]
    [InlineData("False", "local", false)]
    [InlineData("(false)", "local", false)]
    [InlineData("0", "local", false)]
    [InlineData("off", "local", false)]
    [InlineData("OFF", "local", false)]
    [InlineData("no", "local", false)]
    [InlineData("", "local", false)]
    [InlineData("empty", "local", false)]
    [InlineData("anything-else", "local", false)]
    // Unset (null reads as unset, as in Laravel): on, except in production.
    [InlineData(null, "local", true)]
    [InlineData(null, "testing", true)]
    [InlineData(null, "production", false)]
    [InlineData(null, "Production", false)]
    [InlineData("null", "local", true)]
    [InlineData("null", "production", false)]
    public void PULSE_ENABLED_reads_like_Laravel_env_booleans(string? value, string environment, bool expected)
    {
        using var _ = Env.UseStore(Store(value));
        Assert.Equal(expected, new PulseOptions().ResolveEnabled(environment));
    }

    [Theory]
    // Unlike Laravel, where a literal 'enabled' => false ignores PULSE_ENABLED, the variable beats any config value.
    [InlineData("true", false, true)]
    [InlineData("on", false, true)]
    [InlineData("false", true, false)]
    [InlineData("off", true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public void PULSE_ENABLED_beats_the_config_value(string? value, bool configured, bool expected)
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
    public void A_config_string_reads_like_the_variable()
    {
        using var _ = Env.UseStore(Store(null));
        foreach (var (configured, expected) in new[] { ("on", true), ("yes", true), ("off", false), ("no", false) })
        {
            var config = new ConfigRepository(new ConfigTree(new Dictionary<string, object?>
            {
                ["pulse"] = new ConfigTree(new Dictionary<string, object?> { ["enabled"] = configured }),
            }));
            Assert.Equal(expected, new PulseOptions().ResolveEnabled("production", config));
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
