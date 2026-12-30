using System.Data;
using System.Data.Common;
using System.Globalization;
using Gloaming.Messaging;
using Gloaming.Messaging.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MessagingThroughput;

internal sealed class SqlServerDb(string host, int port) : Db
{
    private string Conn(string database) =>
        $"Server={host},{port};User Id=sa;Password={Containers.Password};Database={database};TrustServerCertificate=True;Max Pool Size=90;Application Name=bench;Command Timeout=60;";

    public override DbConnection Create() => new SqlConnection(Conn(Database));

    public override DbConnection Admin() => new SqlConnection(Conn("master") + "Pooling=false;");

    public override void ClearPools() => SqlConnection.ClearAllPools();

    private async Task AdminAsync(string sql)
    {
        await using var c = Admin();
        await c.OpenAsync();
        await ExecAsync(c, sql);
    }

    public override async Task CreateAsync(string database)
    {
        await DropAsync(database);
        await AdminAsync($"CREATE DATABASE [{database}]");
        // Simple recovery: the log of a long run is reused. The bytes that each change logs are the
        // same.
        await AdminAsync($"ALTER DATABASE [{database}] SET RECOVERY SIMPLE");
        Database = database;
        await ExecAsync("CREATE SCHEMA bench");
        await ExecAsync(SqlServerMessagingSchema.CreateOutboxTableSql(Outbox));
        await ExecAsync(SqlServerMessagingSchema.CreateInboxTableSql(Inbox));
        await ExecAsync(
            "CREATE TABLE bench.orders (id uniqueidentifier PRIMARY KEY, amount decimal(12,2) NOT NULL, placed_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET())"
        );
        await ExecAsync(
            "CREATE TABLE bench.effects (id uniqueidentifier PRIMARY KEY, amount decimal(12,2) NOT NULL, done_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET())"
        );
    }

    public override async Task DropAsync(string database)
    {
        ClearPools();
        await AdminAsync(
            $"IF DB_ID('{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END"
        );
    }

    private static string File(string template) => $"/var/opt/mssql/data/{template}.bak";

    public override async Task SaveTemplateAsync(string template)
    {
        await SettleAsync();
        await AdminAsync(
            $"BACKUP DATABASE [{Database}] TO DISK='{File(template)}' WITH INIT, FORMAT, COMPRESSION"
        );
        await AdminAsync(
            $"IF OBJECT_ID('master.dbo.perf_templates') IS NULL CREATE TABLE master.dbo.perf_templates (name sysname PRIMARY KEY, source sysname); DELETE master.dbo.perf_templates WHERE name='{template}'; INSERT master.dbo.perf_templates VALUES ('{template}','{Database}')"
        );
    }

    public override async Task<bool> HasTemplateAsync(string template)
    {
        await using var c = Admin();
        await c.OpenAsync();
        if (
            (
                await RowsAsync(
                    c,
                    "SELECT 1 WHERE OBJECT_ID('master.dbo.perf_templates') IS NOT NULL"
                )
            ).Count == 0
        )
            return false;

        return (
                await RowsAsync(
                    c,
                    $"SELECT 1 FROM master.dbo.perf_templates WHERE name='{template}'"
                )
            ).Count > 0;
    }

    public override async Task CloneAsync(string template, string database)
    {
        await DropAsync(database);
        string source;
        await using (var c = Admin())
        {
            await c.OpenAsync();
            source = (string)
                (
                    await RowsAsync(
                        c,
                        $"SELECT source FROM master.dbo.perf_templates WHERE name='{template}'"
                    )
                )[0][0]!;
        }

        await AdminAsync(
            $"RESTORE DATABASE [{database}] FROM DISK='{File(template)}' WITH MOVE '{source}' TO '/var/opt/mssql/data/{database}.mdf', MOVE '{source}_log' TO '/var/opt/mssql/data/{database}_log.ldf', REPLACE"
        );
        Database = database;
        await ExecAsync("CHECKPOINT");
    }

    private const string Body =
        "CONCAT('{\"orderId\":\"', LOWER(CONVERT(char(36), NEWID())), '\",\"body\":\"', LOWER(CONVERT(varchar(max), CRYPT_GEN_RANDOM(448), 2)), '\"}')";

    private async Task FillAsync(int rows, Func<int, int, string> sql)
    {
        const int chunk = 50_000;
        for (int from = 0; from < rows; from += chunk)
            await ExecAsync(sql(from, Math.Min(chunk, rows - from)));
    }

    public override async Task FillOutboxAsync(int pending)
    {
        await FillAsync(pending, (from, count) =>
            $"""
                DECLARE @base datetimeoffset(7) = DATEADD(hour, -1, SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00'));
                INSERT INTO bench.outbox (message_id, route_key, message_name, schema_version, payload, queued_at, available_at, attempts)
                SELECT NEWID(), N'{Route}', N'orders.placed', 1, {Body}, t, t, 0
                FROM (SELECT DATEADD(microsecond, (value % 10000) * 100, DATEADD(second, value / 10000, @base)) AS t FROM GENERATE_SERIES({from
                    + 1}, {from + count})) s
                """
        );
        await ExecAsync("UPDATE STATISTICS bench.outbox");
    }

