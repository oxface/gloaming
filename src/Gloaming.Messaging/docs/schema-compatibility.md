# Schema compatibility

This guide is for changing a message's payload while old messages still exist: in an outbox, in a broker's
queue, or in an inbox as pending or dead-lettered deliveries. Messaging stores and forwards the message as
it was written and never upgrades it. The reader handles every version that can still arrive.

## Rules

- **Give each shape a version.** `MessageName` and `SchemaVersion` name the contract. When the JSON changes
  in a way that an old reader can't handle, raise the version and leave the old one's meaning alone.
- **Convert while reading, and only in memory.** Pass the original `IncomingMessage` to
  `IInbox.ReceiveAsync`, and read its versions in your adapter's check and in the handler. A handler gets
  the stored original.
- **Never store a converted message under the same ID.** The inbox compares the version and the payload too,
  so the same delivery in another version throws `InboxMessageConflictException`, even when both mean the
  same. The original stays recognized after an upgrade, a dead letter or a redrive, [until its receipt is
  deleted](inbox-retention.md#what-expiry-means).
- **Expect the same work under another ID.** A producer can send it again in the new version as a new
  message. The inbox stores both, and a business key of your own keeps the work from being done twice.

To read old versions as the newest one, an adapter or handler can use the upcasters of
[Gloaming.Events.Serialization](../../Gloaming.Events/Gloaming.Events.Serialization/README.md), which needs
no event store. Messaging doesn't depend on it. The [Delivery sample's
handler](../samples/Delivery/Rendering/RenderExportHandler.cs) reads versions 1 and 2 of its message this
way, before intake and again in processing. It turns a payload that can't be decoded into an
`InvalidDataException`, which receive rejects and the failure policy dead-letters.

## Roll out a new version

1. **Upgrade every reader first,** while producers still write the old version. That is each publisher that
   checks versions, each receiving adapter and each handler, in every process. An adapter and a handler can
   run in separate processes, and one old process is enough to refuse the new version.
2. **Then let producers write the new version.** The sample stands between these steps: its
   [producer](../samples/Delivery/Exports/ExportRequestCommands.cs) writes version 1, and every reader
   accepts 2.
3. **Keep reading the old version** while a message in it can still arrive: from an outbox that hasn't been
   dispatched, a queue, an inbox delivery that waits or is dead-lettered, a producer that wasn't upgraded,
   or a redrive. An outbox with nothing left to dispatch doesn't prove that; neither does retention.

**To go back,** let the producers write the old version again and keep the new readers. Don't put back a
reader that knows only the old version while a message in the new one can still arrive or be retried.
Nothing converts a message to an older version.

## When a reader was too old

- **Before intake.** An adapter that rejects a version it doesn't know has stored nothing. The message is
  lost unless the broker keeps rejected messages, for example with a dead-letter exchange.
- **After intake.** A handler that doesn't know the version fails, and the [failure
  policy](inbox-recovery.md#consumer-classification-and-stop-policy) retries or dead-letters the delivery.
  Deploy the handler that knows it, then [redrive](inbox-recovery.md#authorized-redrive-of-retained-work)
  the dead letter. A redrive keeps the ID, the version and the payload, so it only helps once the handler
  can read them.
- **In a publisher.** One that refuses a version fails the publication, and the [outbox's
  policy](outbox-recovery.md#consumer-failure-policy) decides in the same way.
