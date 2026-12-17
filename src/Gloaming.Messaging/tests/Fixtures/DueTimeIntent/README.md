# DueTimeIntent: finite due-time consumers

Test-owned consumers of the public finite occurrence operations
([`PostgresDueIntents`](../../../Gloaming.Messaging.EntityFrameworkCore.Postgres/PostgresDueIntents.cs)).
[NativeDueIntents](NativeDueIntents.cs) wraps them for the tests.

- [Personnel](Personnel.cs) stages probation reminders, cancels or replaces them when its business
  state changes, and accepts a delivered reminder only for the current generation. It composes
  command receipts so a repeated reschedule creates no second generation.
- [Growth](Growth.cs) is a second module in its own schema. It stages caller-computed preparation
  dates and accepts a due occurrence by recording a preparation indication.

Each module owns its context, business tables, due-intent table and outbox in a separate schema,
and Personnel its receipt table. The contexts map the due-intent tables; each outbox table is
created from the storage package's DDL and read through a read-only row view. Their relevance and
notification rules are fixture policy.

The [due-intent suite](../../MessagingDueIntentsPostgres.IntegrationTests/MessagingDueIntentsPostgres.IntegrationTests.csproj)
owns the tests: [provider and composition](../../MessagingDueIntentsPostgres.IntegrationTests/DueTimeIntentTests.cs),
[races](../../MessagingDueIntentsPostgres.IntegrationTests/DueTimeIntentTests.Races.cs)
and the [library contract](../../MessagingDueIntentsPostgres.IntegrationTests/DueIntentContractTests.cs).
The [due-intent contract](../../../docs/due-intents.md) states the setup, transaction, clock,
failure, lifetime and deployment obligations.
