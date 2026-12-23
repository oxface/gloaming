# 0025: Bounded recurring intents

Date: 2026-10-24. Status: Implemented.

## Context

Recurring technical work repeats more than next-date calculation: stable occurrence identities,
atomic progress and finite handoff, bounded backlog recovery and cancellation must survive
concurrent planners and process failure. Calendars, time zones and missed-occurrence policies are
explicit, because no default is right for every schedule. Finite due intents
([0024](0024-finite-due-intent-handoff.md)) remain independently usable. Business calendars and
relevance stay with the consuming application.

## Decision

Recurrence is an optional operation over the module's `IDueIntents<TStore>`. Its rules and the
calendar contract are in `Gloaming.Messaging`, its storage is in the database packages, and only
`Gloaming.Messaging.Recurrence` references Cronos. It runs on PostgreSQL and SQLite, with and without
EF; SQL Server follows after 0.4.0 ([0050](0050-messaging-storage-seam.md#scope)). It retains
immutable generations and versioned progress, and locks one complete generation in the caller's
transaction, which PostgreSQL requires to be ReadCommitted. Consumers explicitly register, plan and
stop, then commit; no scheduler runtime or implicit clock is introduced.

**The generation row and its occurrences are written at once, with SQL on the caller's
transaction.** They therefore commit or roll back together, also at a savepoint, and need no save
guard. Leaving the row in the EF change tracker for the caller's save was rejected: a commit without
that save kept the occurrences and lost their progress.

Use forward-only bounded calendar evaluation. Coalesce freezes a window and retains scan and
candidate progress until the latest eligible occurrence is established; it emits no partial
candidate. Skip and bounded earliest CatchUp are explicit alternatives. One future occurrence is
armed. An observation earlier than the retained one plans at the retained one, so planners with
skewed clocks never move it back. The complete generation and nominal UTC instant derive stable
versioned identities; native retained keys enforce uniqueness.

Retain the definition, the caller-attested rule-data identity, a hash of the zone's rules (ID, base
offset and adjustment rules, without the localized display names) and, for cron definitions, the
Cronos version. No definition retains the .NET runtime version: interval definitions are UTC tick
arithmetic, and for cron the zone hash covers the rules of the zone the runtime loaded, so a
servicing patch refuses a cron generation only when it changes those rules. An exact mismatch
refuses planning before progress changes. The zone-rules hash is a conservative mismatch check, not
a portable complete semantic fingerprint or frozen restorable calendar. Consumers pin and verify
their actual host data source. Planned UTC occurrences are immutable.

Stop disables planning and suppresses pending finite work in bounded resumable transactions.
Released work cannot be recalled. Consumers choose current-generation relevance in their own
business row and apply their own replacement, admission and receiver rules. Independent generation
registration does not implicitly supersede an existing generation.

A generation is outside the inbox and outbox recovery for unreadable rows: each
operation acts on one generation the caller selects, and no intake, publication or release loop
passes over generations, so an unreadable row stalls only its own generation. Planning that cannot
rebuild retained progress throws `InvalidDataException`, with any decoder or instant error as its
inner exception, before progress or occurrences change. Stop reads neither the definition nor the
progress, so it still stops such a generation and suppresses its pending occurrences. Repairing or
removing the row is consumer SQL.

## Consequences

Atomic planning complexity has one module and tests through its public interface; native EF,
context and transaction ownership and module migrations remain visible. Rule-data and Cronos
changes may require explicit replacement of cron generations even when the operator believes
behavior equivalent. Retain definitions and progress for the module lifetime; removal ends duplicate
and progress protection. Before 1.0 a release may change the stored format without reading earlier
rows ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)). No FIFO, business holiday engine,
human workflow policy or external exactly-once guarantee is selected. The
[owning contract](../../src/Gloaming.Messaging/Gloaming.Messaging.Recurrence/README.md)
defines complete setup, operational and compatibility obligations.
