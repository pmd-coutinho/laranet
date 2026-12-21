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

        var needsParameters = _events is not EventDispatcher dispatcher || dispatcher.HasListenersRequiringDetails<QueryExecuted>();
        var parameters = needsParameters ? CaptureParameters(command.Parameters) : [];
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
            list[i] = new QueryParameter(p.ParameterName, value, FormatDbType(p.DbType));
        }
        return list;
    }

    private static string FormatDbType(System.Data.DbType dbType) => dbType switch
    {
        System.Data.DbType.AnsiString => nameof(System.Data.DbType.AnsiString),
        System.Data.DbType.Binary => nameof(System.Data.DbType.Binary),
        System.Data.DbType.Byte => nameof(System.Data.DbType.Byte),
        System.Data.DbType.Boolean => nameof(System.Data.DbType.Boolean),
        System.Data.DbType.Currency => nameof(System.Data.DbType.Currency),
        System.Data.DbType.Date => nameof(System.Data.DbType.Date),
        System.Data.DbType.DateTime => nameof(System.Data.DbType.DateTime),
        System.Data.DbType.Decimal => nameof(System.Data.DbType.Decimal),
        System.Data.DbType.Double => nameof(System.Data.DbType.Double),
        System.Data.DbType.Guid => nameof(System.Data.DbType.Guid),
        System.Data.DbType.Int16 => nameof(System.Data.DbType.Int16),
        System.Data.DbType.Int32 => nameof(System.Data.DbType.Int32),
        System.Data.DbType.Int64 => nameof(System.Data.DbType.Int64),
        System.Data.DbType.Object => nameof(System.Data.DbType.Object),
        System.Data.DbType.SByte => nameof(System.Data.DbType.SByte),
        System.Data.DbType.Single => nameof(System.Data.DbType.Single),
        System.Data.DbType.String => nameof(System.Data.DbType.String),
        System.Data.DbType.Time => nameof(System.Data.DbType.Time),
        System.Data.DbType.UInt16 => nameof(System.Data.DbType.UInt16),
        System.Data.DbType.UInt32 => nameof(System.Data.DbType.UInt32),
        System.Data.DbType.UInt64 => nameof(System.Data.DbType.UInt64),
        System.Data.DbType.VarNumeric => nameof(System.Data.DbType.VarNumeric),
        System.Data.DbType.AnsiStringFixedLength => nameof(System.Data.DbType.AnsiStringFixedLength),
        System.Data.DbType.StringFixedLength => nameof(System.Data.DbType.StringFixedLength),
        System.Data.DbType.Xml => nameof(System.Data.DbType.Xml),
        System.Data.DbType.DateTime2 => nameof(System.Data.DbType.DateTime2),
        System.Data.DbType.DateTimeOffset => nameof(System.Data.DbType.DateTimeOffset),
        _ => dbType.ToString(),
    };
}
