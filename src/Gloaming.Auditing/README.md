# Gloaming.Auditing

| Package | Responsibility |
| --- | --- |
| [Gloaming.Auditing.EntityFrameworkCore](Gloaming.Auditing.EntityFrameworkCore/README.md) | Explicitly selected accepted-change audit entries, staged in the owning native EF transaction, with a save guard that keeps them to that transaction and refuses edits and deletes. |

The package needs no Tenancy, Persistence, Events, EventSourcing, Messaging, web, hosting or
provider package. The [package README](Gloaming.Auditing.EntityFrameworkCore/README.md) states
the contract: setup, the envelope rules, the save guard's errors, limits, consumer policy and
tests. The Wholesale Sales, Inventory and Access modules are its executable consumers.
