# Stock-position regeneration

This finite maintenance command rebuilds the inline state of one existing Inventory stock
position from its event history and commits it. It shows the library's
[complete regeneration operation](../../../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#complete-regeneration-operations),
called through Inventory's
[StockPositionMaintenance](../../modules/Inventory/Inventory/StockPositions/StockPositionMaintenance.cs).
Ordinary Inventory reads and commands never invoke it.

After [`StateDefinition`](../../modules/Inventory/Inventory/StockPositions/StockPositionAggregate.cs)
is raised, commands and the current read refuse each stock position until this command has run for
it. The refusal is an `InvalidDataException` whose text says to regenerate it.

The local operator supplies the Organization key and stock-position ID. The command trusts that
selection and its database credentials; establishing the tenant grants no permission. Use an
already migrated Inventory database and the worker's restricted Inventory login, which a worker
`--role setup` creates ([Wholesale worker](../README.md#logins)). The command refuses any other
connection string and verifies that the login holds exactly its
[declared grants](../WorkerLogins.cs) before it reads any history. It never migrates, seeds or
creates a stream.

```sh
export ConnectionStrings__Inventory='Host=localhost;Database=wholesale;Username=wholesale_worker_inventory;Password=***'
dotnet run --project samples/Wholesale/Worker -- \
  --regenerate-stock wholesale-alpha 8c6e282e-d9ec-455a-8fab-d114c176a7cd
```

## Outcome and exit codes

When the operation ends, the command writes one flushed JSON line to stdout with
`organizationKey`, `stockPositionId`, `outcome`, and nullable `attempts`, `version` and
`reason`. `attempts` and `version` are null when the operation threw: for `cancelled`,
`indeterminate` and a nonretryable `failed`. `reason` is `writer-conflict`, `cancellation` or an
exception type name, never a provider message or connection string. Redirect stdout to keep a log;
the output is not a completion ledger.

| Outcome | Exit code | Meaning |
| --- | --- | --- |
| `completed` | 0 | The commit was acknowledged. `version` is the repaired head; `attempts` above 1 means writer conflicts were retried with a fresh replay. |
| `failed` | 1 | A nonretryable error, or three conflicting attempts (`reason` is `writer-conflict`). |
| `not-found` | 2 | No stream exists for that ID in the selected Organization. |
| `indeterminate` | 4 | The commit acknowledgment failed or was cancelled; the repair may have committed. |
| `cancelled` | 130 | Cancellation before commit. |

Invalid arguments, a missing `ConnectionStrings__Inventory` or a login the startup check refuses
(another connection string, a superuser, or grants other than declared) print a message to stderr
and exit with 64 before any attempt. A login that cannot connect fails as an unhandled provider
error. Ctrl+C requests cancellation. During the startup login check it exits 130 with one stderr
line and no stdout once Npgsql observes the cancellation; Npgsql does not observe it while a
connection is authenticating, so a login stalled there ends at the connection string's `Timeout`
as that unhandled provider error. A hard kill writes no line.

## Host choices

The host allows at most three attempts, 100 ms apart. Inventory's scope factory establishes the
selected tenant in each fresh scope. After cancellation, process death, a failure or an
indeterminate outcome, rerun the same command; it replays the full current history again. The
library contract owns cancellation, conflict classification and the limits on concurrent
writers.

## Executable proofs

`StockRegenerationTests` runs this command against PostgreSQL, including the three-attempt
writer-conflict budget and Ctrl+C and hard-kill child processes on Linux. Use a reachable
Docker Engine; see
[native provider and process tests](../../../../docs/development.md#native-provider-and-process-tests).

```sh
dotnet build samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj \
  --no-build --no-restore --filter-class '*StockRegenerationTests'
```
