# 0034: Durable JSON and text admission

Date: 2026-11-28. Status: Implemented.

## Context

Message envelopes, contribution values, event payloads and audit details are written once and read
many times. A value that is accepted but can't be stored or read back fails long after its producer
was acknowledged, often on every later attempt:

- A payload nested deeper than its readers parse could be stored and never read.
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

**One rule, one package.** [`Gloaming.Json`](../../src/Gloaming.Json/README.md#admission-rule) holds the rule
as public API, for JSON and for identity and label text. Every caller applies it on every database, so a
value never depends on where it is stored first. Admission rejects and never rewrites, because changing an
identity or a payload changes its meaning.

**Correctness limits are constants.** They are what the strictest supported database stores and every reader
parses, so no setting could relax them:

| Limit | Reason |
| --- | --- |
| 64 nested containers | The default depth of `System.Text.Json` readers. A reader of a wrapper adds its own containers to `JsonAdmission.MaxDepth` |
| 131,072 integer digits, 16,383 fraction digits, an exponent of ±1,073,741,822 | PostgreSQL `numeric`, which holds every `jsonb` number. Versions before 16 refuse the next exponent |
| No repeated property name, after decoding escapes | `jsonb` keeps only the last |
| No NUL or unpaired surrogate; valid UTF-8 | PostgreSQL `text`, and Npgsql's strict UTF-8 |
| 256 UTF-16 code units of identity text | At most 768 bytes of UTF-8, so up to three such columns fit a PostgreSQL B-tree entry (2,704 bytes) |

**One limit is a choice.** A number may grow by at most 320 characters when it is written without its
exponent, which bounds how much more a read renders than the store measured. 320 is the smallest value that
admits every finite `double` as `System.Text.Json` writes it. It is a constant too, because an envelope is
checked at construction, where no store setting exists.

**Size belongs to the store.** What a deployment can store and transport is a property of the store, so each
store has its own [budget](../../src/Gloaming.Json/README.md#size-budget), 1 MiB unless set. It counts the
UTF-8 bytes of the text as given, the one measure that is the same on every database, before any SQL runs.
Readers don't measure, so a lower budget leaves stored rows readable.

**A value is checked where it enters**: envelopes, contribution values and audit entries at construction,
events while an append encodes them, and the input and state of a workflow before a turn writes them. A
conversation transcript checks only the size and the encoding. Rows that a consumer writes around Gloaming are
not checked, because a guard there would protect only against the consumer's own code. Outbox dispatch, inbox
processing and contribution operations check a value again when they read it, which finds rows of other
writers. Trace context that isn't valid is dropped and doesn't refuse the message
([0012](0012-durable-diagnostic-context-and-native-telemetry.md)).

**Messaging hands payloads on without rendered whitespace.** `jsonb` renders a space after every `,` and `:`.
The PostgreSQL stores remove it, so that the next store measures about what was accepted.

## Rejected alternatives

- **A rule per database.** The same message would be admitted or refused depending on its first store.
- **Options for the correctness limits, or for repeated names.** A looser value could not be stored or
  read back as it was admitted.
- **A size limit in the rule.** It would fix one deployment's budget for every store.
- **Measuring PostgreSQL's rendering.** It differs by database and does not bound the input.
- **An expansion limit of 32 characters**, the first choice. It refused `double.MaxValue` as a "no limit"
  value and the small probabilities that model and telemetry output contains.
- **An expansion limit as a parameter.** Construction has no store to take it from.

## Consequences

- A value beyond the limits fails before the producer is acknowledged, and a transport adapter refuses it as
  an invalid envelope instead of retrying it.
- On PostgreSQL a value can
  [read back longer](../../src/Gloaming.Json/README.md#a-value-can-read-back-longer) than its budget. A
  budget that is too large admits a row that nobody can read again.
- For the same reason, a receiver with the producer's budget can refuse a payload after the producer has
  committed ([payload size across a
  hop](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#payload-size-across-a-hop)).
- The committed feed keeps limits of its own, because it also captures rows of other writers
  ([its byte limit](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#choose-the-byte-limit)).
- The rule reads and copies a value before a store checks its size, so consumers still bound the bodies that
  their transport accepts. The stored values of a workflow have no size budget.
- A PostgreSQL database that isn't UTF-8 can refuse characters that the rule admits.
