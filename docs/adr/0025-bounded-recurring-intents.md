# 0025: Bounded recurring intents

Date: 2026-10-24. Status: Implemented.

## Context

Recurring technical work needs more than the next date. Stable identities of occurrences, progress that
commits with the handoff, a bounded recovery of a backlog and stopping must survive concurrent planners
and the failure of a process. No default for the calendar, the time zone or missed occurrences is right for
every schedule. Due intents ([0024](0024-finite-due-intent-handoff.md)) remain usable without recurrence.

## Decision

Recurrence is an optional operation over the module's `IDueIntents<TStore>`. Its rules and the calendar
contract are in `Gloaming.Messaging`, its storage is in the PostgreSQL, SQL Server and SQLite packages
([0050](0050-messaging-storage-seam.md)), and only `Gloaming.Messaging.Cronos` references Cronos. The consumer
registers and stops a generation on its own transaction. The stores start no host or worker: a consumer plans in
a loop of its own, on its transaction and with the instant that it passes, or registers the optional
[hosted worker](../../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#plan-recurring-intents) of
`Gloaming.Messaging.Hosting`. That worker only plans, at the host's clock, and only the generations that the
consumer lists; the release of what it stages stays separate. The database clock records when a generation stops,
and no plan depends on it.

**The progress and its occurrences are written at once, with SQL on the caller's transaction.** They
therefore commit or roll back together, also at a savepoint. Leaving the progress in the EF change tracker
for the caller's save was rejected: a commit without that save kept the occurrences and lost their progress.

**Planning only moves forward, in bounded steps.** One future occurrence is staged ahead. What happens to
missed occurrences is an explicit choice between skipping them, staging only the latest and catching up with
a bounded number. A search for the latest can take several calls, and stages nothing before it is certain.
An observation earlier than the stored one plans at the stored one, so planners with different clocks never
move the progress back. IDs derive from the generation and the due instant, so planning an occurrence again
gives the same ones.

**A generation keeps its definition, and planning refuses any other.** For cron this includes a hash of the
time zone's rules, the consumer's name for its rule data and the Cronos version, because each of them can
move an occurrence. The .NET version is not part of it: the hash covers the rules that the runtime loaded,
so a servicing update refuses a generation only when it changes them. The hash detects a difference and
nothing more; it can't restore old rules.

**Stopping is final and can take several transactions.** It suppresses pending occurrences and can't recall
released ones. A changed schedule is a new generation, and the consumer's own row says which one is current.

**An unreadable generation stops only itself**, because every operation acts on one generation that the
caller selects. Planning fails before anything changes. Stopping reads neither the definition nor the
progress, so it still works. Repairing the row is the consumer's SQL.

## Consequences

- An update of the time-zone rules or of Cronos can require a new generation, even when its instants would
  be the same.
- Generations are kept for the module's lifetime. Removing one ends the protection against duplicates.
- PostgreSQL and SQL Server require `ReadCommitted` for planning and stopping.
- Consumers own business calendars, relevance and the pinning of their time-zone data. No order,
  holiday engine or exactly-once external effect is promised.
- A consumer that plans in a loop of its own also owns the polling and the commit; the hosted worker polls, and
  commits through the transaction source that the consumer registers.
- A release before 1.0 may change the stored form ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

The [recurrence guide](../../src/Gloaming.Messaging/docs/recurrence.md) has the setup, policies and limits.
