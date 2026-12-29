using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.Kafka;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using IsolationLevel = System.Data.IsolationLevel;

namespace MessagingThroughput;

using Result = Dictionary<string, object>;

internal static class Scenarios
{
    private const string Work = "work";

    // What a run of processing alone and a run of the whole path take before their warm-up counts.
    public const double ProcessWarmSeconds = 2;
    public const double PipelineStartSeconds = 2.5;

    // Waits for the task, but no longer than the limit.
    private static async Task WithinAsync(Task task, TimeSpan limit)
    {
        try
        {
            await task.WaitAsync(limit);
        }
        catch (TimeoutException) { }
    }

    // Runs one measured part between two readings of the counters and of the processors' time.
    private static async Task<Result> MeasureAsync(Db db, Func<Result, Task<double>> part)
    {
        var result = new Result();
        if (Gate.Current is not null)
            await Gate.Current.OpenAsync(result);
        result["loadStart"] = Sys.Load();
        var before = await db.CountersAsync();
        var cpu = Sys.Read();
        double messages = await part(result);
        foreach (var (key, value) in Sys.Usage(cpu, Sys.Read()))
            result[key] = value;
        var diff = Counters.Diff(before, await db.CountersAsync());
        if (Gate.Current is not null)
            await Gate.Current.CloseAsync(result);
        result["messages"] = messages;
        if (messages > 0)
            foreach (
                string key in new[]
                {
                    "commits",
                    "buffers",
                    "walBytes",
                    "walSyncs",
                    "walFpi",
                    "logBytes",
                    "logFlushes",
                    "batches",
                }
            )
                if (diff.TryGetValue(key, out double d))
                    result[key + "PerMsg"] = Math.Round(d / messages, 3);
        foreach (
            string key in new[]
            {
                "deadlocks",
                "lockWaits",
                "lockEscalations",
                "checkpoints",
                "pageSplits",
            }
        )
            if (diff.TryGetValue(key, out double d))
                result[key] = d;
        var waits = diff.Where(p => p.Key.StartsWith("w:", StringComparison.Ordinal))
            .OrderByDescending(p => p.Value)
            .Take(8)
            .ToDictionary(
                p => p.Key[2..],
                p => new { ms = p.Value, count = diff.GetValueOrDefault("n:" + p.Key[2..]) }
            );
        if (waits.Count > 0)
            result["waits"] = waits;
        return result;
    }

    private static void Logged(Result result, LogCollector log)
    {
        if (log.Total > 0)
            result["log"] = log.Summary();
    }

    // The enqueue alone. Closed loop: each producer starts its next transaction when the last one
    // has committed.
    public static async Task<Result> EnqueueAsync(
        Db db,
        int producers,
        int perTransaction,
        int seconds = 20,
        int warmup = 4
    )
    {
        await db.CreateAsync(Work);
        return await MeasureAsync(db, async result =>
        {
            var outbox = db.NewOutbox();
            var whole = new ConcurrentBag<List<double>>();
            var commits = new ConcurrentBag<List<double>>();
            int all = 0,
                counted = 0;
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(
                Enumerable
                    .Range(0, producers)
                    .Select(_ =>
                        Task.Run(async () =>
                        {
                            List<double> w = new(100_000),
                                c = new(100_000);
                            while (watch.Elapsed.TotalSeconds < warmup + seconds)
                            {
                                Guid order = Guid.NewGuid();
                                var messages = new OutgoingMessage[perTransaction];
                                for (int i = 0; i < perTransaction; i++)
                                    messages[i] = Producing.Message(order);
                                var one = await Producing.PlaceAsync(
                                    db,
                                    outbox,
                                    messages,
                                    order,
                                    CancellationToken.None
                                );
                                Interlocked.Add(ref all, perTransaction);
                                double now = watch.Elapsed.TotalSeconds;
                                if (now < warmup || now > warmup + seconds)
                                    continue;

                                Interlocked.Add(ref counted, perTransaction);
                                w.Add(one.Whole);
                                c.Add(one.Commit);
                            }

                            whole.Add(w);
                            commits.Add(c);
                        })
                    )
            );
            result["rate"] = Math.Round(counted / (double)seconds, 1);
            result["txRate"] = Math.Round(counted / (double)seconds / perTransaction, 1);
            Stat.Add(result, "tx", whole.SelectMany(x => x));
            Stat.Add(result, "commit", commits.SelectMany(x => x));
            long stored = await db.ScalarAsync("SELECT COUNT(*) FROM bench.outbox");
            if (stored != all)
                result["LOST"] = $"stored {stored}, committed {all}";
            return all;
        });
    }

    public enum Pub
    {
        Noop = 1,
        KafkaDefaultLinger = 2,
        KafkaNoLinger = 3,
    }

