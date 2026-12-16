using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Publishing.Data;

/// <summary>
/// Background worker that claims due publication notifications from PostgreSQL using
/// FOR UPDATE SKIP LOCKED and processes each notification in its own fresh AsyncServiceScope.
/// Usable identically by both LaraNet and ASP.NET Core Minimal API hosts.
/// </summary>
public sealed class PublicationNotificationWorker : BackgroundService
{
    private const int MaxErrorLength = 1000;

    private const string RecoverExpiredSql =
        """
        UPDATE post_notifications
        SET status = CASE WHEN attempt_count >= max_attempts THEN 'failed' ELSE 'pending' END,
            locked_until_utc = NULL,
            last_error = CASE WHEN attempt_count >= max_attempts
                THEN 'Worker lease expired after reaching max attempts.' ELSE last_error END
        WHERE status = 'processing' AND locked_until_utc <= $1;
        """;

    private const string ClaimDueSql =
        """
        WITH due AS (
            SELECT id
            FROM post_notifications
            WHERE attempt_count < max_attempts
              AND status = 'pending' AND next_attempt_at_utc <= $1
            ORDER BY next_attempt_at_utc ASC, id ASC
            FOR UPDATE SKIP LOCKED
            LIMIT $2
        )
        UPDATE post_notifications n
        SET status = 'processing',
            attempt_count = n.attempt_count + 1,
            locked_until_utc = $3
        FROM due
        WHERE n.id = due.id
        RETURNING n.id, n.event_id, n.post_id, n.post_slug, n.post_title,
                  n.notification_type, n.attempt_count, n.max_attempts, n.created_at_utc;
        """;

    // One round trip for successful sends. Return untouched reservations without
    // spending an attempt. Never update a row reclaimed by a different worker.
    private const string FinishBatchSql =
        """
        UPDATE post_notifications n
        SET status = CASE WHEN done.sent THEN 'delivered' ELSE 'pending' END,
            attempt_count = CASE WHEN done.sent THEN n.attempt_count ELSE n.attempt_count - 1 END,
            delivered_at_utc = CASE WHEN done.sent THEN $4 ELSE NULL END,
            locked_until_utc = NULL,
            last_error = CASE WHEN done.sent THEN NULL ELSE n.last_error END
        FROM unnest($1::int[], $2::int[], $3::boolean[]) AS done(id, attempt, sent)
        WHERE n.status = 'processing' AND n.locked_until_utc = $5
          AND n.id = done.id AND n.attempt_count = done.attempt;
        """;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly NpgsqlDataSource _dataSource;
    private readonly NotificationWorkerSignal _signal;
    private readonly NotificationWorkerOptions _options;
    private readonly TimeProvider _timeProvider;

