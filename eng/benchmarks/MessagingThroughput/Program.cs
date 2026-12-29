using System.Globalization;
using Gloaming.Messaging;
using MessagingThroughput;
using static MessagingThroughput.Scenarios;

// pg|pgstat|mssql plan...               runs plans against that database; dispatch:N drains in
//                                        batches of N, intake:N and steps:N use N workers of
//                                        each kind
// report out/pg.jsonl [prefix] [fields]  prints a results file as a Markdown table
if (args is ["report", var file, .. var filter])
{
    Report.Print(file, filter.ElementAtOrDefault(0), filter.ElementAtOrDefault(1));
    return;
}

if (args is not [("pg" or "pgstat" or "mssql") and var which, _, ..])
{
    Console.WriteLine("usage: pg|pgstat|mssql plan...  or  report file.jsonl [prefix] [fields]");
    Environment.ExitCode = 2;
    return;
}

// The dispatch plan takes the workers' batch size after a colon, as in dispatch:100, and the intake
// and steps plans the number of workers of each kind, as in intake:4. A wrong option ends the
// program before it touches the database.
const int MaxBatch = MessagingStorageRules.MaxDispatchBatchSize;
var plans = new List<(string Argument, string Plan, int? Option)>();
foreach (string argument in args.Skip(1))
{
    var parts = argument.Split(':');
    if (parts.Length == 1)
    {
        plans.Add((argument, argument, null));
        continue;
    }

    if (
        parts is not [("dispatch" or "intake" or "steps"), var number]
        || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
        || value < 1
        || (parts[0] == "dispatch" && value > MaxBatch)
    )
    {
        Console.Error.WriteLine(
            $"Invalid plan '{argument}'. Use dispatch:1 through dispatch:{MaxBatch}, "
                + "or intake:N or steps:N with a positive number of workers."
        );
        Environment.ExitCode = 2;
        return;
    }

    plans.Add((argument, parts[0], value));
}

bool postgres = which != "mssql";
Db Connect() =>
    postgres
        ? new PostgresDb(Containers.PostgresHost, Containers.PostgresPort) { Name = "pg" }
        : new SqlServerDb(Containers.SqlServerHost, Containers.SqlServerPort) { Name = "mssql" };

Db db = Connect();
Sys.DatabaseContainer = Containers.Prefix + which;
const string Out = "out";
Directory.CreateDirectory(Out);
var runner = new Runner(Path.Combine(Out, which + ".jsonl"));
Gate.Current = new Gate(Connect(), Path.Combine(Out, db.Name + ".best"));
await Gate.Current.PrepareAsync();

async Task Template(string name, Func<Task> fill)
{
    if (await db.HasTemplateAsync(name))
        return;

    Console.WriteLine($"{DateTime.Now:HH:mm:ss} building {name}");
    string source = name.Replace("tpl", "src");
    await db.CreateAsync(source);
    await fill();
    await db.SaveTemplateAsync(name);
    if (db is SqlServerDb)
        await db.DropAsync(source);
}

// Each returns the name of a database that a scenario restores before it measures.
async Task<string> Pending(int n)
{
    await Template($"tpl_pending_{n}", () => db.FillOutboxAsync(n));
    return $"tpl_pending_{n}";
}

// A table of n messages of which nine tenths have been claimed and completed, with the dead
// versions that this leaves.
async Task<string> Tail(int n)
{
    await Template($"tpl_tail_{n}", async () =>
    {
        await db.FillOutboxAsync(n);
        int left = n * 9 / 10;
        while (left > 0)
        {
            await using var connection = await db.OpenAsync();
            var claimed = await BatchClaimAsync(db, connection, Math.Min(500, left));
            await BatchCompleteAsync(
                db,
                connection,
                claimed[0].Token,
                [.. claimed.Select(m => m.Message.MessageId)]
            );
            left -= claimed.Count;
        }
    });
    return $"tpl_tail_{n}";
}