    // The hosted workers drain a restored outbox until the deadline or until the database
    // confirms that no row awaits dispatch.
    public static async Task<Result> DrainAsync(
        Db db,
        string template,
        int pending,
        int alreadyDispatched,
        int workers,
        Pub pub,
        double windowSeconds,
        bool ef = false,
        bool sizes = false,
        Func<Task>? beside = null,
        int batchSize = 1
    )
    {
        await db.CloneAsync(template, Work);
        Result? before = sizes ? await db.SizesAsync("outbox") : null;
        var sink = new Sink(pending) { Target = pending };
        using var batches = new BatchSizes();
        var log = new LogCollector();
        var attempts = new Attempts();
        IProducer<byte[], byte[]>? producer = null;
        string topic = "";
        KafkaPublisher? kafka = null;
        if (pub != Pub.Noop)
        {
            topic = await Kafka.TopicAsync();
            producer = Kafka.Producer(pub == Pub.KafkaNoLinger ? 0 : null);
            kafka = new KafkaPublisher(sink, producer, topic);
        }

        using IHost host = kafka is null
            ? Hosts.Dispatchers(db, new NoopPublisher(sink), workers, log, attempts, ef, batchSize)
            : Hosts.Dispatchers(db, kafka, workers, log, attempts, ef, batchSize);
        var measured = await MeasureAsync(db, async result =>
        {
            const double warm = 2;
            long started = Stopwatch.GetTimestamp();
            await host.StartAsync();

            long from = started + (long)(warm * Stopwatch.Frequency);
            long deadline = from + (long)(windowSeconds * Stopwatch.Frequency);
            long now = Stopwatch.GetTimestamp();
            if (now < deadline)
                await WithinAsync(sink.Done.Task, Stopwatch.GetElapsedTime(now, deadline));

            // A publisher can return while the worker still has completions to commit.
            bool drained = false;
            while (sink.Done.Task.IsCompleted && Stopwatch.GetTimestamp() < deadline)
            {
                if (
                    await db.ScalarAsync(
                        "SELECT COUNT(*) FROM bench.outbox WHERE dispatched_at IS NULL"
                    ) == 0
                )
                {
                    drained = true;
                    break;
                }

                await Task.Delay(10);
            }

            long end = Stopwatch.GetTimestamp();
            long to = Math.Min(end, deadline);
            if (to <= from)
                from = started;

            int counted = sink.At.Count(at => at >= from && at <= to);
            result["rate"] = Math.Round(
                counted / Stopwatch.GetElapsedTime(from, to).TotalSeconds,
                1
            );
            result["drained"] = drained && end <= deadline;

            if (beside is not null)
                await beside();
            await host.StopAsync();
            return sink.Count;
        });
        measured["workers"] = workers;
        // One attempt for each message is what the count compares against, so a batch has none.
        measured["attemptsNoWork"] = ef || batchSize > 1 ? -1 : attempts.Value - sink.Count;
        if (batchSize > 1)
            measured["batch"] = batchSize;
        batches.AddTo(measured);
        if (kafka is not null)
            measured["publishMs"] = Math.Round(
                Stopwatch.GetElapsedTime(0, kafka.PublishTicks).TotalMilliseconds
                    / Math.Max(1, sink.Count),
                3
            );
        await VerifyOutboxAsync(db, measured, sink, alreadyDispatched);
        Logged(measured, log);
        if (sizes)
        {
            measured["sizesBefore"] = before!;
            measured["sizesAfter"] = await db.SizesAsync("outbox");
        }

        if (producer is not null)
        {
            producer.Flush(TimeSpan.FromSeconds(10));
            long records = Kafka.Count(topic);
            measured["brokerRecords"] = records;
            if (records < sink.Count)
                measured["LOST"] = $"published {sink.Count}, broker has {records}";
            if (records > sink.Count)
                measured["MISMATCH"] = $"published {sink.Count}, broker has {records}";
            producer.Dispose();
            await Kafka.DeleteAsync(topic);
        }

        return measured;
    }

    // Every message that a publisher accepted is marked as dispatched, once, and none was published
    // twice.
    private static async Task VerifyOutboxAsync(
        Db db,
        Result result,
        Sink sink,
        long alreadyDispatched
    )
    {
        long dispatched =
            await db.ScalarAsync(
                "SELECT COUNT(*) FROM bench.outbox WHERE dispatched_at IS NOT NULL"
            ) - alreadyDispatched;
        long leased = await db.ScalarAsync(
            "SELECT COUNT(*) FROM bench.outbox WHERE lease_token IS NOT NULL"
        );
        long repeated = await db.ScalarAsync(
            "SELECT COUNT(*) FROM bench.outbox WHERE attempts > 1"
        );
        result["dispatched"] = dispatched;
        result["leftLeased"] = leased;
        if (sink.Duplicates > 0)
            result["DUPLICATES"] = sink.Duplicates;
        if (repeated > 0)
            result["REPEATED"] = repeated;
        if (dispatched != sink.Count)
            result["MISMATCH"] = $"publisher accepted {sink.Count}, table says {dispatched}";
    }

    public enum Retention
    {
        None = 1,
        Paced = 2,
        Continuous = 3,
    }

    // Dispatch under an offered load, with retention beside it if asked. Open loop: producers
    // follow a schedule whether or not the dispatchers keep up.
    public static async Task<Result> SteadyAsync(
        Db db,
        double rate,
        int seconds,
        int workers,
        string? template = null,
        Retention retention = Retention.None,
        bool sizes = false,
        int warm = 8
    )
    {
        if (template is null)
            await db.CreateAsync(Work);
        else
            await db.CloneAsync(template, Work);
        int capacity = (int)(rate * (seconds + warm) * 1.1) + 1000;
        var sink = new Sink(capacity) { Published = new(8, capacity) };
        var log = new LogCollector();
        var attempts = new Attempts();
        string topic = await Kafka.TopicAsync();
        using var producer = Kafka.Producer(0);
        var kafka = new KafkaPublisher(sink, producer, topic);
        using IHost host = Hosts.Dispatchers(db, kafka, workers, log, attempts);
        var committed = new ConcurrentDictionary<Guid, long>(8, capacity);
        var result = await MeasureAsync(db, async result =>
        {
            await host.StartAsync();
            using var stop = new CancellationTokenSource();
            long start = Stopwatch.GetTimestamp();
            double Now() => Stopwatch.GetElapsedTime(start).TotalSeconds;
            int offered = 0,
                late = 0;
            const int tasks = 16;
            var outbox = db.NewOutbox();
            var transactions = new ConcurrentBag<double>();
            var producers = Enumerable
                .Range(0, tasks)
                .Select(p =>
                    Task.Run(async () =>
                    {
                        double interval = tasks / rate;
                        for (
                            double due = interval * p / tasks;
                            due < warm + seconds;
                            due += interval
                        )
                        {
                            double wait = due - Now();
                            if (wait > 0.001)
                                await Task.Delay(TimeSpan.FromSeconds(wait));
                            else if (wait < -0.05)
                                Interlocked.Increment(ref late);
                            Guid order = Guid.NewGuid();
                            var message = Producing.Message(order);
                            var one = await Producing.PlaceAsync(
                                db,
                                outbox,
                                [message],
                                order,
                                CancellationToken.None
                            );
                            committed[message.MessageId] = one.At;
                            transactions.Add(one.Whole);
                            Interlocked.Increment(ref offered);
                        }
                    })
                )
                .ToArray();
            int deleted = 0,
                emptyBatches = 0,
                retentionFailures = 0;
            var batches = new ConcurrentBag<double>();
            var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
            var cleaner =
                retention == Retention.None
                    ? Task.CompletedTask
                    : Task.Run(async () =>
                    {
                        const int batch = 100;
                        while (!stop.IsCancellationRequested)
                        {
                            // Paced deletes as many rows as the producers add.
                            double wait = retention == Retention.Paced ? deleted / rate - Now() : 0;
                            if (wait > 0)
                            {
                                await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 1)));
                                continue;
                            }

                            long begun = Stopwatch.GetTimestamp();
                            try
                            {
                                await using var connection = await db.OpenAsync();
                                await using var tx = await connection.BeginTransactionAsync(
                                    IsolationLevel.ReadCommitted
                                );
                                int removed = await db.RetainAsync(
                                    tx,
                                    cutoff,
                                    batch,
                                    CancellationToken.None
                                );
                                deleted += removed;
                                if (removed == 0)
                                    emptyBatches++;

                                await tx.CommitAsync();
                            }
                            catch (DbException failure)
                            {
                                retentionFailures++;
                                log.Add("retention: " + failure.Message, failure);
                            }

                            batches.Add(Stopwatch.GetElapsedTime(begun).TotalMilliseconds);
                        }
                    });
            List<double> backlog = [];
            while (Now() < warm)
                await Task.Delay(100);
            int offeredAtWarm = offered,
                publishedAtWarm = sink.Count;
            long from = Stopwatch.GetTimestamp();
            while (Now() < warm + seconds)
            {
                backlog.Add(offered - sink.Count);
                await Task.Delay(1000);
            }

