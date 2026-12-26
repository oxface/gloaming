# ActorIdentity family

Who performs an operation, and optionally who caused it: one value for each operation, which the host sets
once and business code reads.

| Package | Use it for |
| --- | --- |
| [Gloaming.ActorIdentity](Gloaming.ActorIdentity/README.md) | The actor values, the holder of an operation's actor with its registration, and the check that an actor is identified. It references no other package. |
| [Gloaming.ActorIdentity.AspNetCore](Gloaming.ActorIdentity.AspNetCore/README.md) | ASP.NET Core: sets the actor of a request after the endpoint's policy authenticated the user and before authorization handlers run. It references the package above. |

[Actor and tenant in one operation](../Gloaming.Tenancy/README.md#actor-and-tenant-in-one-operation) shows
both families together, and the [Wholesale Api](../../samples/Wholesale/Api/README.md) uses both packages.
The [test guide](../../tests/README.md#maintained-suites) lists the suites.
