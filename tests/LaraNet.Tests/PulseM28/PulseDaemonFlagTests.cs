using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.PulseM28;

/// <summary>
/// <c>pulse:work</c> and <c>pulse:check</c> are daemons: <c>--stop-when-empty</c> and <c>--once</c> make them stop, and
/// only when given on the command line. <c>Command.HasOption</c> (Laravel's <c>hasOption</c>) is true whenever the
/// option is defined, so reading the flags with it made both daemons exit after one pass.
/// </summary>
[Collection("PulseM28")]
public sealed class PulseDaemonFlagTests : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly string _db = Path.Combine(Path.GetTempPath(), $"laranet_pulse_daemon_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_db); } catch { }
    }

    [Theory]
    [InlineData("pulse:work")]
    [InlineData("pulse:check")]
    public async Task Without_the_flag_the_daemon_runs_until_cancelled(string command)
    {
        await using var sp = App();
        using var cts = new CancellationTokenSource();
        var run = Artisan(sp).CallAsync(command, cancellationToken: cts.Token);

        await Task.Delay(Settle);
        Assert.False(run.IsCompleted, $"{command} exited on its own without a stop flag.");

        await cts.CancelAsync();
        Assert.Equal(0, await run.WaitAsync(Deadline));
    }

    [Theory]
    [InlineData("pulse:work")]
    [InlineData("pulse:check")]
    public async Task Without_the_flag_the_daemon_exits_on_a_restart_signal(string command)
    {
        await using var sp = App();
        var artisan = Artisan(sp);
        using var cts = new CancellationTokenSource(Deadline);
        var run = artisan.CallAsync(command, cancellationToken: cts.Token);

        await Task.Delay(Settle);
        Assert.False(run.IsCompleted, $"{command} exited on its own without a stop flag.");

        Assert.Equal(0, await Artisan(sp).CallAsync("pulse:restart"));
        // pulse:check sleeps 5 s between checks, then reads the restart signal.
        Assert.Equal(0, await run.WaitAsync(Deadline));
        Assert.False(cts.IsCancellationRequested, $"{command} only stopped at the test deadline, not on the restart signal.");
    }

    [Fact]
    public async Task Work_with_stop_when_empty_digests_the_stream_and_stops()
    {
        await using var sp = App();
        var pulse = sp.GetRequiredService<LaraNet.Pulse.Pulse>();
        pulse.Record("custom_metric", "checkout", 1, aggregates: PulseAggregate.Count);
        await pulse.FlushAsync();

        using var cts = new CancellationTokenSource(Deadline);
        Assert.Equal(0, await Artisan(sp).CallAsync("pulse:work --stop-when-empty", cancellationToken: cts.Token));
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task Check_with_once_records_one_snapshot_and_stops()
    {
        await using var sp = App();
        using var cts = new CancellationTokenSource(Deadline);
        Assert.Equal(0, await Artisan(sp).CallAsync("pulse:check --once", cancellationToken: cts.Token));
        Assert.False(cts.IsCancellationRequested);
        Assert.NotEmpty(await sp.GetRequiredService<LaraNet.Pulse.Pulse>().Storage.ValuesAsync("system"));
    }

    private static Artisan Artisan(IServiceProvider sp) => new(sp, sp.GetServices<CommandDescriptor>());

    private ServiceProvider App()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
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
