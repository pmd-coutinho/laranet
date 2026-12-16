using LaraNet.Core.Queue;
using Npgsql;

namespace LaraNet.Queue.WorkerHost;

/// <summary>
/// Records each run (key, process id, attempt), waits, then applies its effect once: the effect is idempotent
/// (INSERT ... ON CONFLICT DO NOTHING), so running it again after a crash leaves one effect (at-least-once delivery).
/// </summary>
public sealed class EffectJob(string key, int milliseconds) : Job, IShouldQueue
{
    public string Key { get; } = key;

    public int Milliseconds { get; } = milliseconds;

    public override int? Tries => 5;

    public async Task Handle(NpgsqlDataSource db, CancellationToken ct)
    {
        long run;
        await using (var start = db.CreateCommand("INSERT INTO job_runs (key, pid, attempt) VALUES ($1, $2, $3) RETURNING id"))
        {
            start.Parameters.Add(new NpgsqlParameter { Value = Key });
            start.Parameters.Add(new NpgsqlParameter { Value = Environment.ProcessId });
            start.Parameters.Add(new NpgsqlParameter { Value = Attempts() });
            run = (long)(await start.ExecuteScalarAsync(ct))!;
        }
        if (Milliseconds > 0)
            await Task.Delay(Milliseconds, ct);
        await using (var effect = db.CreateCommand("INSERT INTO job_effects (key) VALUES ($1) ON CONFLICT (key) DO UPDATE SET applied = job_effects.applied"))
        {
            effect.Parameters.Add(new NpgsqlParameter { Value = Key });
            await effect.ExecuteNonQueryAsync(ct);
        }
        await using var done = db.CreateCommand("UPDATE job_runs SET finished = true WHERE id = $1");
        done.Parameters.Add(new NpgsqlParameter { Value = run });
        await done.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>Hangs without looking at its token: only the worker's timeout, which ends the process, stops it.</summary>
public sealed class StuckJob(string key) : Job, IShouldQueue
{
    public string Key { get; } = key;

    public override int? Tries => 2;

    public override int? Timeout => 1;

    public async Task Handle(NpgsqlDataSource db)
    {
        await using (var start = db.CreateCommand("INSERT INTO job_runs (key, pid, attempt) VALUES ($1, $2, $3)"))
        {
            start.Parameters.Add(new NpgsqlParameter { Value = Key });
            start.Parameters.Add(new NpgsqlParameter { Value = Environment.ProcessId });
            start.Parameters.Add(new NpgsqlParameter { Value = Attempts() });
            await start.ExecuteNonQueryAsync();
        }
        Thread.Sleep(System.Threading.Timeout.Infinite);
    }
}

/// <summary>Always throws: after its tries it is in failed_jobs.</summary>
public sealed class PoisonJob(string key) : Job, IShouldQueue
{
    public string Key { get; } = key;

    public override int? Tries => 3;

    public void Handle() => throw new InvalidOperationException("poison " + Key);
}

/// <summary>
/// Throws on its only try. Its Failed method records each call in job_runs (attempt 0), so a test can count how
/// often the failure side effects ran.
/// </summary>
public sealed class FatalJob(string key) : Job, IShouldQueue
{
    public string Key { get; } = key;

    public override int? Tries => 1;

    public void Handle() => throw new InvalidOperationException("fatal " + Key);

    public async Task Failed(Exception exception, Npgsql.NpgsqlDataSource db)
    {
        await using var command = db.CreateCommand("INSERT INTO job_runs (key, pid, attempt, finished) VALUES ($1, $2, 0, true)");
        command.Parameters.AddWithValue("failed:" + Key);
        command.Parameters.AddWithValue(Environment.ProcessId);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// A failed_jobs store that kills its own process (SIGKILL) right after storing a failed job, before the worker
/// deletes it from the jobs table: the crash between the two steps of the store-then-delete order. Being another
/// type than DatabaseFailedJobProvider, it also makes the database driver take that order instead of its
/// one-statement delete and insert.
/// </summary>
public sealed class KillAfterStoreFailer(IFailedJobProvider inner) : IFailedJobProvider
{
    public async ValueTask<string?> LogAsync(string connection, string queue, string payload, Exception exception, CancellationToken ct = default)
    {
        var id = await inner.LogAsync(connection, queue, payload, exception, ct);
        Console.WriteLine("stored " + id + ", killing myself before the delete");
        Console.Out.Flush();
        System.Diagnostics.Process.GetCurrentProcess().Kill();
        await Task.Delay(Timeout.Infinite, ct);
        return id;
    }

    public ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default) => inner.IdsAsync(queue, ct);

    public ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default) => inner.AllAsync(ct);

    public ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default) => inner.FindAsync(id, ct);

    public ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default) => inner.ForgetAsync(id, ct);

    public ValueTask FlushAsync(int? hours = null, CancellationToken ct = default) => inner.FlushAsync(hours, ct);

    public ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default) => inner.PruneAsync(before, ct);

    public ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default) => inner.CountAsync(connection, queue, ct);
}
