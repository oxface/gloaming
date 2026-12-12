# 0048: Envelope payload admission in one module

Date: 2026-12-11, revised 2026-12-12 before merge: one property-name rule for every caller.
Status: Implemented.

PostgreSQL JSONB keeps only the last of an object's repeated property names. Due-intent staging
and contribution sets rejected payloads with repeated names through a check internal to the
PostgreSQL provider, but outbox enqueue and inbox intake did not. Whether an `OutgoingMessage`
was valid therefore depended on which operation stored it, and an outbox or inbox payload with
repeated names silently lost the earlier values. Event appends, the event save guard and audit
details admit through the same `JsonAdmission` and also accepted repeated names, so the same
value was admissible in one Gloaming store and not in another. Contribution values applied the
depth limit through their own parse and had no size budget, so a compact value such as
`[1e131000, ...]` rendered megabytes whenever a later contribution read the generation's
retained values under its lock. The retained contribution envelope and workflow ledger readers
restated the 64-container payload depth as the literals 66 and 67.

## Decision

`JsonAdmission.Admit(value, subject)` in [`Gloaming.Json`](../../src/Gloaming.Json/README.md)
rejects, with `JsonException`, any object that repeats a property name at any nesting level, in
addition to the depth, budget and storability limits. Names are compared ordinally after
decoding escapes, as JSONB compares keys, and the message does not include the name. This is
one rule with no option to allow repeated names, so it applies to every caller: message
envelopes, contribution values, event appends and the event save guard
([0042](0042-event-payload-admission.md)), and audit details
([0045](0045-audit-details-admission.md)).

`IncomingMessage`, `OutgoingMessage` and `ContributionValue` admit their payloads through this
method. Contribution values therefore follow the whole message payload rule: depth, the 1 MiB
canonical budget ([0040](0040-canonical-message-payload-budget.md)), storable values
([0046](0046-postgresql-storable-message-admission.md)) and unique names. Due intents and
contribution terminal templates receive only constructed envelopes, so the provider keeps no
check of its own. Admitted audit details hold no repeated names, so the audit guard compares
stored details with `JsonElement.DeepEquals`, which ignores the member order JSONB stores, and
no longer models JSONB's last-value rule.

`JsonAdmission.MaximumDepth` exposes the 64-container depth. The contribution envelope reader
allows that depth plus its two wrapper containers, and the workflow ledger reader plus its
three ([0034](0034-durable-json-depth.md)). The committed feed reader keeps its own depth
because its package depends on no Gloaming package.

## Consequences

This is a breaking admission change. Envelope construction rejects a payload with repeated
names with `JsonException`, before inbox intake, outbox enqueue, due-intent staging or
contribution registration can receive it. `EventStore.AppendAsync` rejects an event payload with
repeated names while it encodes the batch, the required-inline-state save guard rejects an
inserted event row with them before EF writes, and the `AuditEntry` constructor rejects such
details, each with `JsonException`. A contribution value with repeated names, beyond the budget
or with values JSONB cannot store fails at construction with `JsonException`. Transport adapters
that classify `JsonException` from envelope construction as an invalid envelope reject such
deliveries. JSONB cannot retain repeated names, so stored rows hold none. Each contribution
addition, including an equal retry, admits the generation's retained values again as it reads
them. A value stored beyond the budget, by another writer or by an earlier Gloaming version,
therefore makes every later addition to that generation fail with `InvalidDataException`, with
the admission `JsonException` as its inner exception, as for other unreadable retained
contributions, while an eligible timeout, which reads no values, still closes the generation.
Contribution sets stay outside the recovery of
[0043](0043-unreadable-retained-envelope-recovery.md), and before 1.0 no
retained-data compatibility is supplied for such values.
