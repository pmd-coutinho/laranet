using System.Data.Common;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LaraNet.Data.Diagnostics;

/// <summary>
/// EF Core <see cref="DbCommandInterceptor"/> that dispatches <see cref="QueryExecuted"/> through
/// <see cref="IEventDispatcher"/>. When no listener is registered, <see cref="IEventDispatcher.HasListeners{TEvent}"/>
/// short-circuits with zero allocations.
/// </summary>
public sealed class QueryEventsInterceptor(IEventDispatcher events, string? connectionName = null) : DbCommandInterceptor
{
    private readonly IEventDispatcher _events = events ?? throw new ArgumentNullException(nameof(events));

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Emit(command, eventData, exception: null);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        Emit(command, eventData, exception: null);
        return ValueTask.FromResult(result);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Emit(command, eventData, exception: null);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        Emit(command, eventData, exception: null);
        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Emit(command, eventData, exception: null);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result,
        CancellationToken cancellationToken = default)
    {
        Emit(command, eventData, exception: null);
        return ValueTask.FromResult(result);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        Emit(command, eventData, eventData.Exception);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Emit(command, eventData, eventData.Exception);
        return Task.CompletedTask;
    }

    private void Emit(DbCommand command, CommandEndEventData eventData, Exception? exception)
    {
        if (!_events.HasListeners<QueryExecuted>())
            return;

        var parameters = CaptureParameters(command.Parameters);
        var connName = connectionName
            ?? eventData.Context?.Database.ProviderName
            ?? command.Connection?.Database
            ?? "default";

        try
        {
            _events.Dispatch(new QueryExecuted(connName, command.CommandText, parameters, eventData.Duration, exception));
        }
        catch
        {
            // Observability must never break database queries.
        }
    }

    private static IReadOnlyList<QueryParameter> CaptureParameters(DbParameterCollection collection)
    {
        if (collection.Count == 0)
            return [];

        var list = new QueryParameter[collection.Count];
        for (var i = 0; i < collection.Count; i++)
        {
            var p = collection[i];
            var value = p.Value == DBNull.Value ? null : p.Value;
            list[i] = new QueryParameter(p.ParameterName, value, p.DbType.ToString());
        }
        return list;
    }
}
