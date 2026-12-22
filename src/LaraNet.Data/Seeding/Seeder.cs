using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Seeding;

/// <summary>
/// Laravel's database seeder (<c>Illuminate\Database\Seeder</c>): <see cref="RunAsync"/> fills the database, usually
/// with factories, and <see cref="CallAsync{TSeeder}"/> runs other seeders. Run one with
/// <c>await Seeder.RunAsync&lt;DatabaseSeeder&gt;(app.Services)</c> (Laravel's <c>db:seed</c> and a test's
/// <c>$this-&gt;seed()</c>): every seeder of that run shares one service scope, so one <c>DbContext</c>.
/// </summary>
public abstract class Seeder
{
    private SeedRun? _run;

    /// <summary>The services of the run's scope: resolve the <c>DbContext</c> and anything else the seeder needs.</summary>
    protected IServiceProvider Services => _run?.Services ?? throw new InvalidOperationException("A seeder's services are available only while it runs: start it with Seeder.RunAsync<T>(services).");

    /// <summary>
    /// Tells the operator something about this run. <c>db:seed</c> prints it as a warning after the seeder's task line (a logger's
    /// output may reach no console), so a seeder that skips work on purpose can say so. Ignored when nothing collects notices.
    /// </summary>
    protected void Notice(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        Services.GetService<SeedNotices>()?.Add(message);
    }

    /// <summary>Fills the database (Laravel's <c>run()</c>).</summary>
    public abstract Task RunAsync(CancellationToken ct);

    /// <summary>The run's <typeparamref name="TContext"/>, resolved from its scope.</summary>
    protected TContext Db<TContext>() where TContext : DbContext => Services.GetRequiredService<TContext>();

    /// <summary>Runs another seeder in this run (Laravel's <c>$this-&gt;call()</c>).</summary>
    protected Task CallAsync<TSeeder>(CancellationToken ct = default) where TSeeder : Seeder, new()
        => RunIn<TSeeder>(_run ?? throw new InvalidOperationException("CallAsync works only while a seeder runs."), once: false, ct);

    /// <summary>Runs another seeder unless it already ran in this run (Laravel's <c>callOnce()</c>).</summary>
    protected Task CallOnceAsync<TSeeder>(CancellationToken ct = default) where TSeeder : Seeder, new()
        => RunIn<TSeeder>(_run ?? throw new InvalidOperationException("CallOnceAsync works only while a seeder runs."), once: true, ct);

    /// <summary>
    /// Runs <typeparamref name="TSeeder"/> and the seeders it calls in a new scope of <paramref name="services"/>.
    /// Returns the seeders that ran, in order.
    /// </summary>
    public static async Task<IReadOnlyList<Type>> RunAsync<TSeeder>(IServiceProvider services, CancellationToken ct = default)
        where TSeeder : Seeder, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        await using var scope = services.CreateAsyncScope();
        var run = new SeedRun(scope.ServiceProvider);
        await RunIn<TSeeder>(run, once: false, ct).ConfigureAwait(false);
        return run.Ran;
    }

    private static async Task RunIn<TSeeder>(SeedRun run, bool once, CancellationToken ct) where TSeeder : Seeder, new()
    {
        if (once && run.Ran.Contains(typeof(TSeeder)))
            return;
        var seeder = new TSeeder { _run = run };
        run.Ran.Add(typeof(TSeeder));
        await seeder.RunAsync(ct).ConfigureAwait(false);
    }

    private sealed class SeedRun(IServiceProvider services)
    {
        public IServiceProvider Services { get; } = services;
        public List<Type> Ran { get; } = [];
    }
}

/// <summary>The notes seeders leave with <c>Seeder.Notice</c> during one <c>db:seed</c> run; the command prints them.</summary>
public sealed class SeedNotices
{
    private readonly List<string> _messages = [];

    internal void Add(string message)
    {
        lock (_messages)
            _messages.Add(message);
    }

    internal string[] Take()
    {
        lock (_messages)
        {
            var result = _messages.ToArray();
            _messages.Clear();
            return result;
        }
    }
}
