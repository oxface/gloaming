# EventReactions family

Events that your objects raise, and reactions that handle them before the same transaction commits.

| Package | Use it for |
| --- | --- |
| [Gloaming.EventReactions](Gloaming.EventReactions/README.md) | Buffers for raised events, typed reactions and their ordered dispatch, without EF Core. |
| [Gloaming.EventReactions.EntityFrameworkCore](Gloaming.EventReactions.EntityFrameworkCore/README.md) | The same as part of saving an EF Core context. |

The [Sales](../../samples/Wholesale/modules/Sales/README.md) module of the Wholesale sample uses them. The
[test guide](../../tests/README.md#maintained-suites) lists the suites.
