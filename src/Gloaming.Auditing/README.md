# Auditing family

A record of who did what to which subject, written in the transaction of the change that it describes.

| Package | Use it for |
| --- | --- |
| [Gloaming.Auditing.EntityFrameworkCore](Gloaming.Auditing.EntityFrameworkCore/README.md) | Audit entries that your code chooses and stages in its own EF Core context and transaction, with a save guard that refuses to change or delete one. It references no tenancy, event, messaging or web package. |

The [Sales](../../samples/Wholesale/modules/Sales/README.md) and
[Access](../../samples/Wholesale/modules/Access/README.md) modules of the Wholesale sample use it. The
[test guide](../../tests/README.md#maintained-suites) lists the suites.
