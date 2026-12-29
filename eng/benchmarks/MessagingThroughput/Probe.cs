using System.Data;
using Gloaming.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MessagingThroughput;

internal static class Probe
{
    // Per operation, on a warmed connection pool: round trips, commits, buffers or page lookups,
    // and log bytes.
    public static async Task<Dictionary<string, object>> OperationsAsync(
        Db direct,
        Func<int, Db> through,
        CountingProxy proxy
    )
    {
        var result = new Dictionary<string, object>();
        await direct.CloneAsync("tpl_pending_10000", "work");
        await direct.FillInboxAsync(5000);
        var db = through(proxy.Port);
        db.Database = "work";
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(new Attempts());
        services.AddSingleton(new InboxTimes());
        services.AddSingleton(new HandlerWork(WorkKind.Nothing));
        services.AddSingleton(new NoopPublisher(new Sink(20_000)));
        services.AddLogging();
        db.AddDispatcher<Store, NoopPublisher>(services);
        db.AddInboxProcessor(services);
        services.AddInboxHandler<Store, BenchHandler>(Db.Subscription);
        services.AddScoped<StepState>();
        services.AddScoped<IOutboxConnectionSource<Store>, PlainConnectionSource>();
        services.AddScoped<IInboxTransactionSource<Store>, PlainTransactionSource>();
        await using var provider = services.BuildServiceProvider();
        var outbox = db.NewOutbox();
        var inbox = db.NewInbox();
        IncomingMessage? repeat = null;

        async Task Receive(IncomingMessage message)
        {
            await using var c = await db.OpenAsync();
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await inbox.ReceiveAsync(tx, Db.Subscription, message);
            await tx.CommitAsync();
        }

        IncomingMessage Incoming()
        {
            var m = Producing.Message(Guid.NewGuid());
            return new IncomingMessage(
                m.MessageId,
                Db.Producer,
                m.MessageName,
                m.SchemaVersion,
                m.Payload
            );
        }

        async Task Measure(string name, int count, Func<Task> operation)
        {
            for (int i = 0; i < 5; i++)
                await operation();
            var before = await direct.CountersAsync();
            // The counter reading empties the pools; one more operation opens the connection again.
            await operation();
            proxy.Turns = 0;
            long outBytes = proxy.BytesOut,
                inBytes = proxy.BytesIn;
            for (int i = 0; i < count; i++)
                await operation();
            int turns = proxy.Turns;
            var diff = Counters.Diff(before, await direct.CountersAsync());
            var row = new Dictionary<string, object>
            {
                ["roundTrips"] = Math.Round(turns / (double)count, 2),
                ["bytesOut"] = (proxy.BytesOut - outBytes) / count,
                ["bytesIn"] = (proxy.BytesIn - inBytes) / count,
            };
            foreach (
                string key in new[]
                {
                    "commits",
                    "buffers",
                    "walBytes",
                    "walSyncs",
                    "logBytes",
                    "logFlushes",
                    "batches",
                }
            )
                if (diff.TryGetValue(key, out double d))
                    row[key] = Math.Round(d / (count + 1), 2);
            result[name] = row;
        }

        const int n = 60;
        await Measure("enqueue1", n, async () =>
        {
            Guid o = Guid.NewGuid();
            await Producing.PlaceAsync(db, outbox, [Producing.Message(o)], o, default);
        });
        await Measure("enqueue4", n, async () =>
        {
            Guid o = Guid.NewGuid();
            await Producing.PlaceAsync(
                db,
                outbox,
                [.. Enumerable.Range(0, 4).Select(_ => Producing.Message(o))],
                o,
                default
            );
        });
        await Measure("dispatch", n, async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            var c = await scope
                .ServiceProvider.GetRequiredService<IOutboxConnectionSource<Store>>()
                .OpenAsync(default);
            if (
                await scope
                    .ServiceProvider.GetRequiredService<IOutboxDispatcher<Store>>()
                    .DispatchAsync(c, 1) != new OutboxDispatchResult(1, 0, 0)
            )
                throw new InvalidOperationException("no work");
        });
        await Measure("receive", n, () => Receive(repeat = Incoming()));
        await Measure("receiveRepeat", n, () => Receive(repeat!));
        async Task Step(int processed)
        {
            await using var scope = provider.CreateAsyncScope();
            await using var tx = await scope
                .ServiceProvider.GetRequiredService<IInboxTransactionSource<Store>>()
                .BeginAsync(default);
            var outcome = await scope
                .ServiceProvider.GetRequiredService<IInboxProcessor<Store>>()
                .ProcessAsync(
                    tx.Transaction,
                    Db.Subscription,
                    scope.ServiceProvider.GetRequiredKeyedService<IInboxHandler<Store>>(
                        Db.Subscription
                    ),
                    batchSize: 1
                );
            await tx.CommitAsync();
            if (outcome != new InboxProcessingResult(processed, 0))
                throw new InvalidOperationException(outcome.ToString());
        }