    public PublicationNotificationWorker(
        IServiceScopeFactory scopeFactory,
        NpgsqlDataSource dataSource,
        NotificationWorkerSignal signal,
        NotificationWorkerOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _options = options ?? new NotificationWorkerOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);
                if (processed == 0)
                    await _signal.WaitAsync(_options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"PublicationNotificationWorker loop error: {ex}");
                try
                {
                    await _signal.WaitAsync(_options.PollInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Claims up to <see cref="NotificationWorkerOptions.BatchSize"/> due notifications atomically
    /// and processes each in its own isolated <see cref="AsyncServiceScope"/>.
    /// </summary>
    public async Task<int> ProcessBatchAsync(CancellationToken ct = default)
    {
        var claimed = await ClaimBatchAsync(ct).ConfigureAwait(false);
        if (claimed.Count == 0)
            return 0;

        var completed = new List<ClaimedNotification>(claimed.Count);
        var started = 0;
        try
        {
            while (started < claimed.Count)
            {
                ct.ThrowIfCancellationRequested();
                var item = claimed[started];
                if (_timeProvider.GetUtcNow() >= item.LockedUntilUtc)
                    break;

                started++;
                if (await ProcessItemInIsolatedScopeAsync(item, ct).ConfigureAwait(false))
                    completed.Add(item);
            }
        }
        finally
        {
            // Complete bookkeeping even on shutdown. An interrupted send has an
            // unknown outcome and stays leased for normal expiry and retry.
            var sent = completed.Count;
            for (var i = started; i < claimed.Count; i++)
                completed.Add(claimed[i]);
            if (completed.Count > 0)
                await FinishBatchAsync(completed, sent).ConfigureAwait(false);
        }

        return started;
    }

    private async Task FinishBatchAsync(List<ClaimedNotification> items, int sent)
    {
        var ids = new int[items.Count];
        var attempts = new int[items.Count];
        var delivered = new bool[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            ids[i] = items[i].Id;
            attempts[i] = items[i].AttemptCount;
            delivered[i] = i < sent;
        }

        await using var cmd = _dataSource.CreateCommand(FinishBatchSql);
        cmd.Parameters.Add(new NpgsqlParameter<int[]> { TypedValue = ids });
        cmd.Parameters.Add(new NpgsqlParameter<int[]> { TypedValue = attempts });
        cmd.Parameters.Add(new NpgsqlParameter<bool[]> { TypedValue = delivered });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = _timeProvider.GetUtcNow() });
        // The entire claim shares a deadline. Match the (status, locked_until_utc)
        // index directly instead of scanning all processing entries for every batch.
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = items[0].LockedUntilUtc });
        await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Drains all currently due notifications until no due rows remain.
    /// </summary>
    public async Task<int> DrainAsync(CancellationToken ct = default)
    {
        var total = 0;
        while (true)
        {
            var batch = await ProcessBatchAsync(ct).ConfigureAwait(false);
            if (batch == 0)
                return total;
            total += batch;
        }
    }

    private async Task<List<ClaimedNotification>> ClaimBatchAsync(CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var batchSize = Math.Max(1, _options.BatchSize);

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (var expireCmd = new NpgsqlCommand(RecoverExpiredSql, conn))
        {
            expireCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await expireCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Once the atomic UPDATE starts, read its entire result even if the host
        // stops. Otherwise the server may commit leases we never get to release.
        ct.ThrowIfCancellationRequested();
        now = _timeProvider.GetUtcNow();
        var lockedUntil = now.Add(_options.LeaseDuration);
        // On a rapidly changing outbox, a bitmap scan can visit historical index
        // entries and sort the entire pending queue before applying LIMIT.
        // Prefer the ordered index scan only for this batch's implicit transaction.
        await using var batch = new NpgsqlBatch(conn);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL enable_bitmapscan = off"));
        var cmd = new NpgsqlBatchCommand(ClaimDueSql);
        batch.BatchCommands.Add(cmd);
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = lockedUntil });

        var list = new List<ClaimedNotification>();
        await using var reader = await batch.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            list.Add(new ClaimedNotification(
                Id: reader.GetInt32(0),
                EventId: reader.GetGuid(1),
                PostId: reader.GetInt32(2),
                PostSlug: reader.GetString(3),
                PostTitle: reader.GetString(4),
                NotificationType: reader.GetString(5),
                AttemptCount: reader.GetInt32(6),
                MaxAttempts: reader.GetInt32(7),
                CreatedAtUtc: reader.GetFieldValue<DateTimeOffset>(8),
                LockedUntilUtc: lockedUntil));
        }

        return list;
    }

    private async Task<bool> ProcessItemInIsolatedScopeAsync(ClaimedNotification item, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var receiver = scope.ServiceProvider.GetRequiredService<INotificationReceiver>();
        var faults = scope.ServiceProvider.GetRequiredService<INotificationWorkerFailureInjector>();

        var message = new PublicationNotificationMessage(
            EventId: item.EventId,
            PostId: item.PostId,
            PostSlug: item.PostSlug,
            PostTitle: item.PostTitle,
            NotificationType: item.NotificationType,
            CreatedAtUtc: item.CreatedAtUtc,
            Attempt: item.AttemptCount);

        try
        {
            await receiver.DeliverAsync(message, ct).ConfigureAwait(false);
            faults.BeforeAcknowledge(item.EventId, item.AttemptCount);

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var errorMessage = TruncateError($"{ex.GetType().Name}: {ex.Message}");
            var exhausted = item.AttemptCount >= item.MaxAttempts;

            if (exhausted)
            {
                await db.PostNotifications
                    .Where(n => n.Id == item.Id && n.Status == NotificationStatus.Processing
                        && n.AttemptCount == item.AttemptCount && n.LockedUntilUtc == item.LockedUntilUtc)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.Status, NotificationStatus.Failed)
                        .SetProperty(n => n.LockedUntilUtc, (DateTimeOffset?)null)
                        .SetProperty(n => n.LastError, errorMessage), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                var shift = Math.Min(Math.Max(item.AttemptCount - 1, 0), 6);
                var delay = TimeSpan.FromTicks(_options.BaseRetryDelay.Ticks << shift);
                var nextAttemptAt = _timeProvider.GetUtcNow().Add(delay);

                await db.PostNotifications
                    .Where(n => n.Id == item.Id && n.Status == NotificationStatus.Processing
                        && n.AttemptCount == item.AttemptCount && n.LockedUntilUtc == item.LockedUntilUtc)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.Status, NotificationStatus.Pending)
                        .SetProperty(n => n.NextAttemptAtUtc, nextAttemptAt)
                        .SetProperty(n => n.LockedUntilUtc, (DateTimeOffset?)null)
                        .SetProperty(n => n.LastError, errorMessage), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return false;
        }
    }

    private static string TruncateError(string message)
    {
        if (message.Contains('\0'))
            message = message.Replace("\0", string.Empty, StringComparison.Ordinal);

        if (message.Length <= MaxErrorLength)
            return message;

        var length = MaxErrorLength;
        if (char.IsHighSurrogate(message[length - 1]))
            length--;

        return message[..length];
    }

    private readonly record struct ClaimedNotification(
        int Id,
        Guid EventId,
        int PostId,
        string PostSlug,
        string PostTitle,
        string NotificationType,
        int AttemptCount,
        int MaxAttempts,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset LockedUntilUtc);
}
