# Gloaming.AdoNet

What Gloaming's storage packages share about the calls that they make through ADO.NET, and about the names
that they write into SQL.

## When to use it

You write storage beside Gloaming's, with SQL on the caller's connection or transaction, and want it to
behave as Gloaming's does:

- A cancelled caller receives `OperationCanceledException` with its own token for
  [these driver failures](#the-callers-cancellation).
- The rows of a command are [read to the end](#rows-of-a-command), so that an error behind the last row is
  not lost.
- An operation refuses [a transaction that it can't use](#the-callers-transaction) before its first
  statement.
- [A name](#names-on-postgresql-and-sql-server) that the database would cut or refuse is refused before it
  enters a statement, and an EF mapping names keys, checks and indexes as the table's DDL text does.

An application that only uses Gloaming's storage needs nothing from here. For a call that goes through EF
Core, use
[`CallerCancellation`](../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors).

## Install

Gloaming's storage packages bring it. For storage of your own:

```bash
dotnet add package Gloaming.AdoNet
```

| Package | Contents |
| --- | --- |
| `Gloaming.AdoNet` | `DriverCallCancellation`, `DatabaseCancellation`, `DriverRows` and `DriverTransaction`, for every database |
| `Gloaming.AdoNet.Postgres` | `PostgresIdentifier` and `PostgresDefaultName` |
| `Gloaming.AdoNet.SqlServer` | `SqlServerIdentifier` and `SqlServerConstraintName` |

None of them needs another one, and each references only the .NET runtime libraries: your connection
supplies the driver.

## Example

```csharp
using Gloaming.AdoNet.StorageAuthoring;

DriverTransaction.RequireOpen(transaction, "Reading the stock");

await using var command = transaction.Connection!.CreateCommand();
command.Transaction = transaction;
command.CommandText = "SELECT sku, quantity FROM warehouse.stock ORDER BY sku";

IReadOnlyList<Stock> stock = await DriverRows.ReadAsync(
    command, row => new Stock(row.GetString(0), row.GetInt32(1)), cancellationToken);
```

## Guides

- [ADO.NET convention](../../docs/adr/0050-messaging-storage-seam.md#adonet-convention): why Gloaming's
  storage uses the base types of ADO.NET.
- [Raw SQL](../../docs/conventions/library-design.md#raw-sql) and
  [transactions and connections](../../docs/conventions/library-design.md#transactions-and-connections):
  the rules that these packages have code for.

The types are in the `StorageAuthoring` namespace of their package. They can change in any release together
with Gloaming's storage packages.

## The caller's cancellation

A driver can report a statement that the caller cancelled as a failure. SqlClient throws `SqlException`,
`InvalidOperationException` or a cancellation without the token, depending on the moment. Two helpers throw
`OperationCanceledException` with the caller's token instead, and with the original exception as the inner
one:

```csharp
int changed = await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
```

| Call | Method |
| --- | --- |
| A command that returns no rows, or one value | `ExecuteNonQueryAsync` and `ExecuteScalarAsync` of both helpers |
| A command that returns rows | [`DriverRows`](#rows-of-a-command). To take the rows one at a time, `ExecuteReaderAsync` and `ReadAsync` of `DatabaseCancellation` |
| Anything else, such as a savepoint or consumer code | `AwaitAndTranslateAsync` of both helpers, with the task that you started |

They differ in what they translate when the token is cancelled:

| The call threw | `DriverCallCancellation`, for exactly one driver call | `DatabaseCancellation`, for work that can run consumer code |
| --- | --- | --- |
| A `DbException` | Translated | Translated |
| A non-cancellation exception wrapping a `DbException` | Translated only for `InvalidOperationException` | Translated |
| An `InvalidOperationException` without one | Translated | Unchanged, because consumer code throws it for reasons of its own |
| An `OperationCanceledException` without the caller's token | Translated | Translated |
| An `OperationCanceledException` with the caller's token | Unchanged | Unchanged |
| Anything else | Unchanged | Unchanged |

While the token is not cancelled, every failure is unchanged. Both helpers check the token when they handle a
failure. A successful task keeps its result even when the token has since been cancelled.

SqlClient and Npgsql need the first column. The second one also serves a driver that reports a cancellation in no
way but a `DbException` or an `OperationCanceledException`, as Microsoft.Data.Sqlite does.

- **The cancellation doesn't tell why the call failed.** With the token cancelled, a unique violation or a
  lost connection is translated as well. The inner exception tells it.
- **Give `AwaitAndTranslateAsync` a task that you started with the same token, in an `async` function.** What
  is thrown before the task exists is not seen. An override of `DbCommand` or `DbDataReader` can throw before
  returning a task, just as consumer code can. The methods that take a command or a reader start the call
  themselves, inside the translation.

  ```csharp
  await DatabaseCancellation.AwaitAndTranslateAsync(HandleAsync(), cancellationToken);

  async Task HandleAsync() => await handler.HandleAsync(message, cancellationToken);
  ```

- **Keep your own refusals outside `DriverCallCancellation`**, because they are
  `InvalidOperationException`s too.

## Rows of a command

`DriverRows` executes a command, reads every row and disposes the reader. The database can still send an
error after the last row, which only the next read or the disposal receives, so stopping early would lose
it. Execution, row and result advances and disposal use `DriverCallCancellation`. Metadata access, value
access and row functions propagate their own exceptions. If reading and disposal both fail, the read failure
wins.

| Method | For |
| --- | --- |
| `ReadAsync` | One result set |
| `ReadSetsAsync` | Two result sets, with a row function for each; a set that did not arrive is empty |
| `ReadLastSetAsync` | A command that changes rows and selects its answer last, on a table that can have a trigger |

A trigger can return result sets of its own before the command's answer. Give the first column of the answer
a name of your own and pass it to `ReadLastSetAsync`. It returns the values of the last set as the driver gave
them, and throws `InvalidOperationException` when that set has another first column or the command returned
none. It reads every row of the other sets too, and fetches values only from a set whose first column has the
name.

## The caller's transaction

`DriverTransaction.RequireOpen` refuses a transaction that has ended, and any while an ambient
`System.Transactions` transaction is current. `RequireReadCommitted` also refuses another isolation level.
Both throw `InvalidOperationException`, which names the operation that you pass and what it needs.

Npgsql keeps the connection of a completed transaction. There `RequireOpen` passes and Npgsql refuses the first
command, and `RequireReadCommitted` throws Npgsql's own `InvalidOperationException`, which doesn't name the
operation.

## Names on PostgreSQL and SQL Server

`PostgresIdentifier.Require` and `SqlServerIdentifier.Require` throw `ArgumentException` for a name that is
blank, contains NUL or is too long: 63 UTF-8 bytes on PostgreSQL, which cuts a longer name without an error,
and 128 UTF-16 code units on SQL Server, which refuses it in every statement. `PostgresIdentifier.IsValid` tells
whether `Require` accepts a name, for a refusal with your own message. Quote the name with your driver's rule.

A migration finds a key, check or index by its name, so an EF mapping of a table must give the name that the
table's DDL text gives:

- **PostgreSQL** names what a DDL text leaves unnamed. `PostgresDefaultName.Of(table, columns, label)` gives
  the same name, cut by PostgreSQL's rule. It doesn't know the names that are taken, for which PostgreSQL adds
  a number to the label.
- **SQL Server** makes up a random name, so the DDL text states one, which must be unique in the schema.
  `SqlServerConstraintName.Of(start, table, end)` replaces `]` with `)` in the table name and shortens only
  that part. Check that the resulting names are unique in the schema.
