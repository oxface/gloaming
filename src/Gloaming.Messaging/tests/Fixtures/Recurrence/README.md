# Recurrence native fixture

Test-owned executable host for PostgreSQL recurrence process recovery.
[RecurrenceTests](../../MessagingOutboxPostgres.IntegrationTests/RecurrenceTests.cs) launch only
their own child and kill it after staging, native save or commit; fresh planning then observes the
durable result. The maintenance and zoned indication payload adapters are consumer choices.

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingOutboxPostgres.IntegrationTests/MessagingOutboxPostgres.IntegrationTests.csproj
```

The [recurrence package](../../../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
states the contract.
