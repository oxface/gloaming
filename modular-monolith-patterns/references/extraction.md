# Extract a module into a service

**This runbook is not proven.** No module has been extracted with it in the Gloaming repository, and
no test runs its steps. Try each in a test environment first.

## When to extract

Extract a module only when at least one of these is true today:

- it needs other hardware, or has to scale on its own;
- it must fail alone, or keep working when the rest fails;
- it has other security or legal limits;
- its team is blocked by the shared release.

Cleaner code is not a reason: [module boundaries](structure.md) give you that without a network. Do
not make Contracts calls remote-ready in advance.

## The steps

Steps 1 to 4 improve the application even if you stop there. From step 6 on, going back means moving
data.

1. **Find every connection.** List who calls the module and whom it calls, from the
   [module map](structure.md#module-map), and break any cycle. List every reader of its tables, also
   reports and scripts, and search the database for views and foreign keys that lead to them.
   *Breaks:* nothing, unless breaking a cycle turns a call into a message (step 3).

2. **Close its data.** Give the module
   [its own role](data-ownership.md#a-schema-and-a-role-per-module) and take all other access away,
   except the reporting role's. Run like this for a while in production.
   *Breaks:* every direct reader you missed, with "permission denied". A
   [view](data-ownership.md#no-views-across-modules) or a foreign key in another schema keeps
   working without an error, so only the search in step 1 finds it.

3. **Turn effects across the boundary into messages,** in both directions, through
   [outbox and inbox](messaging.md#outbox-and-inbox).
   *Breaks:* callers that expect the effect to be done when the call returns.

4. **Decide each remaining direct call:** a copy, a remote call, or move the logic
   ([example](#example-the-calls-to-stock)).
   *Breaks:* decisions that now read a [copy](projections.md), which can be old.

5. **Host the module alone, still on the same database.** Callers keep the Contracts interface; a
   client behind it calls the new host, with a timeout and retries. After a timeout the caller does
   not know whether a change happened, so retry one only with a
   [command receipt](messaging.md#logical-command-receipts). The new host runs the module's inbox
   worker. The application's Worker only delivers the messages, in both directions, and keeps the
   module's intake and login for that until step 7. Both then contain the module's code, so each
   migration must suit both.
   *Breaks:* what one process gave for free. User, tenant and trace must cross the network, and the
   new host authenticates its callers itself. The two sides deploy separately, so Contracts may
   change only in [compatible ways](events.md#change-a-public-event).

6. **Move the schema to its own database,** in a planned pause or with logical replication. Only one
   place accepts writes at any time: stop the module's host and the Worker's deliveries, move the
   data, point both at the new database, and only then start them again. The outbox and inbox rows
   move too, or messages are lost or handled twice.
   *Breaks:* reports across the schemas, and a backup that holds both at the same moment. Logical
   replication
   [does not copy](https://www.postgresql.org/docs/18/logical-replication-restrictions.html)
   sequence values or schema changes. A
   [committed feed](projections.md#project-from-the-committed-feed) needs
   [one statement after a logical restore](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#runtime-grants-and-retention),
   or projections can miss events.

7. **Change the delivery.** [Add a broker](messaging.md#add-a-broker) in place of the Worker's
   direct delivery; it changes the publisher and the intake adapter, not the module. The
   [RabbitMQ](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md) and
   [Kafka](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md)
   packages carry the message ID and the producer.
   *Breaks:* recognizing repeats, if an identity changes. A message can arrive both ways, and the
   [inbox](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox.md#intake-before-acceptance)
   recognizes it only with the same message ID, producer and subscription.

8. **Delete the old code, schema and role.** Keep the Contracts and the client.
   *Breaks:* the way back. Take a backup first.

## Example: the calls to Stock

Stock moves out:

| Orders uses Stock to | Decision in step 4 |
| --- | --- |
| Reserve the items of an order | A message, since step 3 |
| Show item names in the order list | A copy in Orders, [filled from Stock's events](replay.md) |
| Check that an item exists before it accepts an order | A remote call. Decide what Orders does when Stock does not answer |
| Calculate a delivery date from Stock's data alone | The calculation moves into Stock |
