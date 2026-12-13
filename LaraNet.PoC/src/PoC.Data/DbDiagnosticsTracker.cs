using System.Data.Common;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PoC.Data;

public sealed class DbDiagnosticsTracker : IDisposable
{
    private readonly MeterListener _listener;
    private readonly int _maxPoolSize;
    private readonly bool _enabled;

    private long _commandsExecuted;
    private long _totalCommandDurationNs;
    private long _poolWaits;
    private long _totalPoolWaitDurationNs;
    private long _connectionTimeouts;
    private long _activeConnections;
    private long _idleConnections;
    private long _pendingRequests;

    public DbDiagnosticsTracker(bool enabled, int maxPoolSize)
    {
        _enabled = enabled;
        _maxPoolSize = maxPoolSize;
        _listener = new MeterListener();

        if (!enabled)
            return;

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, "Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.SetMeasurementEventCallback<int>(OnIntMeasurement);
        _listener.Start();
    }

    private void OnDoubleMeasurement(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var name = instrument.Name;
        if (name.EndsWith("commands.duration", StringComparison.Ordinal) ||
            name.EndsWith("command.duration", StringComparison.Ordinal) ||
            name.EndsWith("operation.duration", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _commandsExecuted);
            Interlocked.Add(ref _totalCommandDurationNs, (long)(measurement * 1_000_000_000.0));
        }
        else if (name.EndsWith("wait_time", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _poolWaits);
            Interlocked.Add(ref _totalPoolWaitDurationNs, (long)(measurement * 1_000_000_000.0));
        }
    }

    private void OnLongMeasurement(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        RecordCount(instrument.Name, measurement, tags);
    }

    private void OnIntMeasurement(Instrument instrument, int measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        RecordCount(instrument.Name, measurement, tags);
    }

    private void RecordCount(string name, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (name.EndsWith("timeouts", StringComparison.Ordinal))
        {
            Interlocked.Add(ref _connectionTimeouts, measurement);
            return;
        }

        if (name.EndsWith("pending_requests", StringComparison.Ordinal))
        {
            Volatile.Write(ref _pendingRequests, measurement);
            return;
        }

        if (name.EndsWith("connections.usage", StringComparison.Ordinal) ||
            name.EndsWith("connection.count", StringComparison.Ordinal))
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "state", StringComparison.Ordinal) ||
                    string.Equals(tag.Key, "db.client.connection.state", StringComparison.Ordinal))
                {
                    var val = tag.Value?.ToString();
                    if (string.Equals(val, "used", StringComparison.Ordinal))
                        Volatile.Write(ref _activeConnections, measurement);
                    else if (string.Equals(val, "idle", StringComparison.Ordinal))
                        Volatile.Write(ref _idleConnections, measurement);
                }
            }
        }
    }

    public DbDiagnosticsSnapshot Snapshot()
    {
        if (_enabled)
            _listener.RecordObservableInstruments();

        return new DbDiagnosticsSnapshot(
            Enabled: _enabled,
            MaxPoolSize: _maxPoolSize,
            CommandsExecuted: Volatile.Read(ref _commandsExecuted),
            TotalCommandDurationMs: Volatile.Read(ref _totalCommandDurationNs) / 1_000_000.0,
            PoolWaits: Volatile.Read(ref _poolWaits),
            TotalPoolWaitDurationMs: Volatile.Read(ref _totalPoolWaitDurationNs) / 1_000_000.0,
            ConnectionTimeouts: Volatile.Read(ref _connectionTimeouts),
            ActiveConnections: Volatile.Read(ref _activeConnections),
            IdleConnections: Volatile.Read(ref _idleConnections),
            PendingRequests: Volatile.Read(ref _pendingRequests));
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
