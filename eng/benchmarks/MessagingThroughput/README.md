# Messaging throughput

A console program that measures what the outbox and the inbox of
[Gloaming.Messaging](../../../src/Gloaming.Messaging/README.md) carry on PostgreSQL and SQL Server,
with Kafka as the broker. It uses the packages of this checkout and no benchmark library.

It is run by hand. It is not in `Gloaming.slnx`, so CI neither builds nor runs it, and a change of
Messaging's API or tables can leave it in need of repair.

## What it needs

- Linux, the .NET SDK of [global.json](../../../global.json) and Docker with its Compose plugin.
  [`compose.yaml`](compose.yaml) gives each container a fixed address on a network of its own and
  publishes no port, so the program must run on the Docker host.
- A quiet machine. Client, databases and broker share its processors and its disk, and every durable
  commit waits for that disk.
- Free disk space. Each run of `brief`, `intake`, `steps` and the gated plans fails when the disk
  of the working directory has less than 16 GB free.

The processor time of the database and the broker is read from their cgroups, at the paths of
Docker's systemd driver. Elsewhere it reads as zero and counts as other load.

## Run it

Run the commands in this folder. Start the broker and one database, check that the program works,
then measure:

```bash
docker compose up -d --wait kafka pg
dotnet run -c Release -- pg smoke
dotnet run -c Release -- pg short
```

The program takes a database and one or more plans. Its database argument names the Compose
service: `pg`, `mssql`, or `pgstat`, which is PostgreSQL with statement statistics. `pg` and
`pgstat` share an address, so stop one before you start the other. To go on with SQL Server:

```bash
docker compose stop pg
docker compose up -d --wait mssql
dotnet run -c Release -- mssql short
```

Afterwards remove the containers, their volumes and the network:

```bash
docker compose down --volumes
```

## Plans