            long to = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(from, to).TotalSeconds;
            result["offeredRate"] = Math.Round(rate, 1);
            result["enqueuedRate"] = Math.Round((offered - offeredAtWarm) / elapsed, 1);
            result["rate"] = Math.Round((sink.Count - publishedAtWarm) / elapsed, 1);
            await Task.WhenAll(producers);
            long drainUntil = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
            while (sink.Count < offered && Stopwatch.GetTimestamp() < drainUntil)
                await Task.Delay(50);
            await Task.Delay(200);
            stop.Cancel();
            await cleaner;
            await host.StopAsync();
            double meanX = (backlog.Count - 1) / 2.0,
                meanY = backlog.Average();
            double slope =
                backlog.Select((y, x) => (x - meanX) * (y - meanY)).Sum()
                / backlog.Select((_, x) => (x - meanX) * (x - meanX)).Sum();
            result["backlogStart"] = Math.Round(backlog.Take(5).Average());
            result["backlogEnd"] = Math.Round(backlog.TakeLast(5).Average());
            result["backlogMax"] = backlog.Max();
            result["backlogSlope"] = Math.Round(slope, 2);
            result["lateProducers"] = late;
            // Sustained: enqueue kept the schedule, and the backlog neither trends up nor reaches
            // half a second of work.
            result["sustained"] =
                (offered - offeredAtWarm) / elapsed >= rate * 0.985
                && slope < rate * 0.002 + 0.5
                && backlog.TakeLast(5).Average() < rate * 0.5 + 20;
            var latencies = committed
                .Where(p => p.Value >= from && p.Value <= to && sink.Published.ContainsKey(p.Key))
                .Select(p => (sink.Published[p.Key] - p.Value) * 1000.0 / Stopwatch.Frequency)
                .ToArray();
            result["latencyBelowZero"] = latencies.Count(l => l < 0);
            Stat.Add(result, "latency", latencies.Select(l => Math.Max(0, l)));
            Stat.Add(result, "tx", transactions);
            if (retention != Retention.None)
            {
                result["deleted"] = deleted;
                result["deletedPerSecond"] = Math.Round(deleted / (elapsed + warm), 1);
                result["retentionFailures"] = retentionFailures;
                if (emptyBatches > 0)
                    result["EXHAUSTED"] = $"{emptyBatches} batches found no row to delete";

                Stat.Add(result, "retentionBatch", batches);
            }

            result["enqueued"] = offered;
            // What an overloaded run leaves behind has to be waiting in the table; anything else is
            // lost.
            if (sink.Count < offered)
            {
                result["undrained"] = offered - sink.Count;
                long open = await db.ScalarAsync(
                    "SELECT COUNT(*) FROM bench.outbox WHERE dispatched_at IS NULL"
                );
                if (open < offered - sink.Count)
                    result["LOST"] = $"{offered - sink.Count} not published, {open} waiting";
            }

