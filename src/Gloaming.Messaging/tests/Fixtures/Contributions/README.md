# Contribution native consumer

A test-owned import consumer adopts the public technical contribution protocol in its own schema.
It requires all three chunk results and computes its own final row count. Completion and timeout
notices do not themselves update business state. Current-generation checks, source-row locks,
readers and duplicate outcome handling belong to the consumer, not the library.

The executable host lets the provider suite kill only its own process after staging, SQL save or
commit; fresh retries recover retained contribution and notice identity and terminal state
([process tests](../../MessagingContributionsPostgres.IntegrationTests/ContributionConsumerTests.cs)).
[Contract tests](../../MessagingContributionsPostgres.IntegrationTests/ContributionTests.cs) cover
consumer-selected counts, duplicate and changed content, timeout and last-arrival lock winners,
participant guards, rollback, response loss and JSONB boundaries.

Run `MessagingContributionsPostgres.IntegrationTests` from the root. The
[public contract](../../../docs/contributions.md) defines the mapping, transaction, authority and
retention obligations.
