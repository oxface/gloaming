# Recurrence native fixture

Test-owned PostgreSQL recurrence consumer context for
[RecurrenceTests](../../MessagingRecurrencePostgres.IntegrationTests/RecurrenceTests.cs). Rollback
after staging or native save, and a lost commit response, leave durable progress that fresh
planning observes. The maintenance and zoned indication payload adapters are consumer choices.

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingRecurrencePostgres.IntegrationTests/MessagingRecurrencePostgres.IntegrationTests.csproj
```

The [recurrence package](../../../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
states the contract.
