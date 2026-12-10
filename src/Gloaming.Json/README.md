# Gloaming.Json

Admission of JSON values for durable storage as PostgreSQL JSONB. The package references only
the .NET runtime libraries. [Message envelopes](../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission)
and [event store appends](../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
apply it to every payload, and [audit entries](../Gloaming.Auditing/docs/transactional-audit.md#details-admission)
to their details; consumers can apply the same bound to their own writers.

```csharp
using System.Text.Json;
using Gloaming.Json;

JsonElement payload;
using (var document = JsonDocument.Parse(json))
    payload = JsonAdmission.Admit(document.RootElement, "receipt payload");
// The payload remains usable after document disposal.
```

## Admission rule

`JsonAdmission.Admit(value, subject)` accepts at most 64 nested JSON containers and at most
1 MiB (1,048,576 bytes) of canonical JSON. It rejects either violation with `JsonException`,
even when the producer's parser or serializer options allowed more. The limits are fixed
constants, not options. The returned copy keeps the original JSON text; admission does not
canonicalize or rewrite it. JSON `null` is admitted; callers that require a value check
for it themselves. An undefined `JsonElement` or a blank subject throws `ArgumentException`.
The subject names the value in the rejection message, such as
`The receipt payload exceeds 1048576 bytes of canonical JSON.`

Canonical size is the UTF-8 length of the text PostgreSQL renders from the stored JSONB value,
which every retained reader materializes. It is computed from the parsed tokens, without
expanding numbers:

- Separators count as `, ` and `: `; other input whitespace is not counted.
- Numbers count in full positional notation with their input scale: `1e131000` counts as
  131,001 bytes, `1.5e-3` as `0.0015` and `1.50` as `1.50`. A compact exponent cannot
  therefore become a large retained value.
- Strings count after decoding escapes. Quote, backslash and control characters are re-escaped
  as JSONB output escapes them; other characters count as UTF-8.
- Duplicate object properties all count, although JSONB keeps only the last one. This
  approximation never undercounts. The count assumes a UTF-8 database encoding.

Raw input whitespace is not counted, so consumers still bound raw transport bodies, request
sizes and collection counts. Admission does not validate PostgreSQL's numeric range or string
restrictions and checks no other column. Values written through native SQL or other sessions
are not admitted unless their writer calls it.
See [ADR 0040](../../docs/adr/0040-canonical-message-payload-budget.md) for the budget and
[ADR 0044](../../docs/adr/0044-json-admission-package.md) for the package.

## Tests

The [admission suite](tests/Json.Tests/Json.Tests.csproj) checks depth, ownership, argument
errors and the size arithmetic at the budget boundary. It needs no infrastructure:

```sh
dotnet test --project src/Gloaming.Json/tests/Json.Tests/Json.Tests.csproj
```

The [inbox provider suite](../Gloaming.Messaging/tests/InboxPostgres.IntegrationTests/PayloadBudgetTests.cs)
compares the counted renderings with an actual PostgreSQL server. The Messaging and
EventSourcing provider suites prove that inbox intake, outbox staging and event appends reject
inadmissible payloads before writing them. The audit suite proves that audit entries reject
inadmissible details before staging.
