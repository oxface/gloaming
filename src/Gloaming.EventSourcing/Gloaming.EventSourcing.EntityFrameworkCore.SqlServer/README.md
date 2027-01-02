# Gloaming.EventSourcing.EntityFrameworkCore.SqlServer

Recognizes a unique violation on SQL Server, so that an event store on EF Core can tell a lost race for a stream
from other failed saves.

## When to use it

Your application stores events with
[Gloaming.EventSourcing.EntityFrameworkCore](../Gloaming.EventSourcing.EntityFrameworkCore/README.md) on SQL Server.
Two writers that create the same stream, or append the same version, can lose with a unique violation. SQL Server's
driver reports it only through an error number, so `EventStreamConflicts` and `AggregateRegenerator` need this rule
to count it as a lost race. PostgreSQL and SQLite need no such package.

## Install

```bash
dotnet add package Gloaming.EventSourcing.EntityFrameworkCore.SqlServer
```

It brings `Gloaming.EventSourcing.EntityFrameworkCore` and Microsoft.Data.SqlClient 7.1.2 or later, and not EF Core's
SQL Server provider, which your context selects.

## Example

```csharp
catch (DbUpdateException failure)
    when (EventStreamConflicts.IsStreamConflict(failure, new SqlServerUniqueViolations()))
{
    // Another writer won this stream: load and decide again in a fresh context.
}
```

For a regeneration, set the same rule in its options:

```csharp
var options = new AggregateRegenerationOptions
{
    MaxAttempts = 3,
    UniqueViolations = new SqlServerUniqueViolations(),
};
```

## Guides

- [Classifying a lost race](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#classifying-a-lost-race): what
  counts as one, and what to do in a save that also writes rows of your own.
- [Regenerate one stream](../docs/maintenance.md#regenerate-one-stream): which failures `MaxAttempts` repeats.

## What it recognizes

`SqlServerUniqueViolations` returns true for a `SqlException` whose `Number` is 2627, a primary key or unique
constraint, or 2601, a unique index. `Number` is the number of the first error, when the server reported several.
Every other exception returns false, a deadlock (1205) included. It has no state, so you can keep one instance.

It doesn't tell whose table was violated. `EventStreamConflicts` gives it only the immediate inner exception of the
failed save, and then goes by the rows that EF names in the failure. **EF can name an event row for a duplicate in an
unrelated table of yours,** when one save writes both, and your own duplicate is then taken for a lost race. Save your
rows and the append [separately, in one
transaction](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#classifying-a-lost-race).
