# 0045: Audit details admission

Date: 2026-12-09. Status: Implemented. Amended 2026-12-12: details also reject repeated
property names (see the amendment below).

`AuditEntry` requires non-null `Details` JSON and stages an owned copy in the consumer's
transaction ([0011](0011-explicit-transactional-audit.md)). Without a bound, a value deeper than
64 containers is constructed and staged, then fails inside Npgsql's default JSON codec as
a `DbUpdateException` when the business transaction saves. No size bound applies, so an audit
row can retain a rendering of any size, which every later query that materializes the
`AuditRecord` must read. Messages ([0040](0040-canonical-message-payload-budget.md)) and event
appends ([0042](0042-event-payload-admission.md)) already bound their payloads.

## Decision

The `AuditEntry` constructor admits `Details` with `JsonAdmission.Admit` from the
[`Gloaming.Json`](../../src/Gloaming.Json/README.md) package
([0044](0044-json-admission-package.md)): at most 64 nested containers and 1 MiB (1,048,576
bytes) of canonical JSON, measured as the PostgreSQL JSONB text rendering. A violation throws
`JsonException` before the entry exists, so nothing is staged. JSON `null` remains an
`ArgumentException`. The limits are the package's fixed constants, not audit options.

The admitted copy keeps the original JSON text, so the pending-envelope guard's exact text
comparison and the stored-value comparison are unchanged. `Gloaming.Auditing.EntityFrameworkCore`
references `Gloaming.Json`; architecture tests enforce the declaration.

## Consequences

This is a breaking admission change: details beyond either limit fail at construction rather
than at save or not at all. Before 1.0 no retained-data compatibility or migration is supplied,
and stored rows are not re-admitted when read. Rows written by native SQL or other sessions are
not admitted. The budget bounds storage and reads; it does not classify sensitive fields, which
remain consumer policy. See the
[package contract](../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md#errors-and-supported-contract)
and the [transactional contract](../../src/Gloaming.Auditing/docs/transactional-audit.md#details-admission).

## Amendment 2026-12-12: repeated property names

Under [0048](0048-envelope-payload-admission.md), `JsonAdmission` also rejects any object that
repeats a property name at any nesting level, compared ordinally after decoding escapes, because
JSONB keeps only the last one. The rule has no option, so the `AuditEntry` constructor rejects
details such as `{"x":1,"\u0078":2}` with `JsonException` before anything is staged. Names that
differ only in case, or repeat only across separate objects, remain admitted. Because admitted
details hold no repeated names, the guard's stored-value comparison no longer models JSONB's
last-value rule: it compares stored details structurally, ignoring the member order JSONB
stores. The pending-envelope comparison stays exact. This is a further breaking admission
change; before 1.0 no retained-data migration is supplied.