async Task<string> Finished(int n)
{
    await Template($"tpl_finished_{n}", () => db.FillFinishedAsync(n));
    return $"tpl_finished_{n}";
}

async Task<string> Inbox(int n)
{
    await Template($"tpl_inbox_{n}", () => db.FillInboxAsync(n));
    return $"tpl_inbox_{n}";
}

// A commit probe as a cell of its own.
async Task<Dictionary<string, object>> CommitProbeAsync(Gate gate) =>
    new() { ["medianMs"] = await gate.ProbeAsync(), ["loadStart"] = Sys.Load() };

// Runs the cells of a plan with a short probe before and after each run, without waiting for a quiet
// disk.
const int BriefProbeSeconds = 3;
async Task BrieflyAsync(Func<Task> cells, int probeSeconds = BriefProbeSeconds)
{
    var gate = Gate.Current!;
    double seconds = gate.Seconds,
        limit = gate.LimitMinutes;
    gate.Seconds = probeSeconds;
    gate.LimitMinutes = 0;
    await cells();
    gate.Seconds = seconds;
    gate.LimitMinutes = limit;
}

foreach (var (argument, plan, option) in plans)
{
    Console.WriteLine($"{DateTime.Now:HH:mm:ss} === {which} {argument}");
    switch (plan)
    {
        // Enqueue, the whole path, a drain, a batch claim and processing for a few seconds each,
        // without the gate. It shows that the program works; its rates say nothing.
        case "smoke":
        {
            var gate = Gate.Current;
            Gate.Current = null;
            string smoke = Path.Combine(Out, "smoke.jsonl");
            File.Delete(smoke);
            var quick = new Runner(smoke);
            Task Once(string cell, Func<Task<Dictionary<string, object>>> run) =>
                quick.CellAsync(cell, "rate", run, 1);

            await Once("enqueue", () => EnqueueAsync(db, 4, 1, seconds: 1, warmup: 1));
            await Once("pipeline", () => PipelineAsync(db, 40, 4, seconds: 2, warm: 1));
            string pending = await Pending(1_000);
            await Once("drain ef", () =>
                DrainAsync(db, pending, 1_000, 0, 2, Pub.KafkaNoLinger, 1, ef: true)
            );
            await Once("pipeline batch", () =>
                PipelineAsync(db, 0, 4, seconds: 2, warm: 1, batchSize: 100, intakeBatch: 100)
            );
            await Once("batch", () => BatchAsync(db, pending, 1_000, 4, 100, 1, broker: true));
            string full = await Inbox(1_000);
            await Once("process", () => ProcessAsync(db, full, 4, WorkKind.OneRow, seconds: 1));
            // Enough deliveries that some are left after the warm-up.
            string many = await Inbox(20_000);
            await Once("steps alone", () =>
                ProcessAsync(db, many, 4, WorkKind.OneRow, seconds: 1, step: 10, mustNotEmpty: true)
            );
            await Once("steps pipeline", () =>
                PipelineAsync(
                    db,
                    0,
                    4,
                    seconds: 2,
                    warm: 1,
                    batchSize: 10,
                    intakeBatch: 100,
                    step: 10,
                    sortedIntake: true,
                    inboxLatency: true
                )
            );
            Gate.Current = gate;
            break;
        }

        case "baseline":
            await runner.CellAsync("baseline db", "rate", () => BaselineDbAsync(db));
            break;

        // The short pass: one run for each case, a commit probe before and after, no gate.
        case "short":
        {
            var probe = Gate.Current!;
            Gate.Current = null;
            await runner.CellAsync(
                "short probe before",
                "medianMs",
                () => CommitProbeAsync(probe),
                1
            );
            foreach (int each in new[] { 1, 4 })
                await runner.CellAsync(
                    $"short pipeline each={each}",
                    "rate",
                    () => PipelineAsync(db, 0, each, 30, 8),
                    1
                );

            if (postgres)
            {
                string pending = await Pending(50_000);
                foreach (int batch in new[] { 1, 10, 100 })
                    await runner.CellAsync(
                        $"short batch={batch} workers=1",
                        "rate",
                        () => BatchAsync(db, pending, 50_000, 1, batch, 18),
                        1
                    );
            }

            await runner.CellAsync(
                "short probe after",
                "medianMs",
                () => CommitProbeAsync(probe),
                1
            );
            Gate.Current = probe;
            break;
        }

        // The batch sizes of the hosted outbox worker: one run for each case, and a longer probe
        // before the first and after the last.
        case "brief":
        {
            const int backlog = 200_000;
            int[] workers = [1, 4],
                batches = [1, 10, 100];
            Pub[] publishers = [Pub.KafkaNoLinger, Pub.Noop];
            var gate = Gate.Current!;
            await runner.CellAsync(
                "brief probe before",
                "medianMs",
                () => CommitProbeAsync(gate),
                1
            );
            string pending = await Pending(backlog);
            await BrieflyAsync(async () =>
            {
                foreach (int each in workers)
                foreach (int batch in batches)
                    await runner.CellAsync(
                        $"brief pipeline each={each} batch={batch}",
                        "rate",
                        () => PipelineAsync(db, 0, each, 20, 5, batch),
                        1
                    );

                foreach (var pub in publishers)
                foreach (int batch in batches)
                    await runner.CellAsync(
                        $"brief drain {(pub == Pub.Noop ? "noop" : "kafka0")} workers=1 batch={batch}",
                        "rate",
                        () => DrainAsync(db, pending, backlog, 0, 1, pub, 15, batchSize: batch),
                        1
                    );
            });
            await runner.CellAsync(
                "brief probe after",
                "medianMs",
                () => CommitProbeAsync(gate),
                1
            );
            break;
        }

        // The whole path with up to so many records in one intake transaction: one run for each
        // case.
        case "intake":
        {
            int[] workers = option is { } only ? [only] : [1, 4],
                batches = [1, 10, 100];
            await BrieflyAsync(async () =>
            {
                foreach (int each in workers)
                foreach (int records in batches)
                    await runner.CellAsync(
                        $"intake pipeline each={each} batch=10 intake={records}",
                        "rate",
                        () => PipelineAsync(db, 0, each, 20, 5, 10, records),
                        1
                    );
            });
            break;
        }

        // The batch size of the hosted inbox worker: processing alone and the whole path.
        // One attempt per cell. Include the drain allowance in the plan.
        case "steps":
        {
            const int backlog = 200_000,
                aloneSeconds = 8,
                pathWarm = 4,
                pathSeconds = 12,
                probeSeconds = 1,
                drainSeconds = 6;
            int[] workers = option is { } only ? [only] : [1, 4],
                steps = [1, 10, 50];
            double probes = 2 * probeSeconds + Gate.SettleSeconds,
                planned =
                    workers.Length
                    * steps.Length
                    * (
                        ProcessWarmSeconds
                        + aloneSeconds
                        + probes
                        + PipelineStartSeconds
                        + pathWarm
                        + pathSeconds
                        + probes
                        + drainSeconds
                    );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{2 * workers.Length * steps.Length} cases, {planned:0.#} s planned including drain waits, plus setup, shutdown and verification"
                )
            );
            string full = await Inbox(backlog);
            await BrieflyAsync(
                async () =>
                {
                    foreach (int each in workers)
                    foreach (int step in steps)
                        await runner.CellAsync(
                            $"steps alone processors={each} step={step}",
                            "rate",
                            () =>
                                ProcessAsync(
                                    db,
                                    full,
                                    each,
                                    WorkKind.OneRow,
                                    aloneSeconds,
                                    step: step,
                                    mustNotEmpty: true
                                ),
                            runs: 1,
                            attempts: 1
                        );

                    foreach (int each in workers)
                    foreach (int step in steps)
                        await runner.CellAsync(
                            $"steps pipeline each={each} batch=10 intake=100 step={step}",
                            "rate",
                            () =>
                                PipelineAsync(
                                    db,
                                    0,
                                    each,
                                    pathSeconds,
                                    pathWarm,
                                    batchSize: 10,
                                    intakeBatch: 100,
                                    step: step,
                                    sortedIntake: true,
                                    inboxLatency: true,
                                    drainSeconds: drainSeconds
                                ),
                            runs: 1,
                            attempts: 1
                        );
                },
                probeSeconds
            );
            break;
        }

        case "broker":
            foreach (double? linger in new double?[] { 0, null })
            foreach (int tasks in new[] { 1, 8, 32 })
                await runner.CellAsync(
                    $"broker tasks={tasks} linger={(linger is null ? "default" : "0")}",
                    "rate",
                    () => BaselineKafkaAsync(tasks, linger, 6)
                );

            break;

        case "probe":
        {
            await Pending(10_000);
            var (host, port) = postgres
                ? (Containers.PostgresHost, Containers.PostgresPort)
                : (Containers.SqlServerHost, Containers.SqlServerPort);
            using var proxy = new CountingProxy(host, port);
            await runner.CellAsync(
                "probe operations",
                "n",
                () =>
                    Probe.OperationsAsync(
                        db,
                        through =>
                            postgres
                                ? new PostgresDb("127.0.0.1", through)
                                : new SqlServerDb("127.0.0.1", through),
                        proxy
                    ),
                1
            );
            break;
        }

        case "pipeline":
            foreach (int each in new[] { 8, 16 })
            {
                double sustained = 0;
                foreach (
                    double rate in new double[]
                    {
                        100,
                        200,
                        400,
                        600,
                        800,
                        1000,
                        1300,
                        1700,
                        2200,
                        3000,
                        4000,
                        6000,
                        10000,
                    }
                )
                {
                    bool ok = false;
                    async Task<Dictionary<string, object>> Step()
                    {
                        var step = await PipelineAsync(db, rate, each, 12);
                        ok = (bool)step["sustained"];
                        return step;
                    }

                    string cell = $"pipeline step each={each} rate={rate}";
                    await runner.CellAsync(cell, "rate", Step, 1);
                    if (!ok)
                        await runner.CellAsync(cell + " again", "rate", Step, 1);

                    if (!ok)
                        break;

                    sustained = rate;
                }

                if (sustained > 0)
                    await runner.CellAsync($"pipeline each={each} rate={sustained}", "rate", () =>
                        PipelineAsync(db, sustained, each, 40)
                    );
            }

            break;

        case "enqueue":
            foreach (var (producers, per) in new[] { (1, 1), (8, 1), (32, 1), (32, 4) })
                await runner.CellAsync($"enqueue producers={producers} perTx={per}", "rate", () =>
                    EnqueueAsync(db, producers, per, 12, 3)
                );

            break;

        case "dispatch":
        {
            int batchSize = option ?? 1;
            string pending = await Pending(400_000);
            // A cell of another batch size than 1 names it, so that the sizes keep their own results.
            string batched = batchSize == 1 ? "" : $" batch={batchSize}";
            Task<Dictionary<string, object>> Drain(int workers, Pub pub, bool ef = false) =>
                DrainAsync(db, pending, 400_000, 0, workers, pub, 12, ef, batchSize: batchSize);

            foreach (int workers in new[] { 1, 4, 8, 32 })
                await runner.CellAsync($"drain kafka0 workers={workers}{batched}", "rate", () =>
                    Drain(workers, Pub.KafkaNoLinger)
                );

            await runner.CellAsync($"drain kafka5 workers=8{batched}", "rate", () =>
                Drain(8, Pub.KafkaDefaultLinger)
            );
            foreach (int workers in new[] { 1, 4, 8, 32 })
                await runner.CellAsync($"drain noop workers={workers}{batched}", "rate", () =>
                    Drain(workers, Pub.Noop)
                );

            await runner.CellAsync($"drain ef kafka0 workers=8{batched}", "rate", () =>
                Drain(8, Pub.KafkaNoLinger, ef: true)
            );
            string tail = await Tail(400_000);
            await runner.CellAsync($"drain tail kafka0 workers=8{batched}", "rate", () =>
                DrainAsync(
                    db,
                    tail,
                    40_000,
                    360_000,
                    8,
                    Pub.KafkaNoLinger,
                    12,
                    batchSize: batchSize
                )
            );
            break;
        }

        case "steady":
        {
            foreach (double rate in new double[] { 50, 100 })
                await runner.CellAsync($"steady rate={rate}", "rate", () =>
                    SteadyAsync(db, rate, 40, 4)
                );

            string finished = await Finished(1_000_000);
            foreach (var retention in Enum.GetValues<Retention>())
                await runner.CellAsync($"steady history retention={retention}", "rate", () =>
                    SteadyAsync(db, 50, 40, 4, finished, retention, sizes: true)
                );

            break;
        }

        case "inbox":
        {
            string topic = await PrepareTopicAsync(100_000);
            foreach (int n in new[] { 1, 4, 8 })
                await runner.CellAsync($"inbox OneRow processors={n}", "rate", () =>
                    InboxAsync(db, topic, 0, n, n, WorkKind.OneRow, 12)
                );

            await runner.CellAsync("inbox TwentyMs processors=8", "rate", () =>
                InboxAsync(db, topic, 0, 8, 8, WorkKind.TwentyMs, 12)
            );
            await runner.CellAsync("intake only consumers=8", "intakeRate", () =>
                InboxAsync(db, topic, 0, 8, 0, WorkKind.Nothing, 12)
            );
            await Kafka.DeleteAsync(topic);
            break;
        }

        case "process":
        {
            string full = await Inbox(200_000);
            foreach (int n in new[] { 1, 4, 8 })
                await runner.CellAsync($"process OneRow processors={n}", "rate", () =>
                    ProcessAsync(db, full, n, WorkKind.OneRow, 12)
                );

            await runner.CellAsync("process TwentyMs processors=8", "rate", () =>
                ProcessAsync(db, full, 8, WorkKind.TwentyMs, 12)
            );
            break;
        }

        case "batch":
        {
            string pending = await Pending(400_000);
            foreach (int batch in new[] { 1, 10, 100 })
            foreach (int workers in new[] { 1, 4, 8 })
                await runner.CellAsync($"batch={batch} workers={workers}", "rate", () =>
                    BatchAsync(db, pending, 400_000, workers, batch, 10)
                );

            foreach (int batch in new[] { 10, 100 })
            foreach (int workers in new[] { 1, 8 })
                await runner.CellAsync($"batch={batch} kafka0 workers={workers}", "rate", () =>
                    BatchAsync(db, pending, 400_000, workers, batch, 10, broker: true)
                );

            break;
        }

        case "server":
        {
            string pending = await Pending(400_000);
            await runner.CellAsync("server drain kafka0 workers=8", "rate", () =>
                Probe.WithServerViewAsync(db, collect =>
                    DrainAsync(
                        db,
                        pending,
                        400_000,
                        0,
                        8,
                        Pub.KafkaNoLinger,
                        15,
                        sizes: true,
                        beside: collect
                    )
                )
            );
            string topic = await PrepareTopicAsync(100_000);
            await runner.CellAsync("server inbox processors=8", "rate", () =>
                Probe.WithServerViewAsync(db, collect =>
                    InboxAsync(
                        db,
                        topic,
                        0,
                        8,
                        8,
                        WorkKind.OneRow,
                        15,
                        sizes: true,
                        beside: collect
                    )
                )
            );
            await Kafka.DeleteAsync(topic);
            break;
        }

        default:
            throw new ArgumentException($"There is no plan named {plan}.");
    }
}
