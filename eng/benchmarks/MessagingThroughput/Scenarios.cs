using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.Kafka;
using Microsoft.Extensions.Hosting;
using IsolationLevel = System.Data.IsolationLevel;

namespace MessagingThroughput;

using Result = Dictionary<string, object>;

internal static class Scenarios
{
    private const string Work = "work";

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

    // Dispatch alone: drains a restored table with the hosted workers. Without a window it runs
    // until the table is empty and reports the tenths; with one it stops after the window and
    // reports the rate in it.
    public static async Task<Result> DrainAsync(
        Db db,
        string template,
        int pending,
        int alreadyDispatched,
        int workers,
        Pub pub,
        double windowSeconds = 0,
        bool ef = false,
        bool sizes = false,
        Func<Task>? beside = null,
        double limitSeconds = 45,
        int batchSize = 1
    )
    {
        await db.CloneAsync(template, Work);
        Result? before = sizes ? await db.SizesAsync("outbox") : null;
        var sink = new Sink(pending);
        if (windowSeconds == 0)
            sink.Target = pending;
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
            if (windowSeconds > 0)
            {
                await WithinAsync(sink.Done.Task, TimeSpan.FromSeconds(warm + windowSeconds));
                int now = Math.Min(sink.Count, sink.At.Length);
                long from = started + (long)(warm * Stopwatch.Frequency),
                    to = Stopwatch.GetTimestamp();
                int counted = 0;
                for (int i = 0; i < now; i++)
                    if (sink.At[i] >= from && sink.At[i] <= to)
                        counted++;
                result["rate"] = Math.Round(
                    counted / Stopwatch.GetElapsedTime(from, to).TotalSeconds,
                    1
                );
            }
            else
            {
                // A drain that a slow disk stretches stops at the limit and reports what it
                // reached.
                await WithinAsync(sink.Done.Task, TimeSpan.FromSeconds(limitSeconds));
                int n = Math.Min(sink.Count, pending);
                bool whole = n == pending;
                double Rate(int from, int to) =>
                    Math.Round(
                        (to - from)
                            / Stopwatch.GetElapsedTime(sink.At[from], sink.At[to]).TotalSeconds,
                        1
                    );
                // The array fills in publish order only to within a few entries, so the tenths are
                // read from sorted times.
                var times = sink.At.Take(n).Where(t => t != 0).Order().ToArray();
                times.CopyTo(sink.At, 0);
                n = times.Length;
                int tenth = pending / 10;
                result["rate"] = Rate(0, n - 1);
                if (n > tenth)
                    result["firstTenth"] = Rate(0, tenth);
                if (whole)
                    result["lastTenth"] = Rate(pending - 1 - tenth, pending - 1);
                result["tenths"] = Enumerable
                    .Range(0, n / tenth)
                    .Select(t => Rate(t * tenth, Math.Min(n - 1, (t + 1) * tenth)))
                    .ToArray();
                result["seconds"] = Math.Round(
                    Stopwatch.GetElapsedTime(sink.At[0], sink.At[n - 1]).TotalSeconds,
                    1
                );
                result["whole"] = whole;
            }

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
        public int Queued,
            Repeats;
        public readonly ConcurrentQueue<Exception> Failures = new();
    }

