# 0046: PostgreSQL-storable message admission

Date: 2026-12-10. Status: Implemented.

The PostgreSQL inbox casts each payload to JSONB and binds envelope text to text columns.
Admission ([0040](0040-canonical-message-payload-budget.md), [0044](0044-json-admission-package.md))
bounded depth and canonical size only. A JSON number outside the PostgreSQL `numeric` range, a
`\u0000` or unpaired surrogate escape, or NUL or an unpaired surrogate in envelope text therefore
passed construction and failed later at the inbox insert as a storage error. A receiver cannot
distinguish that error from an outage: the Delivery sample stopped its intake worker and left
the delivery to be redelivered, so the same message stopped intake again. Optional trace context
reached the same insert unvalidated, although
[0012](0012-durable-diagnostic-context-and-native-telemetry.md) says malformed diagnostic
parents cannot reject business work.

## Decision

`JsonAdmission.Admit` also rejects, with `JsonException`, values that PostgreSQL JSONB cannot
store in a UTF-8 database:

- a number whose positional form has more than 131,072 integer digits or more than 16,383
  fraction digits, the limits of `numeric`, computed from the digits and exponent without
  expanding them, or whose exponent is beyond ±1,073,741,822. `numeric` input refuses larger
  exponents whatever the digits: PostgreSQL 16 and later beyond ±1,073,741,823, earlier
  versions from that value;
- a string or property name with an escaped NUL or an escaped surrogate that is not part of a
  high-low pair;
- invalid UTF-8 anywhere in the value. `System.Text.Json` does not validate the UTF-8 inside
  strings and property names when it parses, and such text cannot be stored as PostgreSQL text.

Message envelopes therefore reject such payloads at construction, as a permanent input error,
like excess depth or size. Event appends inherit the same rule.

`IncomingMessage` and `OutgoingMessage` reject producer keys, routes, message names, tenant keys,
correlation IDs and causation IDs that are longer than 256 UTF-16 code units or contain NUL or
an unpaired surrogate, with `ArgumentException`. Npgsql sends text as strict UTF-8, which cannot
encode a surrogate outside a high-low pair, so such text fails at the insert just as NUL does.
The length bound keeps a retained row, the producer key in the inbox primary key and the span
attributes that copy correlation and causation IDs within a fixed size whatever a peer sends:
without it, a long header made every read of the row carry it, and a producer key beyond the
B-tree entry limit failed the primary-key insert as a storage error. 256 matches the workflow tenant key and
command-receipt scope key columns, and admitted text has at most 768 bytes of UTF-8. These are
business metadata, so they are rejected rather than rewritten or truncated. The NUL rule follows
the existing checks on other PostgreSQL-stored identifiers in Gloaming; the surrogate rule
matches the escaped-text rule for payloads.

The text rule is the public `TextAdmission.Admit(string? value, string paramName)` in
[`Gloaming.Json`](../../src/Gloaming.Json/README.md#text-admission), beside `JsonAdmission`, so
that audit entries ([0045](0045-audit-details-admission.md)), which cannot reference Messaging,
apply the same rule without a copy or friend access
([0049](0049-package-boundaries-without-friend-access.md)). It admits `null` and leaves blank
checks to each caller, as `JsonAdmission` leaves JSON `null`. The bound is fixed and public as
`TextAdmission.MaximumLength`.

Both envelopes omit unusable trace context instead of rejecting the message. A trace parent is
kept only in the 55-character lowercase W3C form, a subset of what `ActivityContext.TryParse`
accepts, with a version other than `ff` and nonzero trace and span IDs. Trace state is kept
only with a kept parent, and only when it has at most 512 characters of printable ASCII or tab.
That is the length W3C requires vendors to propagate. Anything else becomes `null`; the stored
state remains otherwise opaque.

## Consequences

Transport adapters that already classify `JsonException` and `ArgumentException` from envelope
construction as invalid envelopes reject these deliveries without retrying them. An admitted
envelope's payload and text are storable, so its inbox insert fails only for storage,
transaction or receipt-conflict reasons. The subscription key in the same primary key is the
consumer's configuration and is not admitted. Unusable raw diagnostic strings are omitted; they
never produced a native link. A future-version or hierarchical trace parent is omitted, as is longer trace state.

This is a breaking admission change. Before 1.0 no retained-data compatibility is supplied.
PostgreSQL could not have stored the newly rejected payloads or business text other than text
longer than 256 code units; a retained row with such text fails readback admission like any
other inadmissible envelope ([0043](0043-unreadable-retained-envelope-recovery.md)). Retained
trace context that is now unusable is omitted when the envelope is rebuilt. A non-UTF-8
database can still reject escaped characters it cannot represent; consumers using one bound
their payloads themselves. See the [admission rule](../../src/Gloaming.Json/README.md#admission-rule)
and [diagnostic context](../../src/Gloaming.Messaging/docs/observability.md).
