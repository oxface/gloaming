using System.Data.Common;
using System.Globalization;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MessagingThroughput;

internal sealed class PostgresDb(string host, int port) : Db
{
    private string Conn(string database) =>
        $"Host={host};Port={port};Username=postgres;Password={Containers.Password};Database={database};Maximum Pool Size=90;Application Name=bench;Command Timeout=60;";

    public override DbConnection Create() => new NpgsqlConnection(Conn(Database));

    public override DbConnection Admin() =>
        new NpgsqlConnection(Conn("postgres") + "Pooling=false;");

    public override void ClearPools() => NpgsqlConnection.ClearAllPools();

    private async Task AdminAsync(string sql)
    {
        await using var c = Admin();
        await c.OpenAsync();
        await ExecAsync(c, sql);
    }

    public override async Task CreateAsync(string database)
    {
        await DropAsync(database);
        await AdminAsync($"CREATE DATABASE {database}");
        Database = database;
        await ExecAsync("CREATE SCHEMA bench");
        await ExecAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await ExecAsync(PostgresMessagingSchema.CreateInboxTableSql(Inbox));
        await ExecAsync(
            "CREATE TABLE bench.orders (id uuid PRIMARY KEY, amount numeric(12,2) NOT NULL, placed_at timestamptz NOT NULL DEFAULT now())"
        );
        await ExecAsync(
            "CREATE TABLE bench.effects (id uuid PRIMARY KEY, amount numeric(12,2) NOT NULL, done_at timestamptz NOT NULL DEFAULT now())"
        );
    }

