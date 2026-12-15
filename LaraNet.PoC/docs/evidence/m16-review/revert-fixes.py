# Undoes the behaviour of each review fix (API surface kept so the new tests compile), for the
# "fails without its fix" check. Usage: python3 revert-fixes.py <LaraNet.PoC dir>; restore the tree afterwards.
import sys
root = sys.argv[1]
def patch(path, pairs):
    p = root + '/' + path
    s = open(p).read()
    for old, new in pairs:
        if old not in s:
            raise SystemExit(f"not found in {path}: {old[:80]!r}")
        s = s.replace(old, new, 1)
    open(p, 'w').write(s)

# F1: no rollback release for enlisted unique pushes, none when the dispatch throws.
patch('src/LaraNet.Core/Queue/Queue.cs', [
 ("if (job is IShouldBeUnique && transactions is { InTransaction: true } && await WillEnlistAsync(context, CancellationToken.None).ConfigureAwait(false))",
  "if (false && job is IShouldBeUnique && transactions is { InTransaction: true } && await WillEnlistAsync(context, CancellationToken.None).ConfigureAwait(false))"),
 # F8 + F10: Laravel's old order, store swallowed, lost reservation ignored.
 ("""        var owned = FailedJobs is { } failer
            ? await DeleteAsFailedAsync(failer, error).ConfigureAwait(false)
            : await DeleteReservedAsync().ConfigureAwait(false);
        IsDeleted = true;
        if (!owned)
        {
            ReservationLost = true;
            return;
        }
        try
        {
            await CallQueuedHandler.FailedAsync(this, error).ConfigureAwait(false);
        }
        finally
        {""",
  """        await DeleteReservedAsync().ConfigureAwait(false);
        IsDeleted = true;
        try
        {
            await CallQueuedHandler.FailedAsync(this, error).ConfigureAwait(false);
        }
        finally
        {
            try { if (FailedJobs is { } f) await f.LogAsync(ConnectionName, Queue, RawBody, error).ConfigureAwait(false); } catch { }"""),
])
patch('src/LaraNet.Core/Queue/Bus.cs', [
 ("catch when (unique && Job is IShouldQueue)", "catch when (false)"),
 # F2: the batch row outside the caller's transaction.
 ("var batch = await repository.StoreAsync(this, DatabaseTransactionContext.Resolve(_services), ct)", "var batch = await repository.StoreAsync(this, null, ct)"),
])
patch('src/LaraNet.Core/Queue/Batches.cs', [
 # F2: own transaction; F11: the count outside it.
 ("var outer = DatabaseTransactionContext.Resolve(services);", "IDatabaseTransactions? outer = null;"),
 ("await _repository.IncrementTotalJobsAsync(Id, count, transactions, ct)", "await _repository.IncrementTotalJobsAsync(Id, count, null, ct)"),
])
# F3: only the scope's transaction.
patch('src/LaraNet.Core/Queue/DatabaseTransactionContext.cs', [
 ("        if (Ambient.Value is { InTransaction: true } ambient)\n            return ambient;\n", ""),
 # F13: connection-string identity.
 ("""        var theirs = connection.GetType() == _connectionType
            ? await IdentityOfAsync(connection, transaction, ct).ConfigureAwait(false)
            : null;""",
  """        var theirs = connection.GetType() == _connectionType ? await IdentityOfAsync(connection, transaction, ct).ConfigureAwait(false) : null;
        {
            var a = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = _dataSource.ConnectionString };
            var b = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
            string Id(System.Data.Common.DbConnectionStringBuilder x) => string.Join('|', x.TryGetValue("Host", out var h) ? h : "", x.TryGetValue("Database", out var d) ? d : "", x.TryGetValue("Search Path", out var p) ? p : "");
            if (Id(a) != Id(b)) { return false; }
        }"""),
])
# F4: no link check, after-events for every change.
patch('src/LaraNet.Data/Events/ModelEvents.cs', [
 ("            ThrowIfLinked(context, cancelled, changes);\n", ""),
 ("else if (context.Entry(change.Entity).State != EntityState.Detached)", "else"),
])
# F5: savepoints not tracked.
patch('src/LaraNet.Data/Queue/EfQueueIntegration.cs', [
 ("public override void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) => Push(transaction);",
  "public override void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) { }"),
 ("""    public override Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        Push(transaction);""",
  """    public override Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {"""),
])
# F6: Laravel's unfenced release script.
patch('src/LaraNet.Queue.Redis/RedisQueue.cs', [
 ("""        if redis.call('zrem', KEYS[2], ARGV[1]) == 1 then
            redis.call('zadd', KEYS[1], ARGV[2], ARGV[3])
            return 1
        end
        return 0""",
  """        redis.call('zrem', KEYS[2], ARGV[1])
        redis.call('zadd', KEYS[1], ARGV[2], ARGV[3])
        return 1"""),
])
# F7: scope disposed at return, no renewal, no bound; F9: shutdown counted as an attempt.
patch('src/LaraNet.Core/Queue/Worker.cs', [
 ("if (options.TimeoutBehavior == WorkerTimeoutBehavior.AbandonJob && options.MaxAbandonedJobs > 0 && Abandoned.Count >= options.MaxAbandonedJobs)",
  "if (false)"),
 ("""        if (job.ReservationLifetime is not { } seconds)
            return;""", """        if (true)
            return;
        var seconds = 0;"""),
 ("""                if (options.MaxAbandonedJobs <= 0)
                    await lifetime.ConfigureAwait(false);
                else
                    Abandoned.Add(lifetime);""", """                await scope.DisposeAsync().ConfigureAwait(false);"""),
 ("catch (OperationCanceledException) when (hardStopToken.IsCancellationRequested && !job.TimedOut && !job.IsDeletedOrReleased && !job.HasFailed)",
  "catch (OperationCanceledException) when (false)"),
])
# F9: the job's row writes unfenced.
patch('src/PoC.App/App/Jobs/DeliverPublicationNotification.cs', [
 ("""            .Where(n => n.Id == row.Id && n.Status != NotificationStatus.Delivered
                && (n.AttemptCount <= attempt || n.Status == NotificationStatus.Failed))""", """            .Where(n => n.Id == row.Id)"""),
 ("=> db.PostNotifications.Where(n => n.Id == id && n.AttemptCount == attempt && n.Status == NotificationStatus.Processing);",
  "=> db.PostNotifications.Where(n => n.Id == id);"),
])
# F12: next chained job without its unique lock.
patch('src/LaraNet.Core/Queue/CallQueuedHandler.cs', [
 ("await services.GetRequiredService<IBus>().Dispatch(next).WithCancellation(ct).SendAsync().ConfigureAwait(false);",
  "await services.GetRequiredService<IBus>().DispatchAsync(next, ct).ConfigureAwait(false);"),
])
# F14: no margin, 0 means at once, old keys.
patch('src/LaraNet.Core/Queue/JobMiddleware.cs', [
 ("=> (int)await limiter.AvailableInAsync(key).ConfigureAwait(false) + 3;", "=> (int)await limiter.AvailableInAsync(key).ConfigureAwait(false);"),
 ("ReleaseAfterSeconds is { } after && after != 0 ? after :", "ReleaseAfterSeconds is { } after ? after :"),
 ("return Prefix + (job.CurrentJob?.Uuid ?? RateLimited.Md5(job.GetType().FullName + \"-\" + job.UniqueId));", "return Prefix + RateLimited.Md5(job.GetType().FullName + \"-\" + job.UniqueId);"),
 ("return Prefix + RateLimited.Md5(job.DisplayName);", "return Prefix + RateLimited.Md5(job.GetType().FullName ?? string.Empty);"),
])
# F15: silent fallback.
patch('src/LaraNet.Core/Queue/QueueManager.cs', [
 ("""        var shared = options.Connections.Keys.Where(IsShared).ToList();
        if (shared.Count == 0)""", """        var shared = options.Connections.Keys.Where(IsShared).ToList();
        if (true)"""),
])
# F17: interface listeners before wildcards.
patch('src/LaraNet.Core/Events/EventDispatcher.cs', [
 ("""        var name = eventType.FullName ?? eventType.Name;
        foreach (var (pattern, listener) in _wildcards)
        {
            if (Matches(pattern, name))
                list.Add(new ClassAsWildcard(listener, name));
        }
        foreach (var (type, listeners) in _typed)
        {
            if (type != eventType && type.IsAssignableFrom(eventType))
                list.AddRange(listeners);
        }""", """        foreach (var (type, listeners) in _typed)
        {
            if (type != eventType && type.IsAssignableFrom(eventType))
                list.AddRange(listeners);
        }
        var name = eventType.FullName ?? eventType.Name;
        foreach (var (pattern, listener) in _wildcards)
        {
            if (Matches(pattern, name))
                list.Add(new ClassAsWildcard(listener, name));
        }"""),
])
# F18: no analyzer.
patch('src/LaraNet.Generators/Queue/UnsentDispatchAnalyzer.cs', [
 ("            if (types.Count == 0)\n                return;", "            if (true)\n                return;"),
])
# V1-1: store without checking the reservation first.
patch('src/LaraNet.Core/Queue/Queue.cs', [
 ("        if (!await RenewReservationAsync().ConfigureAwait(false))\n            return false;\n        await failer.LogAsync",
  "        if (false && !await RenewReservationAsync().ConfigureAwait(false))\n            return false;\n        await failer.LogAsync"),
])
print("reverted")
