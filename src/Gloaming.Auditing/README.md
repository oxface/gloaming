# Gloaming.Auditing

| Package | Responsibility |
| --- | --- |
| [Gloaming.Auditing.EntityFrameworkCore](Gloaming.Auditing.EntityFrameworkCore/README.md) | Explicitly selected accepted-change audit entries, staged in the owning native EF transaction and checked by a save guard. |

A consumer chooses which accepted business changes to audit and stages an `AuditEntry` for each in
the transaction that commits the change, so the entry commits or rolls back with it. The package
needs no Tenancy, Persistence, Events, EventSourcing, Messaging, web, hosting or provider package;
native DI and provider mapping stay consumer setup, and classification, authorization,
required-audit selection, disclosure, query visibility and retention stay consumer policy. The
[package README](Gloaming.Auditing.EntityFrameworkCore/README.md) covers setup, the envelope
rules, the save guard's errors, limits and tests. The Wholesale Sales, Inventory and Access
modules are its executable consumers.
