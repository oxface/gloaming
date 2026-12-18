# Gloaming.Json

Admission of JSON values and of identity and label text ([text admission](#text-admission)) for
durable storage. The rules are defined by what PostgreSQL JSONB and text can store, and every
caller applies them on every database. The package references
only the .NET runtime libraries. [Message envelopes](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission),
[contribution values](../Gloaming.Messaging/docs/contributions.md)
and [event store appends](../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
apply the JSON rule to every payload, and [audit entries](../Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md#details-admission)
to their details; consumers can apply the same rule to their own writers. The store that writes
a value bounds its size ([size budget](#size-budget)), and a store that hands a JSONB value on
removes the whitespace PostgreSQL renders ([JSONB rendering](#jsonb-rendering)).

```csharp
using System.Text.Json;
using Gloaming.Json;

JsonElement payload;
using (var document = JsonDocument.Parse(json))
{
    JsonAdmission.AdmitSize(
        document.RootElement, "receipt payload", JsonAdmission.DefaultMaximumBytes);
    payload = JsonAdmission.Admit(document.RootElement, "receipt payload");
}
// The payload remains usable after document disposal.
```

## Admission rule

`JsonAdmission.Admit(value, subject)` accepts at most 64 nested JSON containers, only numbers
and strings that PostgreSQL JSONB can store, and no object that repeats a property name. It
rejects any violation with `JsonException`, even when the producer's parser or serializer
options allowed more. These limits are fixed constants, not options, and every caller applies
the same rule. Admission does not bound the value's size. The returned copy keeps the original
JSON text; admission does not rewrite it. JSON `null` is admitted; callers that require a value
check for it themselves. An undefined `JsonElement` or a blank subject throws
`ArgumentException`. The subject names the value in the rejection message, such as
`The receipt payload contains invalid UTF-8.` Rejection messages never include the value.

JSONB stores each number as PostgreSQL `numeric`, which holds at most 131,072 digits before
the decimal point and 16,383 after it. Admission applies both limits to the number's
positional form: a `1` followed by 131,071 zeros is admitted, while `1e131072`, `1e-16384` and
`0e-16384` are rejected. PostgreSQL's numeric input also refuses a large exponent whatever the
digits: version 16 and later refuse one beyond ±1,073,741,823, and earlier versions refuse
that value too. Admission accepts exponents up to ±1,073,741,822, so `0e1073741822` is admitted
and `0e1073741823` is rejected.

JSONB also renders each number in that positional form on every read, so a few bytes of
exponent become many digits: `1e131000`, 8 bytes, renders as 131,001 characters. A store
measures the text as written ([size budget](#size-budget)), so admission also bounds the
expansion: a number's positional form may be at most 32 characters longer than its JSON text.
`1e35` (36 characters) and `1e-35` (37) are admitted; `1e36`, `1e-36` and `1e131000` are
rejected with `The receipt payload contains a number whose positional form, as PostgreSQL
renders it, is more than 32 characters longer than its JSON text.` The constant is fixed.
`System.Text.Json` writes integers, `decimal` values and every `double` of magnitude from 1e-4
up to, not including, 1e17 positionally, so they never expand. The bound also admits every
`double` and `float` of magnitude from 1e-35 up to, not including, 1e37, written with an
exponent. Beyond that range it rejects those whose exponent form is short enough to expand
more, such as `1e37`, `double.MaxValue` (286 characters longer) and `double.Epsilon` (320
longer); a consumer that needs them writes them as strings. A bound of 320 would admit every
`double`, but would let an array of short exponents (`[1e324,…]`) render about 55 times its
size; at 32, a value of more than a few bytes renders at most about 7.6 times its size
(`[1e35,…]`), and a lone `1e35` 9 times.

JSONB strings are PostgreSQL text, which cannot hold NUL, and
JSONB accepts an escaped surrogate only as a high-low pair. Admission therefore rejects `\u0000`
and unpaired surrogate escapes such as `\ud800` in strings and property names. Raw control
characters are already invalid JSON. `System.Text.Json` parses invalid UTF-8 inside a string or
property name without complaint, so admission rejects any value that contains it.

Checks that only JSONB needs, such as repeated names, apply on every database too. Admission
assumes a UTF-8 database encoding; another encoding can reject escaped characters it cannot
represent. Admission checks no other column. Values written through native SQL or other sessions
are not admitted unless their writer calls it. See
[ADR 0034](../../docs/adr/0034-durable-json-admission.md) for the decision.

## Size budget

`JsonAdmission.AdmitSize(value, subject, maximumBytes)` refuses, with `JsonException`, a value
whose JSON text is longer than `maximumBytes` bytes of UTF-8, such as
`The receipt payload exceeds 1048576 bytes of JSON text.` It counts the text as given:
whitespace, escapes and exponents count as written, so `"\u003c"` is 8 bytes, not the 3 of
`"<"`. Every database receives the same value, so a value one store accepts, another store with
the same budget accepts too. The check reads only the length and copies nothing. A budget that is
not positive throws `ArgumentOutOfRangeException`.

The budget belongs to the store, not to the value, so admission and the size check are separate
calls. Each Gloaming store that writes admitted JSON checks the size before it writes, with its
own budget, `JsonAdmission.DefaultMaximumBytes` (1 MiB, 1,048,576 bytes) unless configured:

| Store | Budget |
| --- | --- |
| Outbox and inbox stores on PostgreSQL, SQL Server and SQLite | the `maximumPayloadBytes` argument of the store's constructor and registration |
| `EventStore` appends and the event-stream save guard | `EventSourcingStorageOptions.MaximumPayloadBytes` of the events table |
| `EfAudit` staging | the `maximumDetailsBytes` constructor argument |
| PostgreSQL due intents and contribution sets | the default |

Readers of stored rows don't measure size, so lowering a budget doesn't make retained rows
unreadable.

PostgreSQL reads return the text JSONB renders, not the text that was measured. That rendering
adds a space after each separator and writes every number in positional form, at most 32
characters longer than written ([admission rule](#admission-rule)), so a value within the
budget renders at most about 7.6 times as long, as a large array of `1e35` does. A store budget
above about 134 MiB can
therefore admit a value whose rendering passes PostgreSQL's 1 GB text limit, which fails every
read of the row. The Gloaming PostgreSQL stores that hand a retained value on (outbox dispatch,
inbox processing, due-intent release and contribution completion) remove the whitespace the
rendering adds first ([JSONB rendering](#jsonb-rendering)), so the next store measures about what
was admitted. Due-intent release and contribution completion enqueue into the outbox, which
measures that text against its own budget. A release whose payload the outbox refuses leaves that
occurrence Pending and releases the rest of its scope; a completing addition or timeout whose
notice it refuses fails ([due intents](../Gloaming.Messaging/docs/due-intents.md)).

## JSONB rendering

`JsonbRendering.Compact(rendered)` returns JSON text without the whitespace outside its strings,
such as the spaces PostgreSQL renders after every `,` and `:` of a JSONB value. Strings, escapes
included, and numbers are copied unchanged, and the text is not validated; the caller parses the
result. JSONB renders a string no longer than it was written, so a compacted value is no longer
than its admitted text except for numbers written with an exponent, each at most 32 characters
longer. A consumer that reads a JSONB column as text and passes the value
to another store or transport can apply it the same way:

```csharp
JsonElement payload = JsonElement.Parse(JsonbRendering.Compact(reader.GetString(0)));
```

## Text admission

`TextAdmission.Admit(value, paramName)` accepts text of at most 256 UTF-16 code units
(`TextAdmission.MaximumLength`, counted as `string.Length`, so a surrogate pair counts as two)
that PostgreSQL text can store: no NUL character and no surrogate outside a high-low pair.
PostgreSQL text cannot hold NUL, and Npgsql sends text as strict UTF-8, which has no encoding for
an unpaired surrogate. It rejects any violation with `ArgumentException` naming `paramName`; the
message never includes the value. Admitted text therefore has at most 768 bytes of UTF-8, which
fits a PostgreSQL primary key or B-tree index entry made of up to three such columns. SQL Server
Messaging keys hold fewer code units
([ADR 0034](../../docs/adr/0034-durable-json-admission.md#consequences)). The limit is fixed,
not an option, and the rule never trims or rewrites text. `null` is admitted and blank text is
not checked: callers that require a nonblank value check for it themselves.

```csharp
TextAdmission.Admit(producerKey, nameof(producerKey));
```

[Message envelopes](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission) apply it
to producer keys, route keys, message names, tenant keys and correlation and causation IDs, and
[audit entries](../Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) to their
source, action, subject, outcome, reason and tenant text. A value from a peer, such as a broker
header, is rejected as invalid input before any SQL runs, so no later read or span carries an
unbounded value. In the PostgreSQL tables Gloaming supplies, an admitted value also never fails
the insert as a storage error; on SQL Server a longer Messaging key can
([SQL Server keys](../Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql)).
Like the JSON rule, it assumes a UTF-8 database encoding and checks no other column. See
[ADR 0034](../../docs/adr/0034-durable-json-admission.md).

## Repeated property names

JSONB keeps only the last of an object's repeated property names, so a value with them would
not be stored as admitted. Admission therefore rejects, with `JsonException`, any object that
repeats a property name at any nesting level. Names are compared ordinally after decoding
escapes, so `{"a":1,"\u0061":2}` is rejected, while `{"a":1,"A":2}` and the same name in
separate objects are admitted. The message names the subject but not the property. There is no
option to allow repeated names: message envelopes, contribution values, event payloads and
audit details all reject them. See [ADR 0034](../../docs/adr/0034-durable-json-admission.md).

## Wrapper depth

`JsonAdmission.MaximumDepth` is the admitted depth, 64. A reader of a stored document that
wraps an admitted value in its own containers allows this depth plus those containers, so the
two limits cannot drift apart:

```csharp
// A retained envelope adds two objects around the admitted payload.
var options = new JsonSerializerOptions { MaxDepth = JsonAdmission.MaximumDepth + 2 };
```

## Tests

The [admission suite](tests/Json.Tests/Json.Tests.csproj) checks depth, ownership, argument
errors, repeated property names, the size budget at its boundary, each numeric and string limit
edge, the number expansion bound, including doubles as `System.Text.Json` writes them, JSONB
rendering compaction, including whitespace between escaped quotes, and each text admission
edge. It needs no infrastructure:

```sh
dotnet test --project src/Gloaming.Json/tests/Json.Tests/Json.Tests.csproj
```

The inbox provider suite's
[storability proofs](../Gloaming.Messaging/tests/MessagingInboxPostgres.IntegrationTests/StorabilityTests.cs)
check that the server stores the admitted limits and refuses representative rejected values. The
[Messaging storage behaviour](../Gloaming.Messaging/tests/StorageBehaviour/StorageBehaviour.Payloads.cs)
proves on PostgreSQL, SQL Server and SQLite that the outbox and inbox write a payload of exactly
their budget, default or configured, and refuse one byte more before writing; the audit suites
prove the same for audit details. The same storage behaviour shows that envelope construction
refuses a number beyond the expansion bound and that the outbox and inbox keep a number at the
bound through dispatch and processing on all three databases. It also shows on all three that a
separator-heavy payload of exactly the default budget is published at that length, received by an
inbox with the same budget and handed to its handler as text an outbox with the same budget
accepts again, and that each store's registration passes a configured budget and refuses one
that is not positive. The EventSourcing suites prove a configured events table budget on all
three databases, through appends and through the save guard, and refuse one byte over the
default; the PostgreSQL suite
also appends one of exactly the default. The PostgreSQL due-intent and contribution suites stage
a payload of exactly the default and refuse one byte more, release and complete a payload one
byte under the default through an outbox with the default budget, and leave an occurrence whose
payload the outbox refuses Pending while the rest of its scope is released.
The Messaging and EventSourcing provider suites prove that inbox intake, outbox staging and event
appends reject inadmissible payloads before writing them, and the Messaging suites that intake
and staging reject inadmissible envelope text and round-trip text at the length bound. The audit
suite proves that audit entries reject inadmissible details and text before staging, and that
text at the length bound fits the subject-timeline index.
