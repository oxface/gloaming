# Recurrence native fixture

Test-owned PostgreSQL recurrence consumer context for
[RecurrenceTests](../../MessagingRecurrencePostgres.IntegrationTests/RecurrenceTests.cs). The
context maps the due-intent and recurrence tables; its outbox table is created from the storage
package's DDL and read through a read-only row view. Rollback after staging or native save, and a
lost commit response, leave durable progress that fresh planning observes. The maintenance and
zoned indication payload adapters are consumer choices.

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingRecurrencePostgres.IntegrationTests/MessagingRecurrencePostgres.IntegrationTests.csproj
```

The [recurrence package](../../../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
states the contract.