    public override async Task FillFinishedAsync(int rows)
    {
        await FillAsync(rows, (from, count) =>
            $"""
                DECLARE @base datetimeoffset(7) = DATEADD(day, -10, SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00'));
                INSERT INTO bench.outbox (message_id, route_key, message_name, schema_version, payload, queued_at, available_at, dispatched_at, attempts, revision)
                SELECT NEWID(), N'{Route}', N'orders.placed', 1, {Body}, t, t, DATEADD(millisecond, 50, t), 1, 2
                FROM (SELECT DATEADD(millisecond, value * 700, @base) AS t FROM GENERATE_SERIES({from
                    + 1}, {from + count})) s
                """
        );
        await ExecAsync("UPDATE STATISTICS bench.outbox");
    }

    public override async Task FillInboxAsync(int pending)
    {
        await FillAsync(pending, (from, count) =>
            $"""
                DECLARE @base datetimeoffset(7) = DATEADD(hour, -1, SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00'));
                INSERT INTO bench.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
                SELECT N'{Subscription}', N'{Producer}', NEWID(), N'orders.placed', 1, {Body}, t, t
                FROM (SELECT DATEADD(microsecond, (value % 10000) * 100, DATEADD(second, value / 10000, @base)) AS t FROM GENERATE_SERIES({from
                    + 1}, {from + count})) s
                """
        );
        await ExecAsync("UPDATE STATISTICS bench.inbox");
    }

    public override Task SettleAsync() => ExecAsync("CHECKPOINT");

    private static readonly string[] Benign =
    [
        "SLEEP%",
        "LAZYWRITER%",
        "BROKER%",
        "XE_%",
        "SQLTRACE%",
        "CHECKPOINT_QUEUE",
        "REQUEST_FOR_DEADLOCK_SEARCH",
        "LOGMGR_QUEUE",
        "DIRTY_PAGE_POLL",
        "HADR_%",
        "DISPATCHER_QUEUE%",
        "FT_%",
        "CLR_%",
        "WAITFOR",
        "QDS_%",
        "SP_SERVER_DIAGNOSTICS%",
        "PVS_%",
        "ONDEMAND_TASK_QUEUE",
        "PREEMPTIVE_%",
        "SOS_WORK_DISPATCHER",
        "PARALLEL_REDO%",
        "REDO_THREAD%",
        "KSOURCE_WAKEUP",
        "VDI_%",
        "STARTUP_DEPENDENCY%",
        "PWAIT_%",
        "BACKUP%",
        "WAIT_XTP%",
    ];

    public override async Task<Counters> CountersAsync()
    {
        await using var c = Admin();
        await c.OpenAsync();
        var counters = new Counters();
        async Task Add(string sql)
        {
            foreach (var row in await RowsAsync(c, sql))
                counters[((string)row[0]!).Trim()] = Convert.ToDouble(
                    row[1] ?? 0d,
                    CultureInfo.InvariantCulture
                );
        }

        await Add(
            $"""
            SELECT CASE RTRIM(counter_name) WHEN 'Write Transactions/sec' THEN 'commits' WHEN 'Log Flushes/sec' THEN 'logFlushes' WHEN 'Log Bytes Flushed/sec' THEN 'logBytes' END, cntr_value
            FROM sys.dm_os_performance_counters WHERE instance_name='{Database}' AND counter_name IN ('Write Transactions/sec','Log Flushes/sec','Log Bytes Flushed/sec')
            UNION ALL SELECT CASE RTRIM(counter_name) WHEN 'Page lookups/sec' THEN 'buffers' WHEN 'Batch Requests/sec' THEN 'batches' WHEN 'Table Lock Escalations/sec' THEN 'lockEscalations' WHEN 'SQL Compilations/sec' THEN 'compilations' WHEN 'Page Splits/sec' THEN 'pageSplits' END, cntr_value
            FROM sys.dm_os_performance_counters WHERE counter_name IN ('Page lookups/sec','Batch Requests/sec','Table Lock Escalations/sec','SQL Compilations/sec','Page Splits/sec')
            UNION ALL SELECT CASE RTRIM(counter_name) WHEN 'Number of Deadlocks/sec' THEN 'deadlocks' WHEN 'Lock Waits/sec' THEN 'lockWaits' END, cntr_value
            FROM sys.dm_os_performance_counters WHERE instance_name='_Total' AND counter_name IN ('Number of Deadlocks/sec','Lock Waits/sec')
            """
        );
        string benign = string.Join(
            " AND ",
            Benign.Select(b => $"wait_type NOT LIKE '{b.Replace("_", "[_]")}'")
        );
        await Add(
            $"SELECT 'w:' + wait_type, wait_time_ms FROM sys.dm_os_wait_stats WHERE waiting_tasks_count > 0 AND {benign}"
        );
        await Add(
            $"SELECT 'n:' + wait_type, waiting_tasks_count FROM sys.dm_os_wait_stats WHERE waiting_tasks_count > 0 AND {benign}"
        );
        return counters;
    }

