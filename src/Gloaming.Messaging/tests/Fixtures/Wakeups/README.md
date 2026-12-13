# Native queue wakeup composition

This application-owned fixture adds no reusable Gloaming mechanism. `NativeWakeups` owns a dedicated
native receive session, separate bounded inbox/outbox hints and reconnect registration. `QueueConsumer`
supplies actual typed library callers in fresh scopes, a durable input handler, outgoing publisher
and a supervisor preserving terminal accounting faults while cancelling/awaiting the remaining tasks.
Fallback polling proceeds independently when the listener is disconnected or deliberately absent.

The [owning provider tests](../../MessagingOutboxPostgres.IntegrationTests/WakeupTests.cs) cover backlog and trigger rollout,
notification-before-wait, coalesced/untrusted hints, eligibility without writes, reconnect, exclusive
wait cancellation, pooled reset, multiplexing refusal, restricted grants and fatal worker supervision.
The tests also run an unchanged native writer statement with no Gloaming references; its
identical SQL works before/after trigger installation and removal.

The [public native recipe](../../../../../modular-monolith-patterns/postgres-wakeups.md) owns setup and
limits. Production application adoption and additional transports require separate proofs.
