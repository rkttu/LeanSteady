using System.Text.Json;
using Npgsql;

internal static class Compatibility
{
    public static async Task<object> ReadServerAsync(NpgsqlDataSource source, CancellationToken token)
    {
        await using var sql = await source.OpenConnectionAsync(token);
        const string query = """
            SELECT version(), system_identifier::text, pg_postmaster_start_time(),
                   current_setting('fsync'), current_setting('synchronous_commit'),
                   current_setting('full_page_writes'), current_setting('wal_sync_method'),
                   current_setting('shared_memory_type'), current_setting('dynamic_shared_memory_type'),
                   current_setting('shared_buffers'), (SELECT sum(allocated_size)::bigint FROM pg_shmem_allocations),
                   (SELECT count(*)::int FROM "__EFMigrationsHistory")
            FROM pg_control_system()
            """;
        await using var cmd = new NpgsqlCommand(query, sql);
        await using var row = await cmd.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) throw new InvalidOperationException("Missing PostgreSQL settings.");
        return new
        {
            Version = row.GetString(0), ClusterId = row.GetString(1), StartedAt = row.GetDateTime(2),
            Fsync = row.GetString(3), SynchronousCommit = row.GetString(4), FullPageWrites = row.GetString(5),
            WalSyncMethod = row.GetString(6), SharedMemoryType = row.GetString(7),
            DynamicSharedMemoryType = row.GetString(8), SharedBuffers = row.GetString(9),
            AllocatedSharedMemoryBytes = row.GetInt64(10), MigrationCount = row.GetInt32(11)
        };
    }

    public static async Task<object> RunAsync(NpgsqlDataSource source, CancellationToken requestToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var writer = await source.OpenConnectionAsync(token);
        await using var contender = await source.OpenConnectionAsync(token);
        await using var observer = await source.OpenConnectionAsync(token);
        Guid id = Guid.NewGuid();
        string probe = "parallel_probe_" + id.ToString("N");
        const string select = "SELECT body FROM notes WHERE id = @id";
        const string fsyncs = "SELECT COALESCE(sum(fsyncs),0)::bigint FROM pg_stat_io WHERE object = 'wal'";
        var before = (string)(await RunScalarAsync(observer, "SELECT pg_current_wal_flush_lsn()::text", token))!;
        long fsyncBefore = (long)(await RunScalarAsync(observer, fsyncs, token))!;
        try
        {
            await using (var tx = await writer.BeginTransactionAsync(token))
            {
                await ExecuteAsync(writer, "INSERT INTO notes(id, body) VALUES (@id, 'committed')", token, id);
                Require(await RunScalarAsync(contender, select, token, id) is null, "dirty read");
                await tx.CommitAsync(token);
            }
            Require((string?)await RunScalarAsync(contender, select, token, id) == "committed", "commit visibility");

            await using (var tx = await writer.BeginTransactionAsync(token))
            {
                await ExecuteAsync(writer, "UPDATE notes SET body = 'rolled back' WHERE id = @id", token, id);
                await tx.RollbackAsync(token);
            }
            Require((string?)await RunScalarAsync(contender, select, token, id) == "committed", "rollback visibility");

            await using (var tx = await writer.BeginTransactionAsync(token))
            {
                await RunScalarAsync(writer, select + " FOR UPDATE", token, id);
                string state;
                try
                {
                    await RunScalarAsync(contender, select + " FOR UPDATE NOWAIT", token, id);
                    throw new InvalidOperationException("The row lock did not reject NOWAIT.");
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    state = e.SqlState;
                }
                Require(state == "55P03", "lock SQLSTATE");

                Task<int> update = ExecuteAsync(contender, "UPDATE notes SET body = 'unblocked' WHERE id = @id", token, id);
                int blockers = 0;
                for (int attempt = 0; attempt < 40 && blockers == 0 && !update.IsCompleted; attempt++)
                {
                    blockers = (int)(await RunScalarAsync(observer, "SELECT cardinality(pg_blocking_pids(@pid))",
                        token, pid: contender.ProcessID))!;
                    if (blockers == 0) await Task.Delay(25, token);
                }
                Require(blockers > 0 && !update.IsCompleted, "observable concurrent row-lock wait");
                await tx.CommitAsync(token);
                Require(await update == 1, "unblocked update");
            }

            Require((string?)await RunScalarAsync(observer, select, token, id) == "unblocked", "lock release visibility");

            // Use a short-lived regular table so parallel workers can see it and WAL remains enabled.
            await ExecuteAsync(observer, $"CREATE TABLE {probe} (value int) WITH (parallel_workers=2)", token);
            await ExecuteAsync(observer, $"INSERT INTO {probe} SELECT generate_series(1, 50000)", token);
            await ExecuteAsync(observer, $"ANALYZE {probe}", token);
            await ExecuteAsync(observer, "SET min_parallel_table_scan_size=0; SET parallel_setup_cost=0; SET parallel_tuple_cost=0; SET max_parallel_workers_per_gather=2", token);
            string plan = (string)(await RunScalarAsync(observer,
                $"EXPLAIN (ANALYZE, FORMAT JSON) SELECT sum(value) FROM {probe}", token))!;
            using var json = JsonDocument.Parse(plan);
            var gather = json.RootElement[0].GetProperty("Plan").GetProperty("Plans")[0];
            int launched = gather.TryGetProperty("Workers Launched", out var workers) ? workers.GetInt32() : 0;

            await ExecuteAsync(observer, "CHECKPOINT", token);
            await ExecuteAsync(observer, "SELECT pg_stat_force_next_flush(); SELECT pg_stat_clear_snapshot()", token);
            var after = (string)(await RunScalarAsync(observer, "SELECT pg_current_wal_flush_lsn()::text", token))!;
            long walBytes = (long)(await RunScalarAsync(observer,
                "SELECT pg_wal_lsn_diff(pg_current_wal_flush_lsn(), CAST(@lsn AS pg_lsn))::bigint", token, lsn: before))!;
            long fsyncAfter = (long)(await RunScalarAsync(observer, fsyncs, token))!;
            Require(walBytes > 0, "WAL flush advancement");
            return new
            {
                Commit = true, Rollback = true, LockSqlState = "55P03", ObservedWait = true,
                BackendPids = new[] { writer.ProcessID, contender.ProcessID, observer.ProcessID },
                WalBefore = before, WalAfter = after, WalFlushedBytes = walBytes,
                WalFsyncsBefore = fsyncBefore, WalFsyncsAfter = fsyncAfter, ParallelWorkersLaunched = launched
            };
        }
        finally
        {
            // Clean up only the fixture created by this request, even if the caller disconnects.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ExecuteAsync(observer, $"DROP TABLE IF EXISTS {probe}", cleanup.Token);
            await ExecuteAsync(observer, "DELETE FROM notes WHERE id = @id", cleanup.Token, id);
        }
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token, Guid? id = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (id is Guid value) command.Parameters.AddWithValue("id", value);
        return await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<object?> RunScalarAsync(NpgsqlConnection connection, string sql, CancellationToken token,
        Guid? id = null, int? pid = null, string? lsn = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (id is Guid value) command.Parameters.AddWithValue("id", value);
        if (pid is int backend) command.Parameters.AddWithValue("pid", backend);
        if (lsn is not null) command.Parameters.AddWithValue("lsn", lsn);
        return await command.ExecuteScalarAsync(token);
    }

    private static void Require(bool observed, string condition)
    {
        if (!observed) throw new InvalidOperationException($"PostgreSQL probe failed: {condition}.");
    }
}