| Plan | What it measures |
| --- | --- |
| `smoke` | Enqueue, the whole path without and with batches, a drain, a batch claim, processing and one case of each kind of `steps`, briefly and without the gate. It shows that the program works; its rates say nothing |
| `short` | One run for each case without the gate: a commit probe, the whole path with one and with four workers of each kind, on PostgreSQL a batch claim of 1, 10 and 100, and the commit probe again |
| `brief` | One run for each case at a batch size of 1, 10 and 100 of the hosted outbox worker: the whole path with one and with four workers of each kind, and one dispatcher on a filled outbox, with Kafka and with a publisher that does nothing |
| `intake` | One run for each case of the whole path with a dispatcher batch of 10 and up to 1, 10 and 100 records in one intake transaction, with one and with four workers of each kind. `intake:N` selects a positive number of workers of each kind. For example, `intake:4` runs only the cases with four |
| `steps` | One run for each case at a batch size of 1, 10 and 50 of the hosted inbox worker, with one and with four workers: processing alone on a filled inbox, and the whole path with a dispatcher batch of 10 and up to 100 records in one intake transaction. `steps:N` selects a positive number of workers of each kind. See [processing steps](#processing-steps-of-several-deliveries) |
| `pipeline` | The whole path: a business transaction with its enqueue, dispatch to the broker, inbox intake and a handler that writes one row. The offered rate rises until the path no longer sustains it |
| `enqueue` | The business transaction with its enqueue |
| `dispatch` | The hosted dispatchers drain a filled outbox with Kafka, with a publisher that does nothing, with the EF Core connection source and on a table with a history. `dispatch:N` selects a batch size from 1 through 1000. For example, `dispatch:10` names that size in every case. Size 1 uses the default cell names |
| `steady` | Enqueue and dispatch at an offered rate, with latency, backlog and retention beside it |
| `inbox` | Intake and processing from a full topic, and intake alone |
| `process` | Processing alone, on a filled inbox |
| `batch` | A claim and a completion of several messages at once |
| `probe` | Round trips, commits, buffers and log bytes of each operation, counted through a proxy |
| `server` | Dispatch and the inbox with the server's own statement statistics. On PostgreSQL it needs `pgstat` |
| `baseline` | A trivial query and a one-row commit |
| `broker` | Single records awaited from Kafka |

The hosted workers and the storage are the shipped ones, also with a batch size. The batch claim of
`batch` and `short` is not: it is SQL of this program, for the comparison with a claim of one
message. One lease covers the whole batch, and it has no failure accounting.

The receiver is this program's own in every plan. It has the shape of the [Delivery
sample](../../../src/Gloaming.Messaging/samples/Delivery/README.md#kafka-adapters): it stores one
record in one transaction and then commits the record's position.

In `intake`, `steps` and `smoke` it also takes several records in one transaction: those that are
already there, up to the given number, without waiting for more. Then it commits the last position
of each partition. This is there to be measured and is not a recommendation. `steps` and its case
of the whole path in `smoke` store those records in the order of the inbox's key, as the
[inbox guide](../../../src/Gloaming.Messaging/docs/inbox.md#store-several-deliveries-in-one-transaction)
says; `intake` stores them as they arrive. On SQL Server, several intake loops that take more than
one record per transaction can deadlock, and [the package's
README](../../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#deadlocks-to-expect)
advises one intake per transaction or the order of the inbox's key. The receiver stores the same
records again after a deadlock.

## The commit probe

A rate means little without the speed of the disk at that moment. The probe commits single rows on
the database under test and records the median time of a commit. Compare two results only when
their probes agree.

- `short` probes before its first case and after its last one. When the two differ much, repeat the
  whole pass.
- `brief` and `intake` probe for three seconds before and after each run. They repeat a run once
  whose two probes differ by more than a factor of 1.5, but don't wait for a quiet disk. `brief`
  also probes before its first case and after its last one.
- `steps` probes for one second before and after each run and never repeats a run.
  A run whose probes differ by more than a factor of 1.5 is marked `under load`.
- The other plans, except `smoke`, `probe` and `broker`, are gated: they probe before and after each
  run. A run starts when the probe is within 1.5 times the best value seen on that database, or
  after thirty minutes. A run whose two probes differ by more than a factor of 1.5 is repeated once.
- Each cell of a gated plan runs three times, except a step of `pipeline`, which runs once.

## Processing steps of several deliveries

The plan `steps` shows what a batch size of the hosted inbox worker gains. A worker with a size of
`N` locks up to `N` deliveries with one statement, handles them in one transaction and commits once.

| Cells | What runs | Cases | Planned for each case |
| --- | --- | --- | --- |
| `steps alone processors=P step=N` | `P` inbox workers on 200,000 waiting deliveries | `P` 1 and 4, `N` 1, 10 and 50 (6 cases) | 2 s warm-up, 8 s measured, 4 s for probes and settling |
| `steps pipeline each=P batch=10 intake=100 step=N` | `P` dispatchers, intake loops and inbox workers | `P` 1 and 4, `N` 1, 10 and 50 (6 cases) | 2.5 s start, 4 s warm-up, 12 s measured, 4 s for probes and settling, up to 6 s waiting for the backlog |

The program prints the planned intervals for a fresh pass. They total 255 seconds per database
or 127.5 seconds for the six cases of `steps:1` or `steps:4`. Each case includes two one-second
commit probes and two seconds of settling. On one four-processor machine, the estimate
for a fresh pass is about five minutes on PostgreSQL and six on SQL Server, including
building the filled inbox, six restores, shutdown and verification. Disk speed and
other load can change these times.

Both kinds of cases use the program's plain handler, which inserts one row on the step's
transaction, and its plain transaction source. Above 1 the worker creates a scope and a handler for
each delivery. An EF handler above 1 also pays for a context and a
[join](../../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md#joining-the-steps-transaction)
for each delivery, which this plan does not measure.

Run it on each database, then remove the containers:

```bash
docker compose up -d --wait kafka pg
dotnet run -c Release -- pg steps
docker compose stop pg
docker compose up -d --wait mssql
dotnet run -c Release -- mssql steps
docker compose down --volumes
```

A finished cell is skipped. To measure again, delete its lines from the results file.

Read the two kinds apart. For processing alone, the rates and the commits and log bytes of a
delivery:

```bash
dotnet run -c Release -- report out/pg.jsonl "steps alone" rate,meanProcessBatch,commitsPerMsg,walBytesPerMsg
```

For the whole path, also where the messages wait and how long a delivery waits in the inbox:

```bash
dotnet run -c Release -- report out/pg.jsonl "steps pipeline" rate,receivedRate,behindEnd,cpuOther,meanInOutbox,meanInBroker,meanInInbox,latencyP50,latencyP95,meanProcessBatch,meanIntakeBatch
dotnet run -c Release -- report out/pg.jsonl "steps pipeline" rate,meanBatch,commitsPerMsg,walBytesPerMsg
```

On SQL Server, read `out/mssql.jsonl` and give `logBytesPerMsg,logFlushesPerMsg,batchesPerMsg` in
place of `walBytesPerMsg`.

- `rate` counts deliveries processed per second during measurement. A commit of ten
  successful deliveries counts ten. `messages` includes warm-up and shutdown, and the
  drain on the whole path.
- `meanProcessBatch` averages deliveries locked per nonempty step over the whole run.
  The `gloaming.messaging.batch.size` metric with operation `process` records the lock
  count before handling. It includes steps that later roll back. A request for one
  records nothing, so the field is blank for `step=1`. A low mean can mean that few
  deliveries were available to each worker.
- In `steps pipeline`, `latencyP50` and `latencyP95` are milliseconds from the intake
  loop collecting a group to the processing commit. They include decoding, sorting and
  intake. They cover IDs first seen during measurement that finish by shutdown, including
  the drain. `latencyN` counts those IDs. When `undrained` is above 0, deliveries were
  not finished, and `latency…` leaves them out. Processing alone has no arrival times. In
  `steady` the same columns measure enqueue commit to publisher acceptance.
- The eight producers can limit throughput on the whole path. Each pauses when it sees
  at least 500 committed enqueues still awaiting processing. Every half second the
  program samples committed enqueues minus processed deliveries. `behindEnd` is the
  rounded mean of the last six samples before the drain. A value well below 500 with
  little waiting at any stage suggests the producers may set the rate. In that case,
  compare processing sizes on the filled inbox. More producers may be needed to
  measure the capacity of the other stages.
- A large `meanInInbox` with small `meanInOutbox` and `meanInBroker` suggests processing
  limits throughput. A large `meanInBroker` with little in the inbox and `receivedRate`
  near `rate` points to intake or broker delivery. Use processing alone to judge the
  batch gain in that case. On SQL Server, concurrent intake transactions can queue
  for key ranges even in key order. The run's `waits` can show `LCK_M_RS_U` summed
  across sessions, including the drain.
- The server counters cover the whole run and divide by `messages`. They include other
  stages on the whole path. `commitsPerMsg` uses database commits on PostgreSQL, including
  read-only transactions, and the database's write transaction counter on SQL Server.
  `walBytesPerMsg` uses PostgreSQL's cluster-wide WAL position. SQL Server reports
  database log bytes flushed and flushes in `logBytesPerMsg` and `logFlushesPerMsg`,
  and server-wide batch requests in `batchesPerMsg`. These are not round-trip counts.
- `attemptsNoWork` and `processNoWork` are -1 above a size of 1, because they compare one attempt
  with one delivery.

The result compares the three sizes on one machine with its disk at that time. It is one run for
each case, without the gate and with short windows, on a machine that client, database and broker
share, so it carries no range and a small difference says nothing. Compare cells whose probes agree,
and repeat a case before you rely on it. The handler does little, so a handler with more work of its
own gains less. The whole path pauses its producers at about 500 outstanding messages, so its
latency is not that of an offered load and its steps stay below that number. The plan does not
measure sizes between or above the three, the EF handler or a handler that fails.

## Results

`smoke` replaces `out/smoke.jsonl` each time. Other plans write one JSON line per run in
`out/<database>.jsonl`, which Git ignores. A finished cell is skipped, so an interrupted plan can be
started again. `pipeline` is different, because each step depends on the one before it: delete its
lines from the file before you start it again. To measure a finished cell again, delete its lines or
the whole folder. `out/<database>.best` holds the best probe; delete it on another machine or disk.

Print a results file as a Markdown table, optionally with the cells that start with a text and with
other fields:

```bash
dotnet run -c Release -- report out/pg.jsonl short
dotnet run -c Release -- report out/pg.jsonl "batch=" rate,walBytesPerMsg
```

For the whole path these fields show which stage is the slowest and how full the batches are:

```bash
dotnet run -c Release -- report out/pg.jsonl intake rate,meanInOutbox,meanInBroker,meanInInbox,meanBatch,meanIntakeBatch
```

For the whole path, `rate` counts processed deliveries per second after warm-up and before
the final drain. `enqueuedRate`, `dispatchedRate` and `receivedRate` count committed enqueues,
publisher acceptances and newly stored messages over the same interval. In `brief` and `intake`
eight producers run for five seconds of warm-up and twenty seconds of measurement, and in `steps`
for the times above. Each pauses when it sees 500 outstanding messages. Concurrent enqueues can push
the count above 500.

Every half second the program samples differences between these counts. `meanInOutbox`,
`meanInBroker` and `meanInInbox` estimate the average backlog between successive stages.
Retries and concurrent counter updates can affect the estimates.

Over the entire run, including warm-up and drain, `meanBatch` averages the nonempty claims
reported by the dispatcher, and `meanProcessBatch` the nonempty steps reported by the inbox
processor. A dispatch that asks for one message records no batch size, so a worker configured for
one reports none. `meanIntakeBatch` averages the records per committed intake,
including repeats. `positionMs` averages the time of a successful position commit.
`redelivered` counts records the inbox already held. `intakeDeadlocks` counts transactions
retried after a deadlock.

A value is the median of the runs, with their range when they differ. `rate` is messages a second,
times are in milliseconds and `cpu…` is the average number of processors in use. The flags of a
cell mean:

- `LOST` signals missing work. In the whole path the program checks the outbox count, looks
  for each marked message in the topic and checks each record below its partition's committed
  position against the inbox.
- `DUPLICATES` counts repeated publisher acceptances or handler commits for the same message ID.
- `REPEATED` counts outbox rows claimed more than once. A retry can succeed without a duplicate.
- `MISMATCH` signals inconsistent counts or unexpected message identities. Read the run's
  line before trusting its rate. When a drain reaches its deadline, a cancelled publication
  can still reach the broker and leave its outbox row leased. A surplus above `leftLeased`
  needs another explanation. A surplus at or below it can still include an extra copy.
- An `EMPTY` run of `steps` or its smoke cases has no processed delivery in the measured window,
  or no new intake there on the whole path. Discard the rate even if the drain finishes.
  Delete that cell's lines to repeat it.
- `EXHAUSTED` means retention found no old rows to delete, or processing alone finished
  the filled inbox by shutdown. In the latter case the rate may include idle time.
- Discard the rate if the processed count disagrees with the inbox (`MISMATCH`) or the
  log shows a completion failure. The report still shows the rate and flags.
- `FAILED`, `intakeFailures`, `log`: a run or an intake loop threw, or a worker logged a warning or
  an error. The line holds the text.
- `under load`: the disk or the machine was busy.

`sustained`, in a run's line, says whether an offered rate was kept, and `undrained` counts what a
run left unfinished.

A timed dispatch drain counts publisher acceptances per second after two seconds of warm-up.
The warm-up and the deadline count from before the host starts, so the startup is part of the
warm-up. The drain ends at the deadline or when the program confirms that no row awaits dispatch.
`drained` means it confirmed this by the deadline. If the drain finishes during warm-up, the rate
covers the entire drain, the startup of the host included. Compare early drains only with results
that also stop the clock on exhaustion. A rate averaged over the full time limit is incomparable
when the backlog runs out early.