    // The receiver of the Delivery sample without EF Core: one record at a time on a thread of its
    // own, one transaction for each intake, and then the record's position. commitEvery above 1
    // commits positions less often.
    private static Thread[] StartIntake(
        Db db,
        string topic,
        int consumers,
        int commitEvery,
        Intake intake,
        InboxTimes times,
        CancellationToken token
    )
    {
        string group = "billing-" + Guid.NewGuid().ToString("N");
        var threads = Enumerable
            .Range(0, consumers)
            .Select(_ => new Thread(() =>
            {
                using var consumer = new ConsumerBuilder<byte[], byte[]>(
                    new ConsumerConfig
                    {
                        BootstrapServers = Containers.KafkaBootstrap,
                        GroupId = group,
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
                        var record = consumer.Consume(token);
                        long at = Stopwatch.GetTimestamp();
                        var message = KafkaEnvelope.Read(record.Message, Db.Producer);
                        times.Delivered.TryAdd(message.MessageId, at);
                        var outcome = ReceiveAsync(db, inbox, message).GetAwaiter().GetResult();
                        if (commitEvery == 1)
                            consumer.Commit(record);
                        else
                        {
                            consumer.StoreOffset(record);
                            if (++uncommitted % commitEvery == 0)
                                consumer.Commit();
                        }

                        Interlocked.Increment(
                            ref outcome == InboxReceiveResult.Queued
                                ? ref intake.Queued
                                : ref intake.Repeats
                        );
                    }
                }
                catch (OperationCanceledException) { }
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

    private static async Task<InboxReceiveResult> ReceiveAsync(
        Db db,
        IInbox<Store> inbox,
        IncomingMessage message
    )
    {
        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted
        );
        var result = await inbox.ReceiveAsync(transaction, Db.Subscription, message);
        await transaction.CommitAsync();
        return result;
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
            var threads = StartIntake(db, topic, consumers, commitEvery, intake, times, stop.Token);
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
                thread.Join(TimeSpan.FromSeconds(20));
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
        Func<Task>? beside = null
    )
    {
        await db.CloneAsync(template, Work);
        Result? before = sizes ? await db.SizesAsync("inbox") : null;
        var times = new InboxTimes();
        var log = new LogCollector();
        using IHost host = Hosts.Processors(db, new HandlerWork(kind), processors, log, times);
        var result = await MeasureAsync(db, async result =>
        {
            await host.StartAsync();
            await Task.Delay(2000);
            int processed = times.Processed;
            long from = Stopwatch.GetTimestamp();
            await Task.Delay(seconds * 1000);
            result["rate"] = Math.Round(
                (times.Processed - processed) / Stopwatch.GetElapsedTime(from).TotalSeconds,
                1
            );
            if (beside is not null)
                await beside();
            await host.StopAsync();
            return times.Processed;
        });
        result["processors"] = processors;
        result["attemptsNoWork"] = times.Attempts - times.HandlerCalls;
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
        int warm = 6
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
        using IHost dispatch = Hosts.Dispatchers(db, kafka, each, log, attempts);
        using IHost process = Hosts.Processors(
            db,
            new HandlerWork(WorkKind.OneRow),
            each,
            log,
            times
        );
        var committed = new ConcurrentDictionary<Guid, long>(8, capacity);
        int offered = 0;
        var result = await MeasureAsync(db, async result =>
        {
            using var stop = new CancellationTokenSource();
            await dispatch.StartAsync();
            await process.StartAsync();
            var threads = StartIntake(db, topic, each, 1, intake, times, stop.Token);
            await Task.Delay(2500);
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
                inboxDepth.Add(intake.Queued - times.Processed);
                await Task.Delay(500);
            }

            long to = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(from, to).TotalSeconds;
            result["offeredRate"] = rate;
            result["enqueuedRate"] = Math.Round((offered - o) / elapsed, 1);
            result["dispatchedRate"] = Math.Round((sink.Count - s) / elapsed, 1);
            result["receivedRate"] = Math.Round((intake.Queued - r) / elapsed, 1);
            result["rate"] = Math.Round((times.Processed - d) / elapsed, 1);
            sampling.Cancel();
            if ((await waits).Take(12).ToDictionary() is { Count: > 0 } states)
                result["connectionStates"] = states;
            // Where the messages wait shows which stage is the slowest.
            result["meanInOutbox"] = Math.Round(outboxDepth.Average(), 1);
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
            long drain = Stopwatch.GetTimestamp() + 12 * Stopwatch.Frequency;
            while (times.Processed < offered && Stopwatch.GetTimestamp() < drain)
                await Task.Delay(50);
            await dispatch.StopAsync();
            stop.Cancel();
            foreach (var thread in threads)
                thread.Join(TimeSpan.FromSeconds(20));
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
            return times.Processed;
        });
        result["each"] = each;
        result["publishMs"] = Math.Round(
            Stopwatch.GetElapsedTime(0, kafka.PublishTicks).TotalMilliseconds
                / Math.Max(1, sink.Count),
            3
        );
        result["dispatchNoWork"] = attempts.Value - sink.Count;
        result["processNoWork"] = times.Attempts - times.HandlerCalls;
        result["enqueued"] = offered;
        long stored = await db.ScalarAsync("SELECT COUNT(*) FROM bench.outbox");
        long waiting = await db.ScalarAsync(
            "SELECT COUNT(*) FROM bench.outbox WHERE dispatched_at IS NULL"
        );
        long effects = await db.ScalarAsync("SELECT COUNT(*) FROM bench.effects");
        result["undrained"] = offered - times.Processed;
        if (stored != offered)
            result["LOST"] = $"committed {offered}, stored {stored}";
        if (effects != times.Processed)
            result["MISMATCH"] = $"processed {times.Processed}, effects {effects}";
        if (stored - waiting > Kafka.Count(topic, 16))
            result["LOST"] = "the broker has fewer records than the outbox marked";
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
