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
- Free disk space. Each run of a gated plan fails when the disk of the working directory has less
  than 16 GB free.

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
| `smoke` | Enqueue, the whole path, a drain, a batch claim and processing, briefly and without the gate. It shows that the program works; its rates say nothing |
| `short` | One run for each case without the gate: a commit probe, the whole path with one and with four workers of each kind, on PostgreSQL a batch claim of 1, 10 and 100, and the commit probe again |
| `pipeline` | The whole path: a business transaction with its enqueue, dispatch to the broker, inbox intake and a handler that writes one row. The offered rate rises until the path no longer sustains it |
| `enqueue` | The business transaction with its enqueue |
| `dispatch` | The hosted dispatchers on a filled outbox: with Kafka, with a publisher that does nothing, with the EF Core connection source and on a table with a history. `dispatch:10` gives each worker a batch size of 10 and names it in every case |
| `steady` | Enqueue and dispatch at an offered rate, with latency, backlog and retention beside it |
| `inbox` | Intake and processing from a full topic, and intake alone |
| `process` | Processing alone, on a filled inbox |
| `batch` | A claim and a completion of several messages at once |
| `probe` | Round trips, commits, buffers and log bytes of each operation, counted through a proxy |
| `server` | Dispatch and the inbox with the server's own statement statistics. On PostgreSQL it needs `pgstat` |
| `baseline` | A trivial query and a one-row commit |
| `broker` | Single records awaited from Kafka |

The hosted workers and the storage are the shipped ones, also in `dispatch:10`. The batch claim of
`batch` and `short` is not: it is SQL of this program, for the comparison with a claim of one
message. One lease covers the whole batch, and it has no failure accounting.

## The commit probe

A rate means little without the speed of the disk at that moment. The probe commits single rows on
the database under test and records the median time of a commit. Compare two results only when
their probes agree.

- `short` probes before its first case and after its last one. When the two differ much, repeat the
  whole pass.
- The other plans, except `smoke`, `probe` and `broker`, are gated: they probe before and after each
  run. A run starts when the probe is within 1.5 times the best value seen on that database, or
  after thirty minutes. A run whose two probes differ by more than a factor of 1.5 is repeated once.
- Each cell of a gated plan runs three times, except a step of `pipeline`, which runs once.

## Results

Each run is one JSON line in `out/<database>.jsonl`, which Git ignores. A finished cell is skipped,
so an interrupted plan can be started again. `pipeline` is different, because each step depends on
the one before it: delete its lines from the file before you start it again. To measure a finished
cell again, delete its lines or the whole folder. `out/<database>.best` holds the best probe; delete
it on another machine or disk.

Print a results file as a Markdown table, optionally with the cells that start with a text and with
other fields:

```bash
dotnet run -c Release -- report out/pg.jsonl short
dotnet run -c Release -- report out/pg.jsonl "batch=" rate,walBytesPerMsg
```

A value is the median of the runs, with their range when they differ. `rate` is messages a second,
times are in milliseconds and `cpu…` is the average number of processors in use. The flags of a
cell mean:

- `LOST`, `DUPLICATES`, `REPEATED`, `MISMATCH`: what the publisher or the handler accepted differs
  from what the table or the broker holds. Read the run's line before you trust its rate.
- `EXHAUSTED`: retention ran out of old rows during the run, so part of it measured no deletes.
- `FAILED`, `intakeFailures`, `log`: a run or an intake loop threw, or a worker logged a warning or
  an error. The line holds the text.
- `under load`: the disk or the machine was busy.

`sustained`, in a run's line, says whether an offered rate was kept, and `undrained` counts what a
run left unfinished.
