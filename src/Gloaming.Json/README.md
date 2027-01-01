# Gloaming.Json

Admission of JSON values, and of identity and label text, before they are stored: one fixed rule for
every supported database, so that a value that is accepted can be stored and read back on each of them.

## When to use it

- You write JSON or an identifier into a table yourself, beside Gloaming's stores, and want the same rule
  for it.
- You take JSON from outside and want to refuse a bad value, or one that is too large, before your work
  starts.

Message envelopes, contribution values, audit entries and event store appends
[apply the rule themselves](#who-applies-the-rules). Workflows check the JSON of the start input and each new
state. Neither has a size budget. A conversation transcript checks only its size budget and refuses invalid
UTF-8, and the agent stores and command receipts have checks of their own.

## Install

```bash
dotnet add package Gloaming.Json
```

It references only the .NET runtime libraries.

## Example

```csharp
using System.Text.Json;
using Gloaming.Json;

JsonElement payload;
using (var document = JsonDocument.Parse(json))
{
    JsonAdmission.AdmitSize(
        document.RootElement, "receipt payload", JsonAdmission.DefaultMaxBytes);
    payload = JsonAdmission.Admit(document.RootElement, "receipt payload");
}
// The payload remains usable after document disposal.
```

## Guides

- [ADR 0034](../../docs/adr/0034-durable-json-admission.md): the reasons for the rule and its limits.
- [Payload size across a hop](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-size-across-a-hop):
  budgets of an outbox and of the inbox that receives its messages.

## Admission rule

`JsonAdmission.Admit(value, subject)` returns its own copy of the value with the original JSON text.
It throws `JsonException` unless the value:

- is standard JSON in valid UTF-8;
- nests at most 64 containers (`JsonAdmission.MaxDepth`);
- repeats no property name within an object, compared ordinally after decoding escapes:
  `{"a":1,"\u0061":2}` is refused, `{"a":1,"A":2}` is admitted;
- has no `\u0000` and no unpaired surrogate escape in a string or property name;
- has only numbers of at most 131,072 integer and 16,383 fraction digits when written without an
  exponent, with an exponent of at most ±1,073,741,822;
- has no number that grows by more than 320 characters when written without its exponent.

The last limit is a choice; the others are what every supported database can store and every reader
of the stored values can parse. 320 is the smallest limit that admits every finite `double` as
`System.Text.Json` writes it; `double.Epsilon` (`5E-324`) reaches it, and `1E-16383` is refused. Write a
number beyond the limit, such as `1e400`, as a string.

All of these limits are constants, not options. A message names the subject, except for a value that
is nested too deeply or is not standard JSON, where the message is the JSON reader's own. None quotes
a property name, a string or a number. JSON `null` is admitted; an undefined value or a blank subject
is an `ArgumentException`.

## Size budget

How much text a store keeps is the store's own setting, not part of the rule.
`JsonAdmission.AdmitSize(value, subject, maxBytes)` throws `JsonException` for a value whose JSON
text is longer than `maxBytes` bytes of UTF-8, counted as given: whitespace, escapes and
exponents count as written. It reads only the length. Each store checks its budget before it writes,
1 MiB (`JsonAdmission.DefaultMaxBytes`) unless set:

| Store | Budget |
| --- | --- |
| Outbox and inbox stores, due intents and contribution sets | the `maxPayloadBytes` argument of the constructor and registration |
| `EventStore` appends | `EventSourcingStorageOptions.MaxPayloadBytes` of the events table |
| `EfAudit` staging | the `maxDetailsBytes` argument of the constructor or of `AddAudit` |
| `EfConversationTranscript` appends | the `maxPayloadBytes` argument that opens or constructs it |

Stored values are not measured when they are read, so lowering a budget leaves them readable. On
PostgreSQL a value [can read back longer](#a-value-can-read-back-longer) than its budget.

`Admit` reads the whole value and copies it once, whatever a store's budget is: a message envelope,
contribution value or audit entry admits its value when it is constructed, before a store checks the
size. The transport's body limit bounds that work, so set one. A caller that knows the budget calls
`AdmitSize` first, as above.

## A value can read back longer

A database that keeps the text of a value, as SQL Server and SQLite do in Gloaming's stores, returns its
numbers as they were written. PostgreSQL's `jsonb` doesn't keep the text. It writes on every read:

- **each number without its exponent**, up to 320 characters longer. In the worst case, an array of
  `1e324`, a value reads back about 55 times its size: 1 MiB as about 55 MiB;
- **a space after every `,` and `:`**, up to about 1.5 times the size. [`JsonText.Compact`](#compact-text)
  removes these spaces.

Two things follow for a budget:

- A receiver with the same budget as the sender can refuse a value that the sender's store accepted. Give
  the receiver a larger budget, or the sender a smaller one.
- **A budget above about 18 MiB on PostgreSQL can admit a value that nobody can read again**, because its
  text passes PostgreSQL's limit of 1 GB and every read fails.

## Compact text

`JsonText.Compact(json)` returns JSON text without the whitespace outside its strings.
Strings, escapes included, and numbers are copied unchanged. The text is not validated; the caller
parses the result. Use it on a JSON column read as text, before passing the value to another store
or transport:

```csharp
JsonElement payload = JsonElement.Parse(JsonText.Compact(reader.GetString(0)));
```

## Text admission

`TextAdmission.Admit(value, paramName)` admits a key, name or other identifier of at most 256 UTF-16
code units (`TextAdmission.MaxLength`), so at most 768 bytes of UTF-8, with no NUL character and
no unpaired surrogate. It throws `ArgumentException` naming `paramName`, never the value. The limit
is a constant, and text is never trimmed or rewritten. `null` is admitted and blank text is not
checked.

```csharp
TextAdmission.Admit(producerKey, nameof(producerKey));
```

## Who applies the rules

[Message envelopes](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission),
[contribution values](../Gloaming.Messaging/docs/contributions.md) and
[audit entries](../Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md#details-admission)
apply both rules.
[Event store appends](../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
and the [start input and state of a workflow](../Gloaming.Messaging/docs/workflows.md#errors) follow the JSON
rule. A [conversation transcript](../Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md)
applies only the size budget; call `JsonAdmission.Admit` yourself for the rule. Values that your own SQL or
another program writes, and other columns, are not checked; call the same methods in your own writers. The
rules assume a database that stores Unicode text.

A reader of a stored document that wraps an admitted value allows the admitted depth plus its own
containers:

```csharp
// This envelope adds two objects around the admitted payload.
var options = new JsonSerializerOptions { MaxDepth = JsonAdmission.MaxDepth + 2 };
```