            return offered;
        });
        result["publishMs"] = Math.Round(
            Stopwatch.GetElapsedTime(0, kafka.PublishTicks).TotalMilliseconds
                / Math.Max(1, sink.Count),
            3
        );
        result["workers"] = workers;
        if (template is null)
            await VerifyOutboxAsync(db, result, sink, 0);
        else if (sink.Duplicates > 0)
            result["DUPLICATES"] = sink.Duplicates;
        Logged(result, log);
        if (sizes)
            result["sizesAfter"] = await db.SizesAsync("outbox");
        await Kafka.DeleteAsync(topic);
        return result;
    }

    // A topic with deliveries to receive: every twentieth record repeats the message ten places
    // before it.
    public static async Task<string> PrepareTopicAsync(int records)
    {
        string topic = await Kafka.TopicAsync();
        using var producer = Kafka.Producer(null);
        var recent = new Message<byte[], byte[]>[10];
        for (int i = 0; i < records; i++)
        {
            Message<byte[], byte[]> record;
            if (i % 20 == 19)
                record = recent[(i - 10) % 10];
            else
            {
                var message = Producing.Message(Guid.NewGuid());
                record = KafkaEnvelope.ToMessage(
                    message,
                    Db.Producer,
                    Encoding.UTF8.GetBytes(message.MessageId.ToString()),
                    null
                );
            }

            recent[i % 10] = record;
            while (true)
                try
                {
                    producer.Produce(topic, record);
                    break;
                }
                catch (ProduceException<byte[], byte[]> e)
                    when (e.Error.Code == ErrorCode.Local_QueueFull)
                {
                    producer.Poll(TimeSpan.FromMilliseconds(50));
                }
        }

        producer.Flush(TimeSpan.FromSeconds(60));
        return topic;
    }

    private sealed class Intake
    {
        public readonly string Group = "billing-" + Guid.NewGuid().ToString("N");
        public int Queued,
            Repeats,
            Batches,
            PositionCommits,
            Deadlocks;
        public long PositionTicks;
        public readonly ConcurrentQueue<Exception> Failures = new();
    }

    // The receiver of the Delivery sample without EF Core: one record at a time on a thread of its
    // own, one transaction for each intake, and then the record's position. commitEvery above 1
    // commits positions less often. A batch above 1 is this program's own, not the sample's: it takes
    // the records that are already there, up to that number, in one transaction, and then commits the
    // last position of each partition. It never waits to fill the batch. Sorted, it stores them in
    // the order of the inbox's key, as the package's inbox guide says for several in one transaction.
    private static Thread[] StartIntake(
        Db db,
        string topic,
        int consumers,
        int commitEvery,
        Intake intake,
        InboxTimes times,
        int batch,
        bool sorted,
        CancellationToken token
    )
    {
        var threads = Enumerable
            .Range(0, consumers)
            .Select(_ => new Thread(() =>
            {
                using var consumer = new ConsumerBuilder<byte[], byte[]>(
                    new ConsumerConfig
                    {
                        BootstrapServers = Containers.KafkaBootstrap,
                        GroupId = intake.Group,
                        AutoOffsetReset = AutoOffsetReset.Earliest,
                        EnableAutoCommit = false,
                        EnableAutoOffsetStore = false,
                        EnablePartitionEof = false,
                    }
                ).Build();
                consumer.Subscribe(topic);
                var inbox = db.NewInbox();
                int uncommitted = 0;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        List<ConsumeResult<byte[], byte[]>> records = [consumer.Consume(token)];
                        while (records.Count < batch && consumer.Consume(TimeSpan.Zero) is { } more)
                            records.Add(more);

                        long at = Stopwatch.GetTimestamp();
                        var messages = records
                            .Select(r => KafkaEnvelope.Read(r.Message, Db.Producer))
                            .ToArray();
                        foreach (var message in messages)
                            times.Delivered.TryAdd(message.MessageId, at);
                        // One subscription and one producer, so the message ID orders the key.
                        if (sorted)
                            messages = [.. messages.OrderBy(m => new SqlGuid(m.MessageId))];

                        var (queued, repeats) = ReceiveAsync(db, inbox, messages, intake, token)
                            .GetAwaiter()
                            .GetResult();
                        Interlocked.Add(ref intake.Queued, queued);
                        Interlocked.Add(ref intake.Repeats, repeats);
                        Interlocked.Increment(ref intake.Batches);
                        TopicPartitionOffset[] positions =
                        [
                            .. records
                                .GroupBy(r => r.TopicPartition)
                                .Select(p => new TopicPartitionOffset(
                                    p.Key,
                                    p.Max(r => r.Offset.Value) + 1
                                )),
                        ];
                        long received = Stopwatch.GetTimestamp();
                        if (commitEvery == 1)
                            consumer.Commit(positions);
                        else
                        {
                            foreach (var position in positions)
                                consumer.StoreOffset(position);

                            if (++uncommitted % commitEvery == 0)
                                consumer.Commit();
                        }

                        Interlocked.Add(
                            ref intake.PositionTicks,
                            Stopwatch.GetTimestamp() - received
                        );
                        Interlocked.Increment(ref intake.PositionCommits);
                    }
                }
                catch (OperationCanceledException failure)
                    when (failure.CancellationToken == token && token.IsCancellationRequested) { }
                catch (Exception failure)
                {
                    intake.Failures.Enqueue(failure);
                }
                finally
                {
                    consumer.Close();
                }
            })
            {
                IsBackground = true,
            })
            .ToArray();
        foreach (var thread in threads)
            thread.Start();
        return threads;
    }

    // Stores the messages in one transaction and counts the inbox's answers. A transaction that the
    // server ends to resolve a deadlock stores none of them, so all are received again.
    private static async Task<(int Queued, int Repeats)> ReceiveAsync(
        Db db,
        IInbox<Store> inbox,
        IReadOnlyList<IncomingMessage> messages,
        Intake intake,
        CancellationToken token
    )
    {
        while (true)
        {
            try
            {
                await using var connection = await db.OpenAsync(CancellationToken.None);
                await using var transaction = await connection.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    CancellationToken.None
                );
                int queued = 0,
                    repeats = 0;
                foreach (var message in messages)
                    if (
                        await inbox.ReceiveAsync(
                            transaction,
                            Db.Subscription,
                            message,
                            CancellationToken.None
                        ) == InboxReceiveResult.Queued
                    )
                        queued++;
                    else
                        repeats++;

                await transaction.CommitAsync(CancellationToken.None);
                return (queued, repeats);
            }
            catch (DbException failure)
                when (failure is SqlException { Number: 1205 } || failure.SqlState == "40P01")
            {
                token.ThrowIfCancellationRequested();

                Interlocked.Increment(ref intake.Deadlocks);
            }
        }
    }

    // Intake and processing. With an offered rate the deliveries arrive on a schedule and the run
    // reports their latency; without one the topic is full from the start and the run reports what
    // intake and processing carry.
    public static async Task<Result> InboxAsync(
        Db db,
        string? fullTopic,
        double offered,
        int consumers,
        int processors,
        WorkKind kind,
        int seconds = 20,
        int commitEvery = 1,
        bool sizes = false,
        Func<Task>? beside = null
    )
    {
        await db.CreateAsync(Work);
        string topic = fullTopic ?? await Kafka.TopicAsync();
        var times = new InboxTimes();
        var intake = new Intake();
        var log = new LogCollector();
        using IHost? host =
            processors == 0
                ? null
                : Hosts.Processors(db, new HandlerWork(kind), processors, log, times);
        var result = await MeasureAsync(db, async result =>
        {
            using var stop = new CancellationTokenSource();
            if (host is not null)
                await host.StartAsync();
            var threads = StartIntake(
                db,
                topic,
                consumers,
                commitEvery,
                intake,
                times,
                1,
                sorted: false,
                stop.Token
            );
            var feeding = Task.CompletedTask;
            using var producer = offered > 0 ? Kafka.Producer(0) : null;
            if (offered > 0)
            {
                await Task.Delay(1500);
                feeding = Task.Run(async () =>
                {
                    long begun = Stopwatch.GetTimestamp();
                    var recent = new Message<byte[], byte[]>[10];
                    for (int i = 0; !stop.IsCancellationRequested; i++)
                    {
                        double wait = i / offered - Stopwatch.GetElapsedTime(begun).TotalSeconds;
                        if (wait > 0.001)
                            await Task.Delay(TimeSpan.FromSeconds(wait));
                        Message<byte[], byte[]> record;
                        if (i % 20 == 19)
                            record = recent[(i - 10) % 10];
                        else
                        {
                            var message = Producing.Message(Guid.NewGuid());
                            record = KafkaEnvelope.ToMessage(
                                message,
                                Db.Producer,
                                Encoding.UTF8.GetBytes(message.MessageId.ToString()),
                                null
                            );
                        }

                        recent[i % 10] = record;
                        producer!.Produce(topic, record);
                    }
                });
            }

            // The group's assignment and the first plans are not part of the measurement.
            long limit = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
            while (intake.Queued == 0 && Stopwatch.GetTimestamp() < limit)
                await Task.Delay(20);
            await Task.Delay(4000);
            int received = intake.Queued + intake.Repeats,
                repeats = intake.Repeats,
                processed = times.Processed;
            long from = Stopwatch.GetTimestamp();
            await Task.Delay(seconds * 1000);
            double elapsed = Stopwatch.GetElapsedTime(from).TotalSeconds;
            long to = Stopwatch.GetTimestamp();
            result["intakeRate"] = Math.Round(
                (intake.Queued + intake.Repeats - received) / elapsed,
                1
            );
            result["repeatRate"] = Math.Round((intake.Repeats - repeats) / elapsed, 1);
            result["rate"] = Math.Round((times.Processed - processed) / elapsed, 1);
            result["waiting"] = intake.Queued - times.Processed;
            if (beside is not null)
                await beside();
            stop.Cancel();
            await feeding;
            foreach (var thread in threads)
                thread.Join();

            if (offered > 0)
            {
                long drain = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
                while (times.Processed < intake.Queued && Stopwatch.GetTimestamp() < drain)
                    await Task.Delay(50);
                Stat.Add(
                    result,
                    "latency",
                    times
                        .Completed.Where(c =>
                            times.Delivered.TryGetValue(c.Id, out long d) && d >= from && d <= to
                        )
                        .Select(c => (c.At - times.Delivered[c.Id]) * 1000.0 / Stopwatch.Frequency)
                );
            }

            if (host is not null)
                await host.StopAsync();
            return host is null ? intake.Queued + intake.Repeats : times.Processed;
        });
        result["consumers"] = consumers;
        result["processors"] = processors;
        if (host is not null)
            result["attemptsNoWork"] = times.Attempts - times.HandlerCalls;
        await VerifyInboxAsync(db, result, times, intake.Queued);
        if (!intake.Failures.IsEmpty)
            result["intakeFailures"] = intake.Failures.Select(f => f.ToString()).Take(3).ToArray();
        Logged(result, log);
        if (sizes)
            result["sizesAfter"] = await db.SizesAsync("inbox");
        if (fullTopic is null)
            await Kafka.DeleteAsync(topic);
        return result;
    }

    private static async Task VerifyInboxAsync(Db db, Result result, InboxTimes times, int queued)
    {
        long rows = await db.ScalarAsync("SELECT COUNT(*) FROM bench.inbox");
        long done = await db.ScalarAsync(
            "SELECT COUNT(*) FROM bench.inbox WHERE processed_at IS NOT NULL"
        );
        if (queued >= 0 && rows != queued)
            result["MISMATCH"] = $"intake stored {queued}, table has {rows}";
        if (done != times.Processed)
            result["MISMATCH"] = $"steps committed {times.Processed}, table says {done}";
        if (times.CommittedTwice > 0)
            result["DUPLICATES"] = times.CommittedTwice;
    }

    // The processing step alone, on a full inbox.
    public static async Task<Result> ProcessAsync(
        Db db,
        string template,
        int processors,
        WorkKind kind,
        int seconds = 15,
        bool sizes = false,
        Func<Task>? beside = null,
        int step = 1,
        bool mustNotEmpty = false
    )
    {
        await db.CloneAsync(template, Work);
        Result? before = sizes ? await db.SizesAsync("inbox") : null;
        var times = new InboxTimes();
        var log = new LogCollector();
        using var batches = new BatchSizes();
        using IHost host = Hosts.Processors(
            db,
            new HandlerWork(kind),
            processors,
            log,
            times,
            step
        );
        var result = await MeasureAsync(db, async result =>
        {
            await host.StartAsync();
            await Task.Delay(TimeSpan.FromSeconds(ProcessWarmSeconds));
            int processed = Volatile.Read(ref times.Processed);
            long from = Stopwatch.GetTimestamp();
            await Task.Delay(seconds * 1000);
            int counted = Volatile.Read(ref times.Processed) - processed;
            result["rate"] = Math.Round(counted / Stopwatch.GetElapsedTime(from).TotalSeconds, 1);
            if (mustNotEmpty && counted == 0)
            {
                result["EMPTY"] = "no delivery processed during measurement";
                result["processedAtWarmup"] = processed;
                result["attemptsAtEnd"] = Interlocked.Read(ref times.Attempts);
                result["handlerCallsAtEnd"] = Volatile.Read(ref times.HandlerCalls);
            }

            if (beside is not null)
                await beside();
            await host.StopAsync();
            return times.Processed;
        });
        result["processors"] = processors;
        // One attempt for each delivery is what the count compares against, so a step of several has
        // none.
        result["attemptsNoWork"] = step > 1 ? -1 : times.Attempts - times.HandlerCalls;
        if (step > 1)
            result["step"] = step;
        batches.AddTo(result);
        if (
            mustNotEmpty
            && await db.ScalarAsync("SELECT COUNT(*) FROM bench.inbox WHERE processed_at IS NULL")
                == 0
        )
            result["EXHAUSTED"] = "all rows in the filled inbox were processed by shutdown";
        await VerifyInboxAsync(db, result, times, -1);
        Logged(result, log);
        if (sizes)
        {
            result["sizesBefore"] = before!;
            result["sizesAfter"] = await db.SizesAsync("inbox");
        }

        return result;
    }

    // Outside the shipped code: claims a batch in one statement and completes it in one.
    public static async Task<Result> BatchAsync(
        Db db,
        string template,
        int pending,
        int workers,
        int batch,
        double windowSeconds,
        bool broker = false
    )
    {
        string topic = broker ? await Kafka.TopicAsync() : "";
        using var producer = broker ? Kafka.Producer(0) : null;
        await db.CloneAsync(template, Work);
        var sink = new Sink(pending);
        int short_ = 0;
        var result = await MeasureAsync(db, async result =>
        {
            const double warm = 2;
            long started = Stopwatch.GetTimestamp();
            double Now() => Stopwatch.GetElapsedTime(started).TotalSeconds;
            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(_ =>
                        Task.Run(async () =>
                        {
                            while (Now() < warm + windowSeconds && sink.Count < pending)
                            {
                                // One pooled connection for each attempt, as the hosted worker's
                                // source gives.
                                await using var connection = await db.OpenAsync();
                                var messages = await BatchClaimAsync(db, connection, batch);
                                if (messages.Count == 0)
                                {
                                    await Task.Delay(100);
                                    continue;
                                }

                                if (messages.Count < batch)
                                    Interlocked.Increment(ref short_);
                                // With the broker, the records of a batch are sent together and all
                                // awaited before the completion.
                                if (broker)
                                    await Task.WhenAll(
                                        messages.Select(m =>
                                            new KafkaPublisher(sink, producer!, topic).PublishAsync(
                                                m.Message,
                                                CancellationToken.None
                                            )
                                        )
                                    );
                                else
                                    foreach (var message in messages)
                                        sink.Add(message.Message.MessageId);
                                int completed = await BatchCompleteAsync(
                                    db,
                                    connection,
                                    messages[0].Token,
                                    [.. messages.Select(m => m.Message.MessageId)]
                                );
                                if (completed != messages.Count)
                                    throw new InvalidOperationException(
                                        $"Completed {completed} of {messages.Count}."
                                    );
                            }
                        })
                    )
            );
            long from = started + (long)(warm * Stopwatch.Frequency),
                to = started + (long)((warm + windowSeconds) * Stopwatch.Frequency);
            int n = Math.Min(sink.Count, sink.At.Length);
            long last = Math.Min(to, sink.At.Take(n).Max());
            result["rate"] = Math.Round(
                sink.At.Take(n).Count(a => a >= from && a <= last)
                    / Stopwatch.GetElapsedTime(from, last).TotalSeconds,
                1
            );
            // A table that is empty before the warm-up ends is rated over the whole drain.
            if (last <= from)
                result["rate"] = Math.Round(
                    n / Stopwatch.GetElapsedTime(started, last).TotalSeconds,
                    1
                );
            result["drained"] = sink.Count >= pending;
            return sink.Count;
        });
        result["workers"] = workers;
        result["batch"] = batch;
        result["shortBatches"] = short_;
        await VerifyOutboxAsync(db, result, sink, 0);
        if (broker)
        {
            long records = Kafka.Count(topic);
            if (records != sink.Count)
                result["MISMATCH"] = $"accepted {sink.Count}, broker has {records}";
            await Kafka.DeleteAsync(topic);
        }

        return result;
    }

    // The client's work for each message is the dispatcher's: read the row, parse the JSON, build
    // the envelope.
    public static async Task<List<(OutgoingMessage Message, Guid Token)>> BatchClaimAsync(
        Db db,
        DbConnection connection,
        int batch
    )
    {
        Guid token = Guid.NewGuid();
        List<(OutgoingMessage, Guid)> messages = [];
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (var claim = connection.CreateCommand())
        {
            claim.Transaction = tx;
            claim.CommandText = db.BatchClaim(batch);
            db.BatchClaimParameters(claim, token);
            await using var reader = await claim.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                using var json = JsonDocument.Parse(reader.GetString(4));
                messages.Add(
                    (
                        new OutgoingMessage(
                            reader.GetGuid(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetInt32(3),
                            json.RootElement.Clone()
                        ),
                        token
                    )
                );
            }
        }

        await tx.CommitAsync();
        return messages;
    }

    public static async Task<int> BatchCompleteAsync(
        Db db,
        DbConnection connection,
        Guid token,
        List<Guid> ids
    )
    {
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var complete = connection.CreateCommand();
        complete.Transaction = tx;
        complete.CommandText = db.BatchComplete;
        db.BatchCompleteParameters(complete, token, ids);
        int completed = await complete.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return completed;
    }

    // The whole path in one process and one database: a business transaction with its enqueue,
    // dispatch to the broker, intake, and a handler that writes one row. Open loop at the offered
    // rate. At rate 0 eight producers write as fast as they can and pause only while InFlight
    // messages are on their way, so that the slowest stage sets the rate and no large backlog
    // grows.
    private const int InFlight = 500;

    public static async Task<Result> PipelineAsync(
        Db db,
        double rate,
        int each,
        int seconds,
        int warm = 6,
        int batchSize = 1,
        int intakeBatch = 1,
        int step = 1,
        bool sortedIntake = false,
        bool inboxLatency = false,
        int drainSeconds = 12
    )
    {
        await db.CreateAsync(Work);
        bool unthrottled = rate == 0;
        int capacity = unthrottled ? 200_000 : (int)(rate * (seconds + warm) * 1.1) + 1000;
        var sink = new Sink(capacity) { Published = new(8, capacity) };
        var log = new LogCollector();
        var attempts = new Attempts();
        var enqueues = new ConcurrentQueue<double>();
        var times = new InboxTimes();
        var intake = new Intake();
        string topic = await Kafka.TopicAsync(16);
        using var producer = Kafka.Producer(0);
        var kafka = new KafkaPublisher(sink, producer, topic);
        using var batches = new BatchSizes();
        using IHost dispatch = Hosts.Dispatchers(
            db,
            kafka,
            each,
            log,
            attempts,
            batchSize: batchSize
        );
        using IHost process = Hosts.Processors(
            db,
            new HandlerWork(WorkKind.OneRow),
            each,
            log,
            times,
            step
        );
        var committed = new ConcurrentDictionary<Guid, long>(8, capacity);
        int offered = 0;
        var result = await MeasureAsync(db, async result =>
        {
            using var stop = new CancellationTokenSource();
            await dispatch.StartAsync();
            await process.StartAsync();
            var threads = StartIntake(
                db,
                topic,
                each,
                1,
                intake,
                times,
                intakeBatch,
                sortedIntake,
                stop.Token
            );
            await Task.Delay(TimeSpan.FromSeconds(PipelineStartSeconds));
            long start = Stopwatch.GetTimestamp();
            double Now() => Stopwatch.GetElapsedTime(start).TotalSeconds;
            int tasks = unthrottled ? 8 : 16;
            var outbox = db.NewOutbox();
            var producers = Enumerable
                .Range(0, tasks)
                .Select(p =>
                    Task.Run(async () =>
                    {
                        while (unthrottled && Now() < warm + seconds)
                        {
                            if (offered - times.Processed >= InFlight)
                            {
                                await Task.Delay(2);
                                continue;
                            }

                            Guid order = Guid.NewGuid();
                            var one = await Producing.PlaceAsync(
                                db,
                                outbox,
                                [Producing.Message(order)],
                                order,
                                CancellationToken.None
                            );
                            enqueues.Enqueue(one.Whole);
                            Interlocked.Increment(ref offered);
                        }

                        if (unthrottled)
                            return;

                        double interval = tasks / rate;
                        for (
                            double due = interval * p / tasks;
                            due < warm + seconds && Now() < warm + seconds;
                            due += interval
                        )
                        {
                            double wait = due - Now();
                            if (wait > 0.001)
                                await Task.Delay(TimeSpan.FromSeconds(wait));
                            Guid order = Guid.NewGuid();
                            var message = Producing.Message(order);
                            committed[message.MessageId] = (
                                await Producing.PlaceAsync(
                                    db,
                                    outbox,
                                    [message],
                                    order,
                                    CancellationToken.None
                                )
                            ).At;
                            Interlocked.Increment(ref offered);
                        }
                    })
                )
                .ToArray();
            while (Now() < warm)
                await Task.Delay(50);
            int o = offered,
                s = sink.Count,
                r = intake.Queued,
                d = times.Processed;
            long from = Stopwatch.GetTimestamp();
            List<double> behind = [],
                outboxDepth = [],
                brokerDepth = [],
                inboxDepth = [];
            using var sampling = new CancellationTokenSource();
            var waits =
                db is PostgresDb
                    ? Probe.SampleWaitsAsync(db, sampling.Token)
                    : Task.FromResult(new Dictionary<string, double>());
            while (Now() < warm + seconds)
            {
                behind.Add(offered - times.Processed);
                outboxDepth.Add(offered - sink.Count);
                brokerDepth.Add(sink.Count - intake.Queued);
                inboxDepth.Add(intake.Queued - times.Processed);
                await Task.Delay(500);
            }

            long to = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(from, to).TotalSeconds;
            result["offeredRate"] = rate;
            result["enqueuedRate"] = Math.Round((offered - o) / elapsed, 1);
            result["dispatchedRate"] = Math.Round((sink.Count - s) / elapsed, 1);
            int received = Volatile.Read(ref intake.Queued) - r;
            int processedInWindow = Volatile.Read(ref times.Processed) - d;
            result["receivedRate"] = Math.Round(received / elapsed, 1);
            result["rate"] = Math.Round(processedInWindow / elapsed, 1);
            if (inboxLatency && (received == 0 || processedInWindow == 0))
            {
                result["EMPTY"] =
                    $"received {received}, processed {processedInWindow} during measurement";
                result["receivedAtWarmup"] = r;
                result["processedAtWarmup"] = d;
            }

            sampling.Cancel();
            if ((await waits).Take(12).ToDictionary() is { Count: > 0 } states)
                result["connectionStates"] = states;
            // Where the messages wait shows which stage is the slowest.
            result["meanInOutbox"] = Math.Round(outboxDepth.Average(), 1);
            result["meanInBroker"] = Math.Round(brokerDepth.Average(), 1);
            result["meanInInbox"] = Math.Round(inboxDepth.Average(), 1);
            Stat.Add(result, "enqueueTx", enqueues);
            int waitingOutbox = offered - sink.Count,
                waitingInbox = intake.Queued - times.Processed;
            result["behindOutbox"] = waitingOutbox;
            result["behindInbox"] = waitingInbox;
            double first = behind.Take(6).Average(),
                last = behind.TakeLast(6).Average();
            result["behindStart"] = Math.Round(first);
            result["behindEnd"] = Math.Round(last);
            result["sustained"] =
                (offered - o) / elapsed >= rate * 0.985
                && (times.Processed - d) / elapsed >= rate * 0.97
                && last < rate * 0.5 + 20;
            await Task.WhenAll(producers);
            long drain = Stopwatch.GetTimestamp() + drainSeconds * Stopwatch.Frequency;
            while (times.Processed < offered && Stopwatch.GetTimestamp() < drain)
                await Task.Delay(50);
            await dispatch.StopAsync();
            stop.Cancel();
            foreach (var thread in threads)
                thread.Join();

            await process.StopAsync();
            var inWindow = committed.Where(p => p.Value >= from && p.Value <= to).ToArray();
            var done = times.Completed.ToArray().ToDictionary(c => c.Id, c => c.At);
            double Ms(long a, long b) => Math.Max(0, (b - a) * 1000.0 / Stopwatch.Frequency);
            Stat.Add(
                result,
                "toBroker",
                inWindow
                    .Where(p => sink.Published.ContainsKey(p.Key))
                    .Select(p => Ms(p.Value, sink.Published[p.Key]))
            );
            Stat.Add(
                result,
                "endToEnd",
                inWindow.Where(p => done.ContainsKey(p.Key)).Select(p => Ms(p.Value, done[p.Key]))
            );
            // From the receiver having the record to the commit that processed it.
            if (inboxLatency)
                Stat.Add(
                    result,
                    "latency",
                    times
                        .Delivered.Where(p =>
                            p.Value >= from && p.Value <= to && done.ContainsKey(p.Key)
                        )
                        .Select(p => Ms(p.Value, done[p.Key]))
                );
            return times.Processed;
        });
        result["each"] = each;
        result["publishMs"] = Math.Round(
            Stopwatch.GetElapsedTime(0, kafka.PublishTicks).TotalMilliseconds
                / Math.Max(1, sink.Count),
            3
        );
        // One attempt for each message is what the count compares against, so a batch has none.
        result["dispatchNoWork"] = batchSize > 1 ? -1 : attempts.Value - sink.Count;
        if (batchSize > 1)
            result["batch"] = batchSize;
        batches.AddTo(result);
        result["processNoWork"] = step > 1 ? -1 : times.Attempts - times.HandlerCalls;
        if (step > 1)
            result["step"] = step;
        result["enqueued"] = offered;
        long stored = await db.ScalarAsync("SELECT COUNT(*) FROM bench.outbox");
        var effects = (await db.RowsAsync("SELECT id FROM bench.effects"))
            .Select(row => (Guid)row[0]!)
            .ToHashSet();
        var processed = await db.RowsAsync(
            "SELECT message_id FROM bench.inbox WHERE processed_at IS NOT NULL"
        );
        result["undrained"] = offered - times.Processed;
        result["redelivered"] = intake.Repeats;
        result["meanIntakeBatch"] = Math.Round(
            (intake.Queued + intake.Repeats) / (double)Math.Max(1, intake.Batches),
            1
        );
        result["positionMs"] = Math.Round(
            Stopwatch.GetElapsedTime(0, intake.PositionTicks).TotalMilliseconds
                / Math.Max(1, intake.PositionCommits),
            3
        );
        if (intake.Deadlocks > 0)
            result["intakeDeadlocks"] = intake.Deadlocks;
        await VerifyOutboxAsync(db, result, sink, 0);
        await VerifyInboxAsync(db, result, times, intake.Queued);
        if (stored != offered)
            result["LOST"] = $"committed {offered}, stored {stored}";
        if (
            effects.Count != times.Processed
            || !effects.SetEquals(times.Committed.Keys)
            || !effects.SetEquals(processed.Select(row => (Guid)row[0]!))
        )
            result["MISMATCH"] = "the processed inbox, committed steps and effects disagree";
        long records = Kafka.Count(topic, 16);
        var held = (
            await db.RowsAsync(
                $"SELECT message_id FROM bench.inbox WHERE subscription_key = '{Db.Subscription}' AND producer_key = '{Db.Producer}'"
            )
        )
            .Select(row => (Guid)row[0]!)
            .ToHashSet();
        HashSet<Guid> published = [];
        long passed = 0,
            missing = 0;
        foreach (var (id, crossed) in Kafka.Read(topic, 16, intake.Group, records))
        {
            published.Add(id);
            if (crossed)
            {
                passed++;
                if (!held.Contains(id))
                    missing++;
            }
        }

        result["brokerRecords"] = records;
        result["positionsPassed"] = passed;
        var marked = await db.RowsAsync(
            "SELECT message_id FROM bench.outbox WHERE dispatched_at IS NOT NULL"
        );
        if (marked.Any(row => !published.Contains((Guid)row[0]!)))
            result["LOST"] = "the broker lacks a message marked dispatched";
        if (records > sink.Count || published.Any(id => !sink.Seen.ContainsKey(id)))
            result["MISMATCH"] = "the broker has records the publisher did not report";
        if (missing > 0)
            result["LOST"] = $"positions passed {missing} records missing from the inbox";
        if (
            held.Count != await db.ScalarAsync("SELECT COUNT(*) FROM bench.inbox")
            || !held.IsSubsetOf(published)
        )
            result["MISMATCH"] = "the inbox has a message absent from the broker";
        if (sink.Duplicates > 0)
            result["DUPLICATES"] = sink.Duplicates;
        if (!intake.Failures.IsEmpty)
            result["intakeFailures"] = intake.Failures.Select(f => f.ToString()).Take(3).ToArray();
        Logged(result, log);
        await Kafka.DeleteAsync(topic);
        return result;
    }

    // What the machine gives: a trivial query, a one-row commit, and the broker with awaited single
    // records.
    public static async Task<Result> BaselineDbAsync(Db db)
    {
        await db.CreateAsync(Work);
        var result = new Result();
        if (Gate.Current is not null)
            await Gate.Current.OpenAsync(result);
        result["loadStart"] = Sys.Load();
        await using var connection = await db.OpenAsync();
        List<double> trivial = [],
            insert = [];
        await using var one = connection.CreateCommand();
        one.CommandText = "SELECT 1";
        var clock = Stopwatch.StartNew();
        for (int i = 0; clock.Elapsed.TotalSeconds < 4; i++)
        {
            long t = Stopwatch.GetTimestamp();
            await one.ExecuteScalarAsync();
            if (i >= 1000)
                trivial.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }

        clock.Restart();
        for (int i = 0; clock.Elapsed.TotalSeconds < 6; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO bench.orders (id, amount) VALUES (@id, 1)";
            Producing.Add(command, "id", Guid.NewGuid());
            long t = Stopwatch.GetTimestamp();
            await command.ExecuteNonQueryAsync();
            if (i >= 50)
                insert.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }

        if (Gate.Current is not null)
            await Gate.Current.CloseAsync(result);
        Stat.Add(result, "selectOne", trivial);
        Stat.Add(result, "insertCommit", insert);
        result["rate"] = Math.Round(1000 / insert.Average(), 1);
        return result;
    }

    public static async Task<Result> BaselineKafkaAsync(int tasks, double? linger, int seconds = 10)
    {
        string topic = await Kafka.TopicAsync();
        using var producer = Kafka.Producer(linger);
        var result = new Result { ["loadStart"] = Sys.Load() };
        var latencies = new ConcurrentBag<List<double>>();
        var cpu = Sys.Read();
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(
            Enumerable
                .Range(0, tasks)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        List<double> mine = [];
                        while (watch.Elapsed.TotalSeconds < seconds + 2)
                        {
                            var message = Producing.Message(Guid.NewGuid());
                            long t = Stopwatch.GetTimestamp();
                            await producer.ProduceAsync(
                                topic,
                                KafkaEnvelope.ToMessage(
                                    message,
                                    Db.Producer,
                                    Encoding.UTF8.GetBytes(message.MessageId.ToString()),
                                    null
                                )
                            );
                            if (watch.Elapsed.TotalSeconds > 2)
                                mine.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                        }

                        latencies.Add(mine);
                    })
                )
        );
        foreach (var (key, value) in Sys.Usage(cpu, Sys.Read()))
            result[key] = value;
        result["rate"] = Math.Round(latencies.Sum(l => l.Count) / (double)seconds, 1);
        Stat.Add(result, "publish", latencies.SelectMany(l => l));
        await Kafka.DeleteAsync(topic);
        return result;
    }
}