    public override async Task<Dictionary<string, object>> SizesAsync(string table)
    {
        var result = new Dictionary<string, object>();
        foreach (
            var r in await RowsAsync(
                $"""
                SELECT ISNULL(i.name,'heap'), s.alloc_unit_type_desc, s.page_count, s.record_count, s.ghost_record_count, CAST(s.avg_fragmentation_in_percent AS float), CAST(s.avg_page_space_used_in_percent AS float)
                FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('bench.{table}'), NULL, NULL, 'DETAILED') s
                JOIN sys.indexes i ON i.object_id=s.object_id AND i.index_id=s.index_id WHERE s.index_level=0 AND s.page_count>0
                """
            )
        )
            result[$"{r[0]}/{r[1]}"] =
                $"pages={r[2]} records={r[3]} ghosts={r[4]} frag={r[5]:F0}% fill={r[6]:F0}%";
        return result;
    }

    public override IOutbox<Store> NewOutbox() => new SqlServerOutbox<Store>(Outbox);

    public override IInbox<Store> NewInbox() => new SqlServerInbox<Store>(Inbox);

    public override void AddDispatcher<TStore, TPublisher>(IServiceCollection services) =>
        services.AddSqlServerOutboxDispatcher<TStore, TPublisher>(
            Outbox,
            new OutboxDispatchOptions()
        );

    public override void AddInboxProcessor(IServiceCollection services) =>
        services.AddSqlServerInboxProcessor<Store>(Inbox, TimeSpan.FromSeconds(1));

    public override void AddEf(IServiceCollection services) =>
        services.AddDbContext<BenchContext>(o => o.UseSqlServer(Conn(Database)));

    public override Task<int> RetainAsync(
        DbTransaction tx,
        DateTimeOffset before,
        int batch,
        CancellationToken token
    ) =>
        SqlServerOutboxRetention.DeleteDispatchedBatchAsync(
            tx,
            Outbox,
            Route,
            before,
            batch,
            token
        );

    public override string BatchClaim(int batch) => $"""
        DECLARE @now datetimeoffset(7) = SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00');
        WITH candidate AS (
            SELECT TOP ({batch}) claimed.*
            FROM (
                SELECT TOP (9223372036854775807) message_id, available_at, queued_at
                FROM [bench].[outbox] WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= @now
                  AND (lease_until IS NULL OR lease_until <= @now)
                ORDER BY available_at, queued_at, message_id
            ) AS pending
            JOIN [bench].[outbox] AS claimed WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK)
                ON claimed.message_id = pending.message_id
            WHERE claimed.dispatched_at IS NULL AND claimed.dead_lettered_at IS NULL
              AND claimed.available_at <= @now AND (claimed.lease_until IS NULL OR claimed.lease_until <= @now)
            ORDER BY pending.available_at, pending.queued_at, pending.message_id
        )
        UPDATE candidate
        SET lease_token = @token, lease_until = DATEADD(second, 30, @now), attempts = attempts + 1, revision = revision + 1
        OUTPUT inserted.message_id, inserted.route_key, inserted.message_name, inserted.schema_version,
               inserted.payload, inserted.tenant_key, inserted.correlation_id, inserted.causation_id,
               inserted.trace_parent, inserted.trace_state, inserted.failure_count, inserted.failures_since_redrive;
        """;

    public override string BatchComplete => """
        DECLARE @now datetimeoffset(7) = SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00');
        UPDATE outgoing SET dispatched_at = @now, lease_token = NULL, lease_until = NULL, revision = revision + 1
        FROM (SELECT DISTINCT CAST(value AS uniqueidentifier) AS message_id FROM OPENJSON(@ids)) AS done
        INNER LOOP JOIN [bench].[outbox] AS outgoing WITH (ROWLOCK, FORCESEEK) ON outgoing.message_id = done.message_id
        WHERE outgoing.lease_token = @token OPTION (MAXDOP 1);
        """;

    public override void BatchClaimParameters(DbCommand command, Guid token) =>
        ((SqlCommand)command).Parameters.Add("@token", SqlDbType.UniqueIdentifier).Value = token;

    public override void BatchCompleteParameters(DbCommand command, Guid token, List<Guid> ids)
    {
        ((SqlCommand)command).Parameters.Add("@token", SqlDbType.UniqueIdentifier).Value = token;
        ((SqlCommand)command).Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value =
            System.Text.Json.JsonSerializer.Serialize(ids);
    }
}
