# Gloaming.Json

Admission of JSON values, and of identity and label text, before they are stored. One fixed rule
applies on every database, so a value that is accepted can be stored and read back on each of them.
The package references only the .NET runtime libraries.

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

`JsonAdmission.Admit(value, subject)` returns its own copy of the value with the original JSON text.
It throws `JsonException` unless the value:

- is standard JSON in valid UTF-8;
- nests at most 64 containers (`JsonAdmission.MaximumDepth`);
- repeats no property name within an object, compared ordinally after decoding escapes:
  `{"a":1,"\u0061":2}` is refused, `{"a":1,"A":2}` is admitted;
- has no `\u0000` and no unpaired surrogate escape in a string or property name;
- has only numbers of at most 131,072 integer and 16,383 fraction digits when written without an
  exponent, with an exponent of at most ±1,073,741,822;
- has no number that grows by more than 320 characters when written without its exponent.

The last limit is policy; the others are what every supported database can store and every retained
reader can parse. Some databases write each number without its exponent on every read, so a few
bytes can read back as many digits. 320 is the smallest limit that admits every finite `double` as
`System.Text.Json` writes it; `double.Epsilon` (`5E-324`) reaches it, and `1E-16383` is refused. In
the worst case, an array of `1e324`, a value reads back about 55 times its size: 1 MiB as about
55 MiB. Write a number beyond the limit, such as `1e400`, as a string.

All of these limits are constants, not options. A message names the subject, except for a value that
is nested too deeply or is not standard JSON, where the message is the JSON reader's own. None quotes
a property name, a string or a number. JSON `null` is admitted; an undefined value or a blank subject
is an `ArgumentException`.
[ADR 0034](../../docs/adr/0034-durable-json-admission.md) gives the reasons.

## Size budget

How much text a store keeps is the store's own setting, not part of the rule.
`JsonAdmission.AdmitSize(value, subject, maximumBytes)` throws `JsonException` for a value whose JSON
text is longer than `maximumBytes` bytes of UTF-8, counted as given: whitespace, escapes and
exponents count as written. It reads only the length. Each store checks its budget before it writes,
1 MiB (`JsonAdmission.DefaultMaximumBytes`) unless set:

| Store | Budget |
| --- | --- |
| Outbox and inbox stores, due intents and contribution sets | the `maximumPayloadBytes` argument of the constructor and registration |
| `EventStore` appends | `EventSourcingStorageOptions.MaximumPayloadBytes` of the events table |
| `EfAudit` staging | the `maximumDetailsBytes` constructor argument |
| `EfConversationTranscript` appends | the `maxPayloadBytes` constructor argument |

Stored values are not measured when they are read, so lowering a budget leaves them readable. A
value can read back longer than its budget, as the rule above allows
([payload size across a hop](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-size-across-a-hop)).

`Admit` reads the whole value and copies it once, whatever a store's budget is: a message envelope,
contribution value or audit entry admits its value when it is constructed, before a store checks the
size. The transport's body limit bounds that work, so set one. A caller that knows the budget calls
`AdmitSize` first, as above.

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
code units (`TextAdmission.MaximumLength`), so at most 768 bytes of UTF-8, with no NUL character and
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
apply both rules, and
[event store appends](../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
the JSON rule. Values that native SQL or another session writes, and other columns, are not checked;
call the same methods in your own writers. The rules assume a database that stores Unicode text.

A reader of a stored document that wraps an admitted value allows the admitted depth plus its own
containers:

```csharp
// A retained envelope adds two objects around the admitted payload.
var options = new JsonSerializerOptions { MaxDepth = JsonAdmission.MaximumDepth + 2 };
```

## Tests

```sh
dotnet test --project src/Gloaming.Json/tests/Json.Tests/Json.Tests.csproj
```

The [suite](tests/Json.Tests/Json.Tests.csproj) needs no infrastructure. The Messaging, event
sourcing and auditing suites prove the rules and budgets against each database.
