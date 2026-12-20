# 0034: Durable JSON and text admission

Date: 2026-11-28. Status: Implemented.

## Context

Message envelopes, contribution values, event payloads and audit details are written once and
read many times. A value accepted at the write that cannot be stored or read back fails long
after the producer was acknowledged, often on every later attempt:

- **Depth beyond the retained readers.** A producer whose serializer allowed more than 64 nested
  containers could stage a value that retained readers or the provider's JSON codec could not
  reconstruct; audit details failed inside Npgsql's codec as a `DbUpdateException` at save.
- **Compact numbers that render huge.** JSONB stores a JSON number as `numeric` and renders it
  in full positional form, so `[1e131000, ...]` is small at intake, yet every read renders about
  131,000 digits per number and can exhaust worker memory or PostgreSQL's 1 GB text limit.
  Admission bounds each number's digits and how much longer than its text it renders.
- **Unstorable values.** A number outside the `numeric` range, a `\u0000` or unpaired surrogate
  escape, or invalid UTF-8 failed at the insert as a storage error, which a receiver cannot tell
  from an outage: the Delivery sample stopped intake and the redelivered message stopped it again.
- **Repeated property names.** JSONB keeps only the last one, so earlier values were silently
  lost, and admissibility depended on which operation or store received the value.
- **Unbounded or unstorable envelope text.** NUL or an unpaired surrogate fails the insert, a
  long peer header made every read and span carry it, and a producer key beyond the B-tree entry
  limit failed the inbox primary-key insert.
- **Unusable trace context** reached the same insert, although
  [0012](0012-durable-diagnostic-context-and-native-telemetry.md) says malformed diagnostic
  parents cannot reject business work.
- **Events and audit details without bounds.** An event deeper than the feed's parser, or larger
  than a projection's byte limit, failed `ProjectNextAsync` at the same append-only entry on every
  turn and generation; an audit row could retain a value of any size.
- **A size measure that differs by database.** PostgreSQL stores JSONB and renders it on read,
  while the SQL Server and SQLite mappings store the JSON text. A budget measured on PostgreSQL's
  rendering bounded neither what those databases stored nor the input a store received.

## Decision

### One rule in one package

The rule is public API in [`Gloaming.Json`](../../src/Gloaming.Json/README.md), a package that
references only the .NET runtime libraries. Every caller applies the same rule; its limits are
fixed constants, not options, and admission never rewrites, trims or canonicalizes a value.