        await Measure("process", n, () => Step(processed: 1));
        // A batch claim and completion of the harness, for the comparison.
        await Measure("batch100", 10, async () =>
        {
            await using var c = await db.OpenAsync();
            var claimed = await Scenarios.BatchClaimAsync(db, c, 100);
            await Scenarios.BatchCompleteAsync(
                db,
                c,
                claimed[0].Token,
                [.. claimed.Select(m => m.Message.MessageId)]
            );
        });
        await direct.ExecAsync("DELETE FROM bench.outbox; DELETE FROM bench.inbox");
        await Measure("dispatchIdle", n, async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            var c = await scope
                .ServiceProvider.GetRequiredService<IOutboxConnectionSource<Store>>()
                .OpenAsync(default);
            await scope
                .ServiceProvider.GetRequiredService<IOutboxDispatcher<Store>>()
                .DispatchAsync(c, 1);
        });
        await Measure("processIdle", n, () => Step(processed: 0));
        return result;
    }

    // Samples what each connection of the harness waits for, about fifty times a second.
    public static async Task<Dictionary<string, double>> SampleWaitsAsync(
        Db db,
        CancellationToken token
    )
    {
        await using var c = db.Admin();
        await c.OpenAsync(CancellationToken.None);
        Dictionary<string, double> counts = [];
        int samples = 0;
        while (!token.IsCancellationRequested)
        {
            foreach (
                var row in await Db.RowsAsync(
                    c,
                    "SELECT state || ' / ' || coalesce(wait_event_type || ':' || wait_event, 'running') || CASE WHEN state='active' THEN ' / ' || split_part(ltrim(query), ' ', 1) ELSE '' END, count(*)::float8 FROM pg_stat_activity WHERE datname='work' AND application_name='bench' GROUP BY 1"
                )
            )
                counts[(string)row[0]!] =
                    counts.GetValueOrDefault((string)row[0]!) + (double)row[1]!;
            samples++;
            try
            {
                await Task.Delay(20, token);
            }
            catch (OperationCanceledException) { }
        }

        // The average number of connections in each state.
        return counts
            .OrderByDescending(p => p.Value)
            .ToDictionary(p => p.Key, p => Math.Round(p.Value / samples, 3));
    }

    public static async Task<Dictionary<string, object>> WithServerViewAsync(
        Db db,
        Func<Func<Task>, Task<Dictionary<string, object>>> run
    )
    {
        List<object?[]> statements = [];
        async Task Collect()
        {
            await using var c = db.Admin();
            await c.OpenAsync();
            statements = await Db.RowsAsync(
                c,
                db is PostgresDb
                    ? "SELECT left(regexp_replace(query, '\\s+', ' ', 'g'), 110), calls::float8, round(total_exec_time)::float8, round(mean_exec_time::numeric, 4)::float8, round(((shared_blks_hit+shared_blks_read)::numeric/calls), 1)::float8, round(wal_bytes/calls)::float8 FROM pg_stat_statements s JOIN pg_database d ON d.oid=s.dbid WHERE d.datname='work' ORDER BY total_exec_time DESC LIMIT 12"
                    : "SELECT TOP 12 LEFT(REPLACE(REPLACE(t.text, CHAR(10), ' '), CHAR(13), ' '), 200), CAST(s.execution_count AS float), s.total_elapsed_time/1000.0, CAST(s.total_elapsed_time/1000.0/s.execution_count AS float), CAST(1.0*s.total_logical_reads/s.execution_count AS float), CAST(s.total_worker_time/1000.0/s.execution_count AS float) FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t WHERE t.text LIKE '%bench%' OR t.text LIKE '%TRANCOUNT%' ORDER BY s.total_elapsed_time DESC"
            );
        }

        await using (var c = db.Admin())
        {
            await c.OpenAsync();
            await Db.ExecAsync(
                c,
                db is PostgresDb
                    ? "CREATE EXTENSION IF NOT EXISTS pg_stat_statements; SELECT pg_stat_statements_reset()"
                    : "DBCC FREEPROCCACHE"
            );
        }

        using var stop = new CancellationTokenSource();
        var waits =
            db is PostgresDb
                ? SampleWaitsAsync(db, stop.Token)
                : Task.FromResult(new Dictionary<string, double>());
        var result = await run(Collect);
        stop.Cancel();
        result["statements"] = statements
            .Select(s => new
            {
                text = s[0],
                calls = s[1],
                totalMs = s[2],
                meanMs = s[3],
                reads = s[4],
                walOrCpuMs = s[5],
            })
            .ToArray();
        var sampled = await waits;
        if (sampled.Count > 0)
            result["connectionStates"] = sampled;
        return result;
    }
}
