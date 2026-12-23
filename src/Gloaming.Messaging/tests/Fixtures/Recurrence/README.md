# Recurrence fixture

Test-owned PostgreSQL consumer context for the
[recurrence suite](../../MessagingRecurrencePostgres.IntegrationTests/RecurrenceProof.cs). Its
recurrence, due-intent and outbox tables are created from the packages' DDL and read through
read-only row views. The maintenance and zoned indication payloads are consumer choices.

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingRecurrencePostgres.IntegrationTests/MessagingRecurrencePostgres.IntegrationTests.csproj
```

The [recurrence package](../../../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
states the contract.