`JsonAdmission.Admit(JsonElement value, string subject)` returns an independently owned copy with
the original JSON text and rejects with `JsonException`, even when the producer's parser or
serializer allowed more ([admission rule](../../src/Gloaming.Json/README.md#admission-rule)):

- more than 64 nested containers (`JsonAdmission.MaximumDepth`);
- a number with more than 131,072 integer or 16,383 fraction digits in positional form, the
  limits of `numeric`, or with an exponent beyond ±1,073,741,822, which `numeric` input refuses
  whatever the digits (PostgreSQL 16 and later beyond ±1,073,741,823, earlier versions from that
  value);
- a number whose positional form, the way JSONB stores and renders it, is more than 32
  characters longer than its JSON text, such as `1e36` or `1e131000`
  ([number expansion](#number-expansion));
- an escaped NUL or an escaped surrogate outside a high-low pair, in a string or property name;
- invalid UTF-8 anywhere in the value, which `System.Text.Json` does not validate inside strings;
- an object that repeats a property name at any nesting level, compared ordinally after decoding
  escapes, as JSONB compares keys. Names that differ in case, or repeat across separate objects,
  are admitted. There is no option to allow repeated names.

It admits JSON `null`; each caller keeps its own required-value check and wording. Rejection
messages name the subject and never include the value or the repeated name.

`TextAdmission.Admit(string? value, string paramName)` admits identity and label text of at most
256 UTF-16 code units (`TextAdmission.MaximumLength`) with no NUL and no surrogate outside a
high-low pair, and otherwise throws `ArgumentException` naming the parameter
([text admission](../../src/Gloaming.Json/README.md#text-admission)). PostgreSQL text cannot hold
NUL, and Npgsql sends strict UTF-8, which has no encoding for an unpaired surrogate. Admitted text
has at most 768 bytes of UTF-8, so a primary key or B-tree entry of up to three such columns
fits. It admits `null` and leaves blank checks to the caller. Identities are rejected, not
truncated.

The rule is described in terms of PostgreSQL JSONB and text; admission applies the same rules on
every database, including those, such as repeated names, that only JSONB needs
([database support](../compatibility.md#database-support)). It assumes a UTF-8 database encoding.
Packages share it as public API, never through linked `Compile` items or copies
([0049](0049-package-boundaries-without-friend-access.md)); `Gloaming.Json` is the lowest package
that Messaging, event storage and audit all reference.

### Size belongs to the store

Admission does not bound size. `JsonAdmission.AdmitSize(JsonElement value, string subject, int
maximumBytes)` refuses, with `JsonException`, a value whose JSON text is longer than
`maximumBytes` bytes of UTF-8, counted as given: whitespace, escapes and exponents count as
written ([size budget](../../src/Gloaming.Json/README.md#size-budget)). Each store that writes
admitted JSON calls it before any SQL with its own budget, `JsonAdmission.DefaultMaximumBytes`
(1 MiB, 1,048,576 bytes) unless the consumer configures another.

The measure must be the same on every database. A count of the text PostgreSQL renders from
JSONB does not bound what SQL Server and SQLite store, the JSON text, which can be far longer in
whitespace or escapes. The given text is what those mappings store, what PostgreSQL parses and
what a transport delivered, and its UTF-8 length costs a length read. The budget is a
setting of the store, not of the
rule, because what a deployment can store and transport is a property of the store; the rule's
other limits stay fixed because they are what JSONB and the retained readers accept. Each setting
is the smallest shape its store already has: an `int` argument of the store's constructor and
registration, an `init` member of the options that configure the events table.

| Store | Budget |
| --- | --- |
| Outbox and inbox stores on PostgreSQL, SQL Server and SQLite | `maximumPayloadBytes`, on the constructor and registration |
| `EventStore.AppendAsync` | `EventSourcingStorageOptions.MaximumPayloadBytes` of the events table |
| `EfAudit` staging | `maximumDetailsBytes`, on the constructor |
| PostgreSQL due-intent staging, contribution additions and registration | the default |

Envelope and value construction don't bound size. The outbox, inbox, event store and `EfAudit`
refuse before they touch the transaction or track anything, so the caller's transaction stays
usable; due-intent and contribution refusals fail that operation context, as their other
refusals do. Readers of retained rows don't measure size, so a lower budget never makes stored
rows unreadable.

### Number expansion

A store measures the text as written, but JSONB renders every number in positional form:
`1e131000`, 8 bytes, renders as 131,001 characters on every read, so a value within any budget
could render thousands of times larger. Admission
therefore bounds each number's expansion with a fixed constant beside its other rules, not a
setting: its positional form may be at most 32 characters longer than its JSON text. The
rejection names the subject, never the number.

The constant follows what serializers write. `System.Text.Json` writes integers, `decimal`
values and every `double` of magnitude from 1e-4 up to, not including, 1e17 positionally, so
they never expand; others it writes with an exponent. At 32, every `double` and `float` of
magnitude from 1e-35 up to, not including, 1e37 is admitted, and a value of more than a few
bytes renders at most about 7.6 times its text (a large array of `1e35`; a lone `1e35` renders
9 times). Admitting every `double`, down to `double.Epsilon` (320 characters longer), would
allow about 55 times. Values beyond the bound can be written as strings.

### Handing on retained payloads

PostgreSQL renders a stored JSONB value with a space after every `,` and `:`, so a payload read
back is longer than the text its store measured. Every Gloaming PostgreSQL Messaging reader that
hands a retained payload on removes that whitespace outside strings first, with the public
`JsonbRendering.Compact` in `Gloaming.Json`: outbox dispatch, before the publisher receives the
envelope; inbox processing, before the handler does; and due-intent release and contribution
completion, before they enqueue into the outbox, which measures what they enqueue against its own
budget. JSONB renders a string no longer than it was written (it decodes escapes such as
`\u00e9` and escapes only `"`, `\` and control characters, which JSON requires escaped anyway), and
compaction copies strings unchanged, so a payload without exponent numbers is handed on no
longer than it was measured; each number written with an exponent can still be up to 32
characters longer. SQL Server and SQLite store the given text without its insignificant
whitespace (SQL Server with `JsonbRendering.Compact`, SQLite with `json()`) and hand it on as
stored. The helper is public in `Gloaming.Json` because two packages use
it, the PostgreSQL Messaging stores and the PostgreSQL EF Messaging package, and 0049 rules out
copies and friend access; `Gloaming.Json` already owns the JSONB rules.

Release treats an outbox size refusal like an occurrence it cannot rebuild: it logs a warning,
leaves the occurrence Pending and releases the rest of its scope. A completing addition or
timeout whose notice the outbox refuses fails that call.

### Where it applies

| Caller | JSON rule | Text rule |
| --- | --- | --- |
| `IncomingMessage`, `OutgoingMessage` and `OutgoingMessage.FromPayload` | payload, at construction | producer or route key, message name, tenant key, correlation and causation IDs |
| `ContributionValue` | payload, at construction | — |
| `EventStore.AppendAsync` | each payload while the batch is encoded, before the stream header, any event row or inline state is tracked | — |
| `AuditEntry` | `Details`, at construction, before anything is staged | source, action, subject type, subject key, outcome, reason code, tenant key |

Inbox intake, outbox enqueue, due-intent staging and contribution registration receive envelopes
constructed, and so admitted, before any SQL runs, and each of them, like contribution additions,
adds only the size check. Transport adapters that classify `JsonException` and
`ArgumentException` from envelope construction as an invalid envelope reject the delivery without
retrying it; that classification is the adapter's.
On PostgreSQL in a UTF-8 database, an admitted envelope's inbox insert therefore fails only for
storage, transaction or receipt-conflict reasons.

An event row staged directly through EF, or a payload replaced on a tracked row after
`AppendAsync`, is not admitted: the event store registers no save guard, because one would
protect only against the consumer's own code.

In `AuditEntry`, JSON `null` details remain an `ArgumentException`. Three admitted text values
take at most 2,304 bytes of the 2,704-byte B-tree entry in the PostgreSQL subject-timeline index.
Actor and initiator keys come from `ActorId` values and are not admitted by this rule. The audit
guard compares pending details by exact text and stored details with `JsonElement.DeepEquals`,
which ignores the member order JSONB stores; admitted details hold no repeated names to model.

Both envelopes omit unusable trace context instead of rejecting the message, at construction and
when a retained envelope is rebuilt. A trace parent is kept only in the 55-character lowercase W3C
form, with a version other than `ff` and nonzero trace and span IDs; trace state only with a kept
parent and at most 512 printable ASCII or tab characters, the length W3C requires vendors to
propagate. Anything else becomes `null`
([diagnostic context](../../src/Gloaming.Messaging/docs/observability.md)).

### Wrapper readers and readback

Readers of stored documents that wrap an admitted value derive their depth from
`JsonAdmission.MaximumDepth`, so the limits cannot drift apart: the retained contribution
envelope allows two more containers and the workflow operation ledger three. Workflow input,
state and ledger are stored as JSON text, so no provider codec depth applies, and input and state
are read back to 64 levels on every database.

Inbox processing, outbox dispatch, due-intent release and contribution additions and timeouts
admit an envelope or value again when they rebuild it from a stored row. That readback admission
is a consistency check: it rejects a row another writer stored outside the rule, but only after
the row was rendered and read in full, so it does not bound that read. What each operation does
with a row that fails it belongs to its record: [outbox](0009-transactional-outbox.md),
[inbox](0010-durable-inbox.md), [due intents](0024-finite-due-intent-handoff.md),
[contributions](0027-technical-contribution-completion.md) and
[recurrence](0025-bounded-recurring-intents.md).

## Consequences

- Admission is breaking: values beyond these limits fail at construction, staging, enqueue,
  intake or append rather than at the insert, at a later read or not at all. Before 1.0 no
  retained-data compatibility or migration is supplied
  ([pre-1.0 distribution](0037-pre-1.0-distribution.md)). JSONB cannot retain repeated names or
  unstorable values, so PostgreSQL rows hold none.
- Selecting Messaging, event storage or audit also restores `Gloaming.Json`. Architecture tests
  enforce that `Gloaming.Messaging`, `Gloaming.EventSourcing.EntityFrameworkCore` and
  `Gloaming.Auditing.EntityFrameworkCore` reference it and that it references only the runtime.
- Writers outside these operations are not admitted unless they call `JsonAdmission.Admit` and
  `JsonAdmission.AdmitSize` themselves: native SQL and other sessions, event rows a consumer
  stages directly through EF, and columns admission does not check. History reads, rebuilds,
  regeneration and audit queries do not re-admit stored values.
- The committed feed keeps its own read-time limits, because it also captures rows that native
  sessions write: a 65-container parser (a 64-level payload inside the envelope object), a
  constant of `EventFeed` in `Gloaming.EventSourcing`, which does not reference `Gloaming.Json`,
  and a page byte limit of at most 16 MiB. An envelope holds the source's declared columns, so an
  admitted event's envelope adds the source's other declared columns to its payload, and a
  projection over an `EventStore` journal needs a page byte limit above the events table's budget
  on every database. Each database stores the envelope differently, so the same event's envelope
  bytes differ by database. SQLite stores the compact `json_object` text that keeps the payload's
  own text without insignificant whitespace. PostgreSQL renders `jsonb`, with a space after each
  separator and every number in positional form, which widens the gap. For payloads without
  exponent notation there, one and a half times the budget plus 2 KiB covers the supplied
  `StoredEventRecord` columns, plus any consumer columns, so a budget above about 10 MiB can admit
  events that no page holds. With exponent notation, which renders up to about 7.6 times as long,
  that threshold falls to about 2 MiB
  ([PostgreSQL feed contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#reads-and-turns)).
- On PostgreSQL the budget bounds the text written, and the expansion bound limits what every
  read renders from it: at most about 7.6 times the text. A store budget above about 134 MiB can
  therefore admit a row whose rendering passes PostgreSQL's 1 GB text limit and fails every read.
  The expansion bound also rejects numbers serializers can write, such as `double.MaxValue` and
  `double.Epsilon`; producers that need them write them as strings.
- A due intent or contribution notice is staged within the default budget and enqueued without
  the rendering's whitespace, so it reaches an outbox with the same budget unless its numbers
  are written with exponents or the outbox's budget is lower. An occurrence the outbox refuses
  stays Pending until it is suppressed or repaired or the outbox's budget is raised; a
  completing addition or timeout the outbox refuses fails on every attempt until then.
- A receiver fed by a PostgreSQL outbox, through a publisher that sends the payload text as
  dispatched, gets it without the rendering's whitespace, but each number written with an
  exponent arrives in positional form, up to 32 characters longer.
  An inbox with the same budget as the producer's outbox can therefore refuse a payload whose
  numbers use exponents, after the producer committed; give the receiving inbox a budget that
  allows for that expansion, or lower the producer's. The same holds for what a PostgreSQL inbox
  hands its handler.
- Consumers still bound raw transport bodies, request sizes, collection counts and their own
  decoder limits before parsing; the store's budget applies only to the parsed value it writes.
  Workflow input, state and ledgers have no size budget. Admission does not classify sensitive
  audit fields. The subscription key is consumer configuration; the stores admit it with the
  Messaging key rule, not the envelope.
- Route, subscription and producer keys hold the text rule's 256 UTF-16 code units on every
  database; the SQL Server inbox primary key is nonclustered so that two such keys fit it
  ([SQL Server tables](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md)).
  A non-UTF-8 PostgreSQL database can reject escaped characters it cannot represent; consumers
  using one bound their payloads themselves.

Contracts: [message payload admission](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission),
[contributions](../../src/Gloaming.Messaging/docs/contributions.md),
[event store](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission),
[audit details](../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md#details-admission) and
[workflows](../../src/Gloaming.Messaging/docs/workflows.md).
