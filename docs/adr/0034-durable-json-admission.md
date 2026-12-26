# 0034: Durable JSON and text admission

Date: 2026-11-28. Status: Implemented.

## Context

Message envelopes, contribution values, event payloads and audit details are written once and read
many times. A value that is accepted but cannot be stored or read back fails long after its producer
was acknowledged, often on every later attempt:

- A payload nested deeper than the retained readers parse could be stored and never read.
- PostgreSQL's `jsonb` refuses some numbers, `\u0000` and unpaired surrogates, and `text` refuses the
  same characters. The insert then failed like an outage, and a receiver retried it forever.
- `jsonb` keeps only the last of repeated property names, so earlier values were silently lost.
- `jsonb` renders every number without its exponent, so `1e131000`, 8 bytes, reads back as 131,001
  characters.
- An event larger than a projection's page limit stopped the projection at the same entry on every
  turn.
- A size measured on PostgreSQL's rendering bounded neither what SQL Server and SQLite store nor what
  a store was given.

## Decision

**One rule, one package.** [`Gloaming.Json`](../../src/Gloaming.Json/README.md#admission-rule) holds
the rule as public API: `JsonAdmission.Admit` for JSON and `TextAdmission.Admit` for identity and
label text. Every caller applies the same rule on every database, so a value never depends on where
it is stored first. Admission rejects; it never rewrites, trims or canonicalizes, because changing
an identity or a payload changes its meaning.

**Correctness limits are constants.** They are what the strictest supported database stores and
every retained reader parses, so no setting could relax them:

| Limit | Reason |
| --- | --- |
| 64 nested containers | The default depth of `System.Text.Json` readers. Readers of a wrapper derive theirs from `JsonAdmission.MaxDepth`. |
| 131,072 integer digits, 16,383 fraction digits, an exponent of ±1,073,741,822 | PostgreSQL `numeric`, which holds every `jsonb` number. Versions before 16 refuse the next exponent. |
| No repeated property name, after decoding escapes | `jsonb` keeps only the last. |
| No NUL or unpaired surrogate; valid UTF-8 | PostgreSQL `text`, and Npgsql's strict UTF-8. |
| 256 UTF-16 code units of identity text | At most 768 bytes of UTF-8, so up to three such columns fit a PostgreSQL B-tree entry (2,704 bytes). |

**One limit is policy.** A number may grow by at most 320 characters when it is written without its
exponent. Databases store longer numbers; the limit bounds how much more a read renders than the
store measured. 320 is the smallest value that admits every finite `double` as `System.Text.Json`
writes it. It is a constant too, because envelopes are admitted at construction, where no store
setting exists.

**Size belongs to the store.** What a deployment can store and transport is a property of the store,
so each store has its own [budget](../../src/Gloaming.Json/README.md#size-budget), 1 MiB unless set,
in the smallest shape the store already has. It counts the UTF-8 bytes of the JSON text as given, the
one measure that is the same on every database, and refuses before any SQL runs or anything is
tracked. Readers do not measure, so a lower budget leaves stored rows readable.

**Where it applies.** Envelopes, contribution values and audit entries admit at construction, event
appends while the batch is encoded. A conversation transcript gets only the size check and refuses
invalid UTF-8, when an entry is appended. Rows that a consumer stages directly or writes with SQL
are not admitted, because a guard there would protect only against the consumer's own code. Inbox,
outbox and contribution reads admit again as a consistency check on rows from other writers; the
check does not bound the read. Unusable trace context is dropped instead of rejecting the message,
as [0012](0012-durable-diagnostic-context-and-native-telemetry.md) decided;
[the observability guide](../../src/Gloaming.Messaging/docs/observability.md#capture-and-schema)
gives the form that is kept.

**Payloads are handed on without rendered whitespace.** `jsonb` renders a space after every `,` and
`:`, so the PostgreSQL Messaging readers remove it before the publisher, the handler or the outbox
receives the payload, and the next store measures about what was admitted. SQL Server and SQLite
store the text without that whitespace. The PostgreSQL and SQL Server packages both use
`JsonText.Compact` of `Gloaming.Json`; [0049](0049-package-boundaries-without-friend-access.md)
rules out copies. Due-intent release copies columns inside the database and measures nothing.

## Rejected alternatives

- **A rule per database.** The same message would be admitted or refused depending on its first store.
- **Options for the correctness limits, or for repeated names.** A looser value could not be stored or
  read back as it was admitted.
- **A size limit in `Admit`.** It would fix one deployment's budget for every store.
- **Measuring PostgreSQL's rendering.** It differs by database and does not bound the input.
- **An expansion limit of 32 characters**, the first choice. It kept a read within about 7.6 times the
  text, but refused `double.MaxValue` as a "no limit" value and the small probabilities that model
  and telemetry output contains.
- **An expansion limit as a parameter of `Admit`.** Construction has no store to take it from.

## Consequences

- Values beyond the limits fail at construction, staging or append, before the producer is
  acknowledged. Transport adapters classify that `JsonException` or `ArgumentException` as an invalid
  envelope instead of retrying it.
- Selecting Messaging, event storage, audit or conversation transcripts also restores
  `Gloaming.Json`, which references only the runtime. An architecture test checks that its compiled
  code references only the runtime.
- On PostgreSQL a value can read back about 55 times its size, as an array of `1e324` does, so 1 MiB
  reads back as at most about 55 MiB. A budget above about 18 MiB can admit a row whose rendering
  passes PostgreSQL's 1 GB text limit, which fails every read of it.
- An inbox fed by a PostgreSQL outbox with the same budget can refuse a payload whose numbers use
  exponents, after the producer committed
  ([payload size across a hop](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#payload-size-across-a-hop)).
  A contribution set's notice can fail the same way at the outbox, on every attempt until its budget
  is raised. A released due intent keeps the budget it was staged under.
- The committed feed keeps its own limits, because it also captures rows that other sessions write: 65
  containers, and the page byte limit each reader chooses, which must exceed the events table's budget
  ([PostgreSQL feed](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#reads-and-turns)).
- Admission reads and copies a value before a store checks its size, so consumers still bound transport
  bodies. Workflow input, state and ledgers have no size budget.
- A PostgreSQL database that is not UTF-8 can refuse characters the rule admits.
