# 0044: JSON admission package

Date: 2026-12-09. Status: Accepted. The `Gloaming.Json` package and the rule against linked
`Compile` items are in effect on `main`.
[0049](0049-package-boundaries-without-friend-access.md) withdraws deliberate duplication; the
recurrence package's copy of the due-intent transaction check is still to be removed. The
internal module that [0047](0047-shared-staged-participation.md) added as a third sharing form
is a public extension API under 0049.

Messages ([0040](0040-canonical-message-payload-budget.md)) and event-store appends
([0042](0042-event-payload-admission.md)) apply one admission rule: at most 64 nested
containers and 1 MiB of canonical JSON, measured as the PostgreSQL JSONB text rendering.
0042 compiled one internal source file into both `Gloaming.Messaging` and
`Gloaming.EventSourcing.EntityFrameworkCore` through linked `Compile` items from `src/Shared`.
That copied the same internal type into two assemblies, introduced an unreviewed repository
pattern and hid a reusable mechanism from consumers whose other writers fill the same tables.

## Decision

The rule is the public `JsonAdmission.Admit(JsonElement value, string subject)` in a new
package, [`Gloaming.Json`](../../src/Gloaming.Json/README.md). It returns an independently
owned copy with the original text and throws `JsonException` for excess depth or size, and
since [0046](0046-postgresql-storable-message-admission.md) and
[0048](0048-envelope-payload-admission.md) for values JSONB cannot store and repeated property
names; every caller applies the same rule. The
limits stay fixed. The byte budget is internal; the depth is public as
`JsonAdmission.MaximumDepth` so that readers of wrappers around admitted values derive their
depth from it ([0048](0048-envelope-payload-admission.md)).
The method accepts JSON `null`; each caller keeps its own required-value checks and wording.

`Gloaming.Messaging` and `Gloaming.EventSourcing.EntityFrameworkCore` reference the package.
`Gloaming.Json` references only the .NET runtime libraries. Architecture tests enforce both.

Library packages do not share source through linked `Compile` items. A mechanism needed by
more than one package belongs in a focused package with its own public contract and tests,
or it is duplicated deliberately with the reason recorded.

## Consequences

Selecting Messaging or event storage now also restores `Gloaming.Json`, which ships in the
same package train. The type is named for admission rather than canonicalization: it does not
rewrite the JSON. Consumer writers outside `AppendAsync`, such as native sessions captured by
the committed feed, can apply the same bound explicitly. The rule, error type and limits are
unchanged, so no stored data or migration is affected.