    public override async Task DropAsync(string database)
    {
        ClearPools();
        await AdminAsync($"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
    }

    public override async Task SaveTemplateAsync(string template)
    {
        await SettleAsync();
        ClearPools();
        await AdminAsync($"DROP DATABASE IF EXISTS {template} WITH (FORCE)");
        await AdminAsync($"ALTER DATABASE {Database} RENAME TO {template}");
        Database = template;
    }

    public override async Task<bool> HasTemplateAsync(string template)
    {
        await using var c = Admin();
        await c.OpenAsync();
        return (await RowsAsync(c, $"SELECT 1 FROM pg_database WHERE datname='{template}'")).Count
            > 0;
    }

    public override async Task CloneAsync(string template, string database)
    {
        await DropAsync(database);
        await AdminAsync($"CREATE DATABASE {database} TEMPLATE {template} STRATEGY FILE_COPY");
        await AdminAsync("CHECKPOINT");
        Database = database;
    }

    // The columns that the shipped enqueue writes, with arrival times one after another.
    private const string Body =
        "jsonb_build_object('orderId', gen_random_uuid(), 'body', (SELECT string_agg(encode(sha512((i::text || ':' || k || random()::text)::bytea), 'hex'), '') FROM generate_series(1,7) k))";

    public override async Task FillOutboxAsync(int pending)
    {
        await ExecAsync(
            $"""
            INSERT INTO bench.outbox (message_id, route_key, message_name, schema_version, payload, queued_at, available_at, attempts)
            SELECT gen_random_uuid(), '{Route}', 'orders.placed', 1, {Body},
                   now() - interval '1 hour' + i * interval '100 microseconds', now() - interval '1 hour' + i * interval '100 microseconds', 0
            FROM generate_series(1, {pending}) i
            """
        );
        await ExecAsync("VACUUM ANALYZE bench.outbox");
    }

    public override async Task FillFinishedAsync(int rows)
    {
        await ExecAsync(
            $"""
            INSERT INTO bench.outbox (message_id, route_key, message_name, schema_version, payload, queued_at, available_at, dispatched_at, attempts, revision)
            SELECT gen_random_uuid(), '{Route}', 'orders.placed', 1, {Body},
                   t, t, t + interval '50 milliseconds', 1, 2
            FROM (SELECT i, now() - interval '10 days' + i * interval '700 milliseconds' AS t FROM generate_series(1, {rows}) i) s
            """
        );
        await ExecAsync("VACUUM ANALYZE bench.outbox");
    }

    public override async Task FillInboxAsync(int pending)
    {
        await ExecAsync(
            $"""
            INSERT INTO bench.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            SELECT '{Subscription}', '{Producer}', gen_random_uuid(), 'orders.placed', 1, {Body},
                   now() - interval '1 hour' + i * interval '100 microseconds', now() - interval '1 hour' + i * interval '100 microseconds'
            FROM generate_series(1, {pending}) i
            """
        );
        await ExecAsync("VACUUM ANALYZE bench.inbox");
    }

    public override Task SettleAsync() => ExecAsync("CHECKPOINT");

    public override async Task<Counters> CountersAsync()
    {
        // A backend reports its statistics when it exits, so the pool is emptied first.
        ClearPools();
        await Task.Delay(700);
        await using var c = Admin();
        await c.OpenAsync();
        var counters = new Counters();
        foreach (
            var row in await RowsAsync(
                c,
                $"""
                SELECT 'commits', xact_commit::float8 FROM pg_stat_database WHERE datname='{Database}'
                UNION ALL SELECT 'rollbacks', xact_rollback FROM pg_stat_database WHERE datname='{Database}'
                UNION ALL SELECT 'buffers', blks_hit + blks_read FROM pg_stat_database WHERE datname='{Database}'
                UNION ALL SELECT 'buffersRead', blks_read FROM pg_stat_database WHERE datname='{Database}'
                UNION ALL SELECT 'deadlocks', deadlocks FROM pg_stat_database WHERE datname='{Database}'
                UNION ALL SELECT 'walBytes', pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')::float8
                UNION ALL SELECT 'walFpi', wal_fpi FROM pg_stat_wal
                UNION ALL SELECT 'walSyncs', sum(fsyncs) FROM pg_stat_io WHERE object='wal'
                UNION ALL SELECT 'checkpoints', num_timed + num_requested FROM pg_stat_checkpointer
                """
            )
        )
            counters[(string)row[0]!] = Convert.ToDouble(
                row[1] ?? 0d,
                CultureInfo.InvariantCulture
            );
        return counters;
    }

    public override async Task<Dictionary<string, object>> SizesAsync(string table)
    {
        await Task.Delay(300);
        var s = (
            await RowsAsync(
                $"""
                SELECT pg_relation_size(c.oid), pg_indexes_size(c.oid), s.n_dead_tup, s.n_live_tup, s.autovacuum_count
                FROM pg_class c JOIN pg_stat_user_tables s ON s.relid = c.oid WHERE c.oid = 'bench.{table}'::regclass
                """
            )
        )[0];
        var result = new Dictionary<string, object>
        {
            ["heapMB"] = Math.Round((long)s[0]! / 1048576.0, 1),
            ["indexMB"] = Math.Round((long)s[1]! / 1048576.0, 1),
            ["deadTuples"] = s[2]!,
            ["liveTuples"] = s[3]!,
            ["autovacuums"] = s[4]!,
        };
        foreach (
            var i in await RowsAsync(
                $"SELECT indexrelid::regclass::text, pg_relation_size(indexrelid) FROM pg_index WHERE indrelid='bench.{table}'::regclass"
            )
        )
            result["ix:" + i[0]] = Math.Round((long)i[1]! / 1048576.0, 1);
        return result;
    }

    public override IOutbox<Store> NewOutbox() => new PostgresOutbox<Store>(Outbox);

    public override IInbox<Store> NewInbox() => new PostgresInbox<Store>(Inbox, 2 * 1024 * 1024);

    public override void AddDispatcher<TStore, TPublisher>(IServiceCollection services) =>
        services.AddPostgresOutboxDispatcher<TStore, TPublisher>(
            Outbox,
            new OutboxDispatchOptions()
        );

    public override void AddInboxProcessor(IServiceCollection services) =>
        services.AddPostgresInboxProcessor<Store>(Inbox, TimeSpan.FromSeconds(1));

    public override void AddEf(IServiceCollection services) =>
        services.AddDbContext<BenchContext>(o => o.UseNpgsql(Conn(Database)));

    public override Task<int> RetainAsync(
        DbTransaction tx,
        DateTimeOffset before,
        int batch,
        CancellationToken token
    ) =>
        PostgresOutboxRetention.DeleteDispatchedBatchAsync(tx, Outbox, Route, before, batch, token);

    // The shipped claim with another LIMIT; one token for the whole batch.
    public override string BatchClaim(int batch) => $"""
        WITH candidate AS (
            SELECT message_id FROM "bench"."outbox"
            WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
              AND (lease_until IS NULL OR lease_until <= statement_timestamp())
            ORDER BY available_at, queued_at, message_id
            FOR UPDATE SKIP LOCKED LIMIT {batch}
        )
        UPDATE "bench"."outbox" AS outgoing
        SET lease_token = @token, lease_until = statement_timestamp() + interval '30 seconds',
            attempts = outgoing.attempts + 1, revision = outgoing.revision + 1
        FROM candidate WHERE outgoing.message_id = candidate.message_id
        RETURNING outgoing.message_id, route_key, message_name, schema_version, payload, tenant_key,
                  correlation_id, causation_id, trace_parent, trace_state, failure_count, failures_since_redrive
        """;

    public override string BatchComplete => """
        UPDATE "bench"."outbox"
        SET dispatched_at = clock_timestamp(), lease_token = NULL, lease_until = NULL, revision = revision + 1
        WHERE message_id = ANY(@ids) AND lease_token = @token
        """;

    public override void BatchClaimParameters(DbCommand command, Guid token) =>
        ((NpgsqlCommand)command).Parameters.AddWithValue("token", token);

    public override void BatchCompleteParameters(DbCommand command, Guid token, List<Guid> ids)
    {
        ((NpgsqlCommand)command).Parameters.AddWithValue("token", token);
        ((NpgsqlCommand)command).Parameters.AddWithValue("ids", ids.ToArray());
    }
}
