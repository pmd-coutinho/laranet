using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Publishing.Data;

public sealed class DbDiagnosticsTracker : IDisposable
{
    private const string Duration = "db.client.operation.duration";
    private const string Pending = "db.client.connection.npgsql.pending_requests";
    private const string Timeouts = "db.client.connection.npgsql.timeouts";
    private const string Connections = "db.client.connection.count";

    private readonly MeterListener _listener = new();
    private readonly int _maxPoolSize;
    private readonly bool _enabled;
    private readonly Lock _queueLock = new();
    private long _lastQueueChange;
    private long _totalWaitTicks;
    private long _poolWaits;
    private long _pendingRequests;
    private long _commandsExecuted;
    private long _totalCommandDurationNs;
    private long _connectionTimeouts;
    private long _activeConnections;
    private long _idleConnections;

    // Optional benchmark trace of individual command durations (LARANET_DB_COMMAND_TRACE=<capacity>).
    // Preallocated at startup so recording a command never allocates. Npgsql reports one duration per
    // command at completion; COMMIT issued through DbTransaction is not reported as a command.
    private readonly long[]? _traceEnd;
    private readonly long[]? _traceDurationNs;
    private long _traceCount;

    internal string PoolName { get; } = $"publishing-{Guid.NewGuid():N}";

    public DbDiagnosticsTracker(bool enabled, int maxPoolSize)
    {
        _enabled = enabled;
        _maxPoolSize = maxPoolSize;
        if (!enabled) return;

        if (int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_COMMAND_TRACE"), out var capacity) && capacity > 0)
        {
            _traceEnd = GC.AllocateUninitializedArray<long>(capacity);
            _traceDurationNs = GC.AllocateUninitializedArray<long>(capacity);
        }

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" &&
                instrument.Name is Duration or Pending or Timeouts or Connections)
                listener.EnableMeasurementEvents(instrument);
        };

        _listener.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
        {
            if (instrument.Name != Duration || !OwnsPool(tags)) return;
            Interlocked.Increment(ref _commandsExecuted);
            Interlocked.Add(ref _totalCommandDurationNs, (long)(seconds * 1_000_000_000.0));
            if (_traceEnd is not null)
            {
                var slot = Interlocked.Increment(ref _traceCount) - 1;
                if (slot < _traceEnd.Length)
                {
                    _traceEnd[slot] = Stopwatch.GetTimestamp();
                    _traceDurationNs![slot] = (long)(seconds * 1_000_000_000.0);
                }
            }
        });
        _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => RecordCount(i.Name, value, tags));
        _listener.SetMeasurementEventCallback<int>((i, value, tags, _) => RecordCount(i.Name, value, tags));
        _listener.Start();
    }

    private bool OwnsPool(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
            if (tag.Key == "db.client.connection.pool.name")
                return tag.Value is string name && name == PoolName;
        return false;
    }

    private void RecordCount(string name, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (!OwnsPool(tags)) return;

        switch (name)
        {
            case Pending:
                // Npgsql 10 emits +1 on enqueue and -1 on departure, including cancellation.
                // Integrate queue depth over time to count overlapping waits independently.
                lock (_queueLock)
                {
                    AccumulateWait();
                    _pendingRequests += value;
                    if (value > 0) _poolWaits += value;
                }
                break;
            case Timeouts:
                Interlocked.Add(ref _connectionTimeouts, value);
                break;
            case Connections:
                foreach (var tag in tags)
                {
                    if (tag.Key != "db.client.connection.state") continue;
                    if (tag.Value is "used") Volatile.Write(ref _activeConnections, value);
                    if (tag.Value is "idle") Volatile.Write(ref _idleConnections, value);
                }
                break;
        }
    }

    private void AccumulateWait()
    {
        var now = Stopwatch.GetTimestamp();
        _totalWaitTicks += (now - _lastQueueChange) * _pendingRequests;
        _lastQueueChange = now;
    }

    public DbDiagnosticsSnapshot Snapshot()
    {
        if (_enabled)
            _listener.RecordObservableInstruments();

        lock (_queueLock)
        {
            AccumulateWait();
            return new DbDiagnosticsSnapshot(
                Enabled: _enabled,
                MaxPoolSize: _maxPoolSize,
                CommandsExecuted: Volatile.Read(ref _commandsExecuted),
                TotalCommandDurationMs: Volatile.Read(ref _totalCommandDurationNs) / 1_000_000.0,
                PoolWaits: _poolWaits,
                TotalPoolWaitDurationMs: _totalWaitTicks * 1000.0 / Stopwatch.Frequency,
                ConnectionTimeouts: Volatile.Read(ref _connectionTimeouts),
                ActiveConnections: Volatile.Read(ref _activeConnections),
                IdleConnections: Volatile.Read(ref _idleConnections),
                PendingRequests: _pendingRequests,
                ProcessId: Environment.ProcessId);
        }
    }

    /// <summary>
    /// Writes the commands recorded since the previous call to the file named by
    /// LARANET_DB_COMMAND_TRACE_FILE and starts a new trace. Each record is two little-endian
    /// int64 values: the Stopwatch timestamp at completion and the duration in nanoseconds.
    /// Call only while no requests are in flight. Returns "written dropped".
    /// </summary>
    public string FlushCommandTrace()
    {
        var path = Environment.GetEnvironmentVariable("LARANET_DB_COMMAND_TRACE_FILE");
        if (_traceEnd is null || _traceDurationNs is null || string.IsNullOrEmpty(path))
            return "disabled";

        var recorded = Interlocked.Exchange(ref _traceCount, 0);
        var written = (int)Math.Min(recorded, _traceEnd.Length);
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var writer = new BinaryWriter(file))
        {
            for (var i = 0; i < written; i++)
            {
                writer.Write(_traceEnd[i]);
                writer.Write(_traceDurationNs[i]);
            }
        }
        return $"{written} {recorded - written}";
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>
/// Thread-safe EF Core command interceptor for verifying exact SQL query counts in tests.
/// </summary>
public sealed class QueryCountInterceptor : DbCommandInterceptor
{
    private int _executedCount;

    public int ExecutedCount => Volatile.Read(ref _executedCount);

    public void Reset() => Volatile.Write(ref _executedCount, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Interlocked.Increment(ref _executedCount);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _executedCount);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Interlocked.Increment(ref _executedCount);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _executedCount);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result)
    {
        Interlocked.Increment(ref _executedCount);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _executedCount);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Thread-safe EF Core command interceptor that captures executed SQL statements and command counts
/// so tests can assert exact query counts and normalized SQL equivalence across implementations.
/// </summary>
public sealed partial class SqlCaptureInterceptor : DbCommandInterceptor
{
    private ConcurrentQueue<string> _commands = new();

    public int ExecutedCount => _commands.Count;

    public IReadOnlyList<string> Commands => _commands.ToArray();

    public IReadOnlyList<string> NormalizedCommands =>
        _commands.Select(NormalizeSql).ToArray();

    public void Reset() => Interlocked.Exchange(ref _commands, new ConcurrentQueue<string>());

    public static string NormalizeSql(string sql)
    {
        var collapsed = WhitespaceRegex().Replace(sql.Trim(), " ");
        return ParameterRegex().Replace(collapsed, "@p");
    }

    private void Record(DbCommand command) => _commands.Enqueue(command.CommandText);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Record(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result)
    {
        Record(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"@[a-zA-Z_][a-zA-Z0-9_]*")]
    private static partial Regex ParameterRegex();
}
