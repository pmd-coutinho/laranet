using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;

namespace LaraNet.Telescope.Storage;

/// <summary>
/// Provider-agnostic, 100% Native AOT-safe ADO.NET implementation of <see cref="IEntriesRepository"/>
/// supporting both PostgreSQL (<c>NpgsqlConnection</c>) and SQLite (<c>SqliteConnection</c>).
/// </summary>
public sealed class AdoNetEntriesRepository : IEntriesRepository
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly int _chunkSize;
    private volatile bool _schemaEnsured;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);

    public AdoNetEntriesRepository(Func<DbConnection> connectionFactory, int chunkSize = 1000)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _chunkSize = Math.Max(1, chunkSize);
    }

    private static bool IsPostgres(DbConnection conn) =>
        conn.GetType().FullName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = _connectionFactory();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        if (_schemaEnsured)
            return;

        await _schemaGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_schemaEnsured)
                return;

            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var pg = IsPostgres(conn);
            var ddl = pg ? PostgresSchemaSql : SqliteSchemaSql;

            foreach (var statement in ddl)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = statement;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            _schemaEnsured = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    public async Task StoreAsync(IReadOnlyList<IncomingEntry> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0)
            return;

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);

        if (!pg)
        {
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Preserve Laravel's exception family deduplication: hide older DB rows for any exception family
        // in this batch, and if multiple exceptions share a family within this batch, only the last is shown.
        Dictionary<string, int>? lastExceptionByHash = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Type == EntryType.Exception && !string.IsNullOrEmpty(e.FamilyHash))
            {
                lastExceptionByHash ??= new Dictionary<string, int>(StringComparer.Ordinal);
                lastExceptionByHash[e.FamilyHash] = i;
            }
        }

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (lastExceptionByHash is { Count: > 0 })
            {
                await HidePreviousExceptionFamiliesAsync(conn, tx, pg, lastExceptionByHash.Keys, ct).ConfigureAwait(false);
            }

            if (pg)
                await StoreBatchPostgresAsync(conn, tx, entries, lastExceptionByHash, ct).ConfigureAwait(false);
            else
                StoreBatchSqlite(conn, tx, entries, lastExceptionByHash, ct);

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task HidePreviousExceptionFamiliesAsync(
        DbConnection conn,
        DbTransaction tx,
        bool pg,
        IEnumerable<string> familyHashes,
        CancellationToken ct)
    {
        const int maxHashesPerChunk = 500;
        var hashes = familyHashes as IReadOnlyList<string> ?? [.. familyHashes];
        var sb = new System.Text.StringBuilder(1024);
        for (var offset = 0; offset < hashes.Count; offset += maxHashesPerChunk)
        {
            var count = Math.Min(maxHashesPerChunk, hashes.Count - offset);
            await using var hideCmd = conn.CreateCommand();
            hideCmd.Transaction = tx;
            sb.Clear();
            sb.Append("UPDATE telescope_entries SET should_display_on_index = @hide WHERE should_display_on_index = @shown AND family_hash IN (");
            AddParam(hideCmd, "@hide", pg ? (object)false : 0);
            AddParam(hideCmd, "@shown", pg ? (object)true : 1);
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(',');
                var pName = $"@fh{i}";
                sb.Append(pName);
                AddParam(hideCmd, pName, hashes[offset + i]);
            }
            sb.Append(')');
            hideCmd.CommandText = sb.ToString();
            await hideCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task StoreBatchPostgresAsync(
        DbConnection conn,
        DbTransaction tx,
        IReadOnlyList<IncomingEntry> entries,
        Dictionary<string, int>? lastExceptionByHash,
        CancellationToken ct)
    {
        const int entrySubChunk = 200; // 200 * 7 = 1,400 params per statement (well under PG's 65,535 limit).
        const int tagSubChunk = 500;   // 500 * 2 = 1,000 params per statement.
        var maxChunk = Math.Min(_chunkSize, entrySubChunk);
        var sb = new System.Text.StringBuilder(4096);
        List<(string Uuid, string Tag)>? allTags = null;

        for (var offset = 0; offset < entries.Count; offset += maxChunk)
        {
            var count = Math.Min(maxChunk, entries.Count - offset);
            sb.Clear();
            sb.Append("INSERT INTO telescope_entries (uuid, batch_id, family_hash, should_display_on_index, type, content, created_at) VALUES ");

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;

            for (var i = 0; i < count; i++)
            {
                var idx = offset + i;
                var entry = entries[idx];
                var uuidStr = entry.Uuid.ToString("D");
                var show = ShouldDisplayEntry(entry, idx, lastExceptionByHash);

                if (i > 0) sb.Append(',');
                var p = i * 7;
                sb.Append("(@p").Append(p)
                  .Append(",@p").Append(p + 1)
                  .Append(",@p").Append(p + 2)
                  .Append(",@p").Append(p + 3)
                  .Append(",@p").Append(p + 4)
                  .Append(",@p").Append(p + 5)
                  .Append(",@p").Append(p + 6).Append(')');

                AddParam(cmd, $"@p{p}", uuidStr);
                AddParam(cmd, $"@p{p + 1}", entry.BatchId.ToString("D"));
                AddParam(cmd, $"@p{p + 2}", (object?)entry.FamilyHash ?? DBNull.Value);
                AddParam(cmd, $"@p{p + 3}", show);
                AddParam(cmd, $"@p{p + 4}", entry.Type);
                AddParam(cmd, $"@p{p + 5}", entry.GetContentJson());
                AddParam(cmd, $"@p{p + 6}", entry.CreatedAt.UtcDateTime);

                if (entry.Tags.Count > 0)
                {
                    allTags ??= [];
                    CollectDistinctTags(uuidStr, entry.Tags, allTags);
                }
            }

            cmd.CommandText = sb.ToString();
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (allTags is { Count: > 0 })
        {
            for (var offset = 0; offset < allTags.Count; offset += tagSubChunk)
            {
                var count = Math.Min(tagSubChunk, allTags.Count - offset);
                sb.Clear();
                sb.Append("INSERT INTO telescope_entries_tags (entry_uuid, tag) VALUES ");

                await using var tagCmd = conn.CreateCommand();
                tagCmd.Transaction = tx;

                for (var i = 0; i < count; i++)
                {
                    var (uuidStr, tag) = allTags[offset + i];
                    if (i > 0) sb.Append(',');
                    var p = i * 2;
                    sb.Append("(@p").Append(p).Append(",@p").Append(p + 1).Append(')');
                    AddParam(tagCmd, $"@p{p}", uuidStr);
                    AddParam(tagCmd, $"@p{p + 1}", tag);
                }

                sb.Append(" ON CONFLICT DO NOTHING");
                tagCmd.CommandText = sb.ToString();
                await tagCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static void StoreBatchSqlite(
        DbConnection conn,
        DbTransaction tx,
        IReadOnlyList<IncomingEntry> entries,
        Dictionary<string, int>? lastExceptionByHash,
        CancellationToken ct)
    {
        using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText = """
            INSERT INTO telescope_entries (uuid, batch_id, family_hash, should_display_on_index, type, content, created_at)
            VALUES (@uuid, @batch_id, @family_hash, @show, @type, @content, @created_at)
            """;

        var pUuid = CreateParam(insertCmd, "@uuid");
        var pBatchId = CreateParam(insertCmd, "@batch_id");
        var pFamilyHash = CreateParam(insertCmd, "@family_hash");
        var pShow = CreateParam(insertCmd, "@show");
        var pType = CreateParam(insertCmd, "@type");
        var pContent = CreateParam(insertCmd, "@content");
        var pCreatedAt = CreateParam(insertCmd, "@created_at");
        insertCmd.Prepare();

        DbCommand? tagCmd = null;
        DbParameter? pTagUuid = null;
        DbParameter? pTagValue = null;
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[i];
                var uuidStr = entry.Uuid.ToString("D");
                var show = ShouldDisplayEntry(entry, i, lastExceptionByHash);

                pUuid.Value = uuidStr;
                pBatchId.Value = entry.BatchId.ToString("D");
                pFamilyHash.Value = (object?)entry.FamilyHash ?? DBNull.Value;
                pShow.Value = show ? 1 : 0;
                pType.Value = entry.Type;
                pContent.Value = entry.GetContentJson();
                pCreatedAt.Value = entry.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                insertCmd.ExecuteNonQuery();

                if (entry.Tags.Count > 0)
                {
                    if (tagCmd is null)
                    {
                        tagCmd = conn.CreateCommand();
                        tagCmd.Transaction = tx;
                        tagCmd.CommandText = "INSERT OR IGNORE INTO telescope_entries_tags (entry_uuid, tag) VALUES (@uuid, @tag)";
                        pTagUuid = CreateParam(tagCmd, "@uuid");
                        pTagValue = CreateParam(tagCmd, "@tag");
                        tagCmd.Prepare();
                    }

                    for (var t = 0; t < entry.Tags.Count; t++)
                    {
                        var tag = entry.Tags[t];
                        var duplicate = false;
                        for (var prev = 0; prev < t; prev++)
                        {
                            if (string.Equals(entry.Tags[prev], tag, StringComparison.Ordinal))
                            {
                                duplicate = true;
                                break;
                            }
                        }
                        if (duplicate)
                            continue;

                        pTagUuid!.Value = uuidStr;
                        pTagValue!.Value = tag.Length > 255 ? tag[..255] : tag;
                        tagCmd.ExecuteNonQuery();
                    }
                }
            }
        }
        finally
        {
            tagCmd?.Dispose();
        }
    }

    private static bool ShouldDisplayEntry(IncomingEntry entry, int index, Dictionary<string, int>? lastExceptionByHash)
    {
        if (!entry.ShouldDisplayOnIndex)
            return false;
        if (lastExceptionByHash is not null &&
            entry.Type == EntryType.Exception &&
            !string.IsNullOrEmpty(entry.FamilyHash) &&
            lastExceptionByHash.TryGetValue(entry.FamilyHash, out var lastIdx) &&
            lastIdx != index)
        {
            return false;
        }
        return true;
    }

    private static void CollectDistinctTags(string uuidStr, List<string> tags, List<(string Uuid, string Tag)> dest)
    {
        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            var duplicate = false;
            for (var prev = 0; prev < i; prev++)
            {
                if (string.Equals(tags[prev], tag, StringComparison.Ordinal))
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate)
                dest.Add((uuidStr, tag.Length > 255 ? tag[..255] : tag));
        }
    }

    private static DbParameter CreateParam(DbCommand cmd, string name)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        cmd.Parameters.Add(p);
        return p;
    }

    public async Task UpdateAsync(IReadOnlyList<EntryUpdate> updates, CancellationToken ct = default)
    {
        if (updates.Count == 0)
            return;

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var update in updates)
            {
                string? existingJson = null;
                await using (var select = conn.CreateCommand())
                {
                    select.Transaction = tx;
                    select.CommandText = "SELECT content FROM telescope_entries WHERE uuid = @uuid";
                    AddParam(select, "@uuid", update.Uuid.ToString("D"));
                    existingJson = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
                }

                if (existingJson is null)
                    continue;

                var merged = ParseContent(existingJson);
                foreach (var kv in update.Changes)
                    merged[kv.Key] = kv.Value?.DeepClone();

                await using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE telescope_entries SET content = @content WHERE uuid = @uuid";
                    AddParam(upd, "@content", merged.ToJsonString());
                    AddParam(upd, "@uuid", update.Uuid.ToString("D"));
                    await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                foreach (var tag in update.TagsToAdd)
                {
                    await using var tagCmd = conn.CreateCommand();
                    tagCmd.Transaction = tx;
                    tagCmd.CommandText = pg
                        ? "INSERT INTO telescope_entries_tags (entry_uuid, tag) VALUES (@uuid, @tag) ON CONFLICT DO NOTHING"
                        : "INSERT OR IGNORE INTO telescope_entries_tags (entry_uuid, tag) VALUES (@uuid, @tag)";
                    AddParam(tagCmd, "@uuid", update.Uuid.ToString("D"));
                    AddParam(tagCmd, "@tag", tag.Length > 255 ? tag[..255] : tag);
                    await tagCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                foreach (var tag in update.TagsToRemove)
                {
                    await using var delTag = conn.CreateCommand();
                    delTag.Transaction = tx;
                    delTag.CommandText = "DELETE FROM telescope_entries_tags WHERE entry_uuid = @uuid AND tag = @tag";
                    AddParam(delTag, "@uuid", update.Uuid.ToString("D"));
                    AddParam(delTag, "@tag", tag);
                    await delTag.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<EntryResult?> FindAsync(Guid uuid, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

        EntryResult? result = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT sequence, uuid, batch_id, family_hash, should_display_on_index, type, content, created_at
                FROM telescope_entries
                WHERE uuid = @uuid
                """;
            AddParam(cmd, "@uuid", uuid.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                result = ReadEntry(reader);
        }

        if (result is not null)
        {
            await LoadTagsAsync(conn, [result], ct).ConfigureAwait(false);
            if (result.Type == EntryType.Exception && !string.IsNullOrEmpty(result.FamilyHash))
                result.Occurrences = await CountFamilyAsync(conn, result.FamilyHash, ct).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<IReadOnlyList<EntryResult>> GetAsync(string? type, EntryQueryOptions options, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);
        var limit = Math.Clamp(options.Limit <= 0 ? 50 : options.Limit, 1, 200);

        var where = new List<string>();
        await using var cmd = conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(type))
        {
            where.Add("e.type = @type");
            AddParam(cmd, "@type", type);
        }
        if (options.BeforeSequence.HasValue)
        {
            where.Add("e.sequence < @before");
            AddParam(cmd, "@before", options.BeforeSequence.Value);
        }
        if (!string.IsNullOrWhiteSpace(options.FamilyHash))
        {
            where.Add("e.family_hash = @fh");
            AddParam(cmd, "@fh", options.FamilyHash);
        }
        else if (!options.BatchId.HasValue)
        {
            where.Add("e.should_display_on_index = @shown");
            AddParam(cmd, "@shown", pg ? (object)true : 1);
        }
        if (options.BatchId.HasValue)
        {
            where.Add("e.batch_id = @batch_id");
            AddParam(cmd, "@batch_id", options.BatchId.Value.ToString("D"));
        }
        if (!string.IsNullOrWhiteSpace(options.Tag))
        {
            where.Add("EXISTS (SELECT 1 FROM telescope_entries_tags t WHERE t.entry_uuid = e.uuid AND t.tag = @tag)");
            AddParam(cmd, "@tag", options.Tag);
        }

        var whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty;
        cmd.CommandText = $"""
            SELECT e.sequence, e.uuid, e.batch_id, e.family_hash, e.should_display_on_index, e.type, e.content, e.created_at
            FROM telescope_entries e
            {whereSql}
            ORDER BY e.sequence DESC
            LIMIT @limit
            """;
        AddParam(cmd, "@limit", limit);

        var results = new List<EntryResult>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                results.Add(ReadEntry(reader));
        }

        if (results.Count > 0)
        {
            await LoadTagsAsync(conn, results, ct).ConfigureAwait(false);
            await LoadFamilyCountsAsync(conn, results, ct).ConfigureAwait(false);
        }

        return results;
    }

    public async Task<IReadOnlyList<EntryResult>> GetBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        return await GetAsync(type: null, new EntryQueryOptions { BatchId = batchId, Limit = 200 }, ct).ConfigureAwait(false);
    }

    public async Task<int> PruneAsync(DateTimeOffset before, bool keepExceptions = false, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);
        if (!pg)
        {
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var totalDeleted = 0;
        var exceptionFilter = keepExceptions ? " AND type <> 'exception'" : string.Empty;

        while (true)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = pg
                ? $"""
                  WITH chunk AS (
                      SELECT sequence FROM telescope_entries
                      WHERE created_at < @before{exceptionFilter}
                      LIMIT @chunk
                  )
                  DELETE FROM telescope_entries WHERE sequence IN (SELECT sequence FROM chunk)
                  """
                : $"""
                  DELETE FROM telescope_entries
                  WHERE sequence IN (
                      SELECT sequence FROM telescope_entries
                      WHERE created_at < @before{exceptionFilter}
                      LIMIT @chunk
                  )
                  """;
            AddParam(cmd, "@before", pg ? (object)before.UtcDateTime : before.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@chunk", _chunkSize);

            var deleted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            totalDeleted += deleted;
            if (deleted < _chunkSize)
                break;
        }

        return totalDeleted;
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        foreach (var table in new[] { "telescope_entries_tags", "telescope_entries", "telescope_monitoring" })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table}";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<string>> GetMonitoredTagsAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tag FROM telescope_monitoring ORDER BY tag";
        var tags = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            tags.Add(reader.GetString(0));
        return tags;
    }

    public async Task MonitorTagAsync(string tag, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = pg
            ? "INSERT INTO telescope_monitoring (tag) VALUES (@tag) ON CONFLICT DO NOTHING"
            : "INSERT OR IGNORE INTO telescope_monitoring (tag) VALUES (@tag)";
        AddParam(cmd, "@tag", tag.Trim());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task StopMonitoringTagAsync(string tag, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM telescope_monitoring WHERE tag = @tag";
        AddParam(cmd, "@tag", tag.Trim());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ResolveExceptionAsync(Guid uuid, DateTimeOffset resolvedAt, CancellationToken ct = default)
    {
        var existing = await FindAsync(uuid, ct).ConfigureAwait(false);
        if (existing is null || existing.Type != EntryType.Exception)
            return false;

        existing.Content["resolved_at"] = resolvedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE telescope_entries SET content = @content WHERE uuid = @uuid";
        AddParam(cmd, "@content", existing.Content.ToJsonString());
        AddParam(cmd, "@uuid", uuid.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private static async Task<int> CountFamilyAsync(DbConnection conn, string familyHash, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM telescope_entries WHERE family_hash = @fh";
        AddParam(cmd, "@fh", familyHash);
        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task LoadFamilyCountsAsync(DbConnection conn, List<EntryResult> entries, CancellationToken ct)
    {
        var hashes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Type == EntryType.Exception && !string.IsNullOrEmpty(entry.FamilyHash) && seen.Add(entry.FamilyHash))
                hashes.Add(entry.FamilyHash);
        }
        if (hashes.Count == 0)
            return;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var cmd = conn.CreateCommand();
        var placeholders = new string[hashes.Count];
        for (var i = 0; i < hashes.Count; i++)
        {
            var p = $"@fh{i}";
            placeholders[i] = p;
            AddParam(cmd, p, hashes[i]);
        }
        cmd.CommandText = $"SELECT family_hash, COUNT(*) FROM telescope_entries WHERE family_hash IN ({string.Join(", ", placeholders)}) GROUP BY family_hash";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
                counts[reader.GetString(0)] = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        }

        foreach (var entry in entries)
        {
            if (entry.Type == EntryType.Exception && !string.IsNullOrEmpty(entry.FamilyHash) && counts.TryGetValue(entry.FamilyHash, out var c))
                entry.Occurrences = c;
        }
    }

    private static async Task LoadTagsAsync(DbConnection conn, List<EntryResult> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
            return;

        var byUuid = new Dictionary<string, EntryResult>(entries.Count, StringComparer.OrdinalIgnoreCase);
        var placeholders = new string[entries.Count];
        await using var cmd = conn.CreateCommand();
        for (var i = 0; i < entries.Count; i++)
        {
            var uuidStr = entries[i].Uuid.ToString("D");
            byUuid[uuidStr] = entries[i];
            var p = $"@u{i}";
            placeholders[i] = p;
            AddParam(cmd, p, uuidStr);
        }

        cmd.CommandText = $"SELECT entry_uuid, tag FROM telescope_entries_tags WHERE entry_uuid IN ({string.Join(", ", placeholders)}) ORDER BY tag";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var uuidStr = reader.GetString(0);
            if (byUuid.TryGetValue(uuidStr, out var entry))
                entry.Tags.Add(reader.GetString(1));
        }
    }

    private static EntryResult ReadEntry(DbDataReader reader)
    {
        var seq = reader.GetInt64(0);
        var uuid = Guid.Parse(reader.GetString(1));
        var batchId = Guid.Parse(reader.GetString(2));
        var familyHash = reader.IsDBNull(3) ? null : reader.GetString(3);
        var showObj = reader.GetValue(4);
        var show = showObj is bool b ? b : Convert.ToInt64(showObj, CultureInfo.InvariantCulture) != 0;
        var type = reader.GetString(5);
        var contentJson = reader.GetString(6);
        var createdObj = reader.IsDBNull(7) ? null : reader.GetValue(7);
        var createdAt = createdObj switch
        {
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            DateTimeOffset dto => dto,
            string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) => parsed,
            _ => DateTimeOffset.UtcNow,
        };

        return new EntryResult
        {
            Sequence = seq,
            Uuid = uuid,
            BatchId = batchId,
            FamilyHash = familyHash,
            ShouldDisplayOnIndex = show,
            Type = type,
            Content = ParseContent(contentJson),
            CreatedAt = createdAt,
        };
    }

    private static JsonObject ParseContent(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static readonly string[] PostgresSchemaSql =
    [
        """
        CREATE TABLE IF NOT EXISTS telescope_entries (
            sequence BIGSERIAL PRIMARY KEY,
            uuid VARCHAR(36) NOT NULL UNIQUE,
            batch_id VARCHAR(36) NOT NULL,
            family_hash VARCHAR(255) NULL,
            should_display_on_index BOOLEAN NOT NULL DEFAULT TRUE,
            type VARCHAR(20) NOT NULL,
            content TEXT NOT NULL,
            created_at TIMESTAMPTZ NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS telescope_entries_batch_id_index ON telescope_entries (batch_id);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_family_hash_index ON telescope_entries (family_hash);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_created_at_index ON telescope_entries (created_at);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_type_should_display_on_index_index ON telescope_entries (type, should_display_on_index);",
        """
        CREATE TABLE IF NOT EXISTS telescope_entries_tags (
            entry_uuid VARCHAR(36) NOT NULL REFERENCES telescope_entries (uuid) ON DELETE CASCADE,
            tag VARCHAR(255) NOT NULL,
            PRIMARY KEY (entry_uuid, tag)
        );
        """,
        "CREATE INDEX IF NOT EXISTS telescope_entries_tags_tag_index ON telescope_entries_tags (tag);",
        """
        CREATE TABLE IF NOT EXISTS telescope_monitoring (
            tag VARCHAR(255) PRIMARY KEY
        );
        """,
    ];

    private static readonly string[] SqliteSchemaSql =
    [
        """
        CREATE TABLE IF NOT EXISTS telescope_entries (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            uuid TEXT NOT NULL UNIQUE,
            batch_id TEXT NOT NULL,
            family_hash TEXT NULL,
            should_display_on_index INTEGER NOT NULL DEFAULT 1,
            type TEXT NOT NULL,
            content TEXT NOT NULL,
            created_at TEXT NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS telescope_entries_batch_id_index ON telescope_entries (batch_id);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_family_hash_index ON telescope_entries (family_hash);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_created_at_index ON telescope_entries (created_at);",
        "CREATE INDEX IF NOT EXISTS telescope_entries_type_should_display_on_index_index ON telescope_entries (type, should_display_on_index);",
        """
        CREATE TABLE IF NOT EXISTS telescope_entries_tags (
            entry_uuid TEXT NOT NULL REFERENCES telescope_entries (uuid) ON DELETE CASCADE,
            tag TEXT NOT NULL,
            PRIMARY KEY (entry_uuid, tag)
        );
        """,
        "CREATE INDEX IF NOT EXISTS telescope_entries_tags_tag_index ON telescope_entries_tags (tag);",
        """
        CREATE TABLE IF NOT EXISTS telescope_monitoring (
            tag TEXT PRIMARY KEY
        );
        """,
    ];
}
