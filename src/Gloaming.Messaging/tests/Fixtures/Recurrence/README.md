# Recurrence native fixture

Test-owned executable host for PostgreSQL recurrence process recovery.
`MessagingOutboxPostgres.IntegrationTests/RecurrenceTests` launches only its own child and kills it after
staging, native save or commit. Fresh planning observes the durable result. Changed zone rules
are proven in process: the provider tests change a zone's offset under the same ID and rules
version, and planning refuses without changing progress or retained occurrences.

The provider suite also executes elapsed UTC maintenance and explicitly zoned recurring indication
payload adapters through spring gaps and both interval autumn offsets. Their payloads, recipients,
anchors and schedule relevance are consumer choices. Native concurrency, cancellation, rollback,
savepoint, omitted-participant, lost-acknowledgement and bounded stop tests use the public module.

This is an initial provided protocol proof, not a claim of two released recurrence library versions
or a production application. The independent package adopter owns versioned migrations and restricted
runtime grants. Run:

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingOutboxPostgres.IntegrationTests/MessagingOutboxPostgres.IntegrationTests.csproj
```
