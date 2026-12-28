# Gloaming.Messaging.RabbitMQ

Two helpers for an application that publishes and receives through RabbitMQ.Client, usable apart:

- `RabbitMqEnvelope` maps an outgoing message to AMQP properties, and a delivery to an incoming message.
- `RabbitMqSession` owns a connection and its channels, closes them safely, and can report the loss of any
  of them.

## When to use it

Your messages travel over RabbitMQ and you work with the client's own `IChannel`. Exchanges, routing,
topology, confirms, acknowledgement and dead-lettering stay with you.

## Install

```bash
dotnet add package Gloaming.Messaging.RabbitMQ
```

It brings `Gloaming.Messaging` and RabbitMQ.Client, and no hosting, storage or telemetry package.

## Example

A session that stops the host when the broker is lost:

```csharp
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

await using var session = await RabbitMqSession.OpenAsync(
    new ConnectionFactory
    {
        Uri = brokerUri,
        AutomaticRecoveryEnabled = false, // the session then reports a loss
        ClientProvidedName = "exports-dispatch",
        ContinuationTimeout = TimeSpan.FromSeconds(5),
    },
    connectionCloseTimeout: TimeSpan.FromSeconds(5),
    logger,
    startupToken);
IChannel channel = await session.CreateChannelAsync(
    new CreateChannelOptions(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true),
    startupToken);
await channel.QueueDeclarePassiveAsync(queue, startupToken);

// In a BackgroundService of the host:
protected override async Task ExecuteAsync(CancellationToken stoppingToken)
{
    try
    {
        await session.WaitForTerminalShutdownAsync(lifetime.ApplicationStopping);
    }
    catch (OperationCanceledException)
    {
        return; // The host is stopping.
    }

    Environment.ExitCode = 1;
    lifetime.StopApplication();
}
```

## Guides

- [Delivery sample](../samples/Delivery/README.md): a publisher and a receiving worker.
- [Wholesale's broker](../../../samples/Wholesale/Worker/Broker/README.md): several channels on one session,
  with the client's automatic recovery.
- [Process recovery](../docs/worker-recovery.md): what is safe when a worker or the broker stops.

## Envelope mapping

Publish an envelope with the properties that `ToProperties` creates:

```csharp
var properties = RabbitMqEnvelope.ToProperties(message, "exports", Activity.Current);
await channel.BasicPublishAsync(
    exchange: "",
    queue,
    mandatory: true,
    properties,
    Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
    token);
```

Read a delivery back with `Read`, naming the only producer that the queue is trusted to carry:

```csharp
IncomingMessage message;
try
{
    message = RabbitMqEnvelope.Read(delivery.BasicProperties, delivery.Body, "exports");
}
catch (MessageEnvelopeException invalid)
{
    logger.LogWarning("Delivery refused: {Reason}.", invalid.Reason);
    await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, token);
    return;
}
```

The names on the wire are fixed:

| Envelope | AMQP |
| --- | --- |
| `MessageId` | Property `MessageId`, as GUID text |
| `MessageName` | Property `Type` |
| `CorrelationId` | Property `CorrelationId` |
| Producer key, an argument of both functions | Header `producer-module` |
| `SchemaVersion` | Header `schema-version`, a 32-bit integer |
| `TenantKey` | Header `tenant-key` |
| `CausationId` | Header `causation-id` |
| `TraceParent` and `TraceState` | Headers `traceparent` and `tracestate` |

The properties are persistent with content type `application/json`; the body is the payload's JSON text in
UTF-8. An absent optional value writes no header, and the route key is never written. The activity passed to
`ToProperties` replaces the message's own trace context as a whole. RabbitMQ.Client's own instrumentation,
when a listener is attached, then replaces it with the send span. AMQP limits the `Type` and `CorrelationId`
properties to 255 bytes of UTF-8, slightly less than an envelope admits, and the client refuses a longer
value on publish.

`Read` throws `MessageEnvelopeException`, which
[Gloaming.Messaging](../Gloaming.Messaging/README.md#envelopes) declares for every transport, for a delivery
that is not a valid envelope. Receiving it again can't succeed. Its `Reason` names the invalid part:

| Reason | The delivery |
| --- | --- |
| `InvalidMessageId` | has no `MessageId` property, or one that is not a GUID or is empty |
| `UnexpectedProducer` | has no `producer-module` header, one that is not UTF-8 text, or another producer's |
| `InvalidSchemaVersion` | has no `schema-version` header, or one that is not a positive AMQP 32-bit integer |
| `InvalidText` | has no `Type` property; or its name, tenant key, correlation ID or causation ID is not text that `IncomingMessage` admits, or one of those headers is not UTF-8 text |
| `InvalidPayload` | has a body that is not JSON that `IncomingMessage` admits |

A null header counts as absent; an empty one doesn't. Trace context that is not valid is dropped instead.
Whether the message's name, version and tenant are acceptable here is your check, after `Read`. The producer
header is a claim, not authentication: broker permissions decide who can publish.

## The session and its channels

`OpenAsync` opens a connection from your factory and never changes the factory. The connection close timeout
is positive and at most 4,294,967,294 ms; another value throws `ArgumentOutOfRangeException` before
connecting. The client has a minimum of its own, so a very small value doesn't promise a shorter shutdown.
An error of the client while opening keeps its type, such as `BrokerUnreachableException` when no
broker answers, also after you cancelled.

The client can report your cancellation with a token of its own, which it links to its timeouts.
`OpenAsync` and `CreateChannelAsync` then throw `OperationCanceledException` with your token, and
the client's exception is the inner one. Read that one before you try again: the broker can have
accepted the connection or the channel all the same.

`CreateChannelAsync` returns a channel that the session owns. Ask for confirms in its options, and create a
separate channel for each concurrent role: the session serializes neither publishing nor receiving, and the
client's rules for using a channel concurrently stay yours. Use the channel directly but let the session
dispose it. It creates, checks and deletes no queue.

`Connection` is the client's connection, for what the session doesn't wrap, such as `UpdateSecretAsync`,
`IsOpen` and your own event handlers. On a session without automatic recovery, closing or disposing it is a
loss of the session, and so is closing a channel that the session owns.

A channel you create on `Connection` is yours to dispose. The session doesn't observe it, so it can close
without a loss. Use one for a short task, such as a passive declare, after which the broker closes the
channel with 404 when the queue is missing:

```csharp
await using IChannel probe = await session.Connection.CreateChannelAsync(cancellationToken: token);
try
{
    await probe.QueueDeclarePassiveAsync(queue, token);
}
catch (OperationInterruptedException missing) when (missing.ShutdownReason?.ReplyCode == 404)
{
    // The queue does not exist. The session and its own channels stay open.
}
```

## Disposal

`DisposeAsync` aborts the connection, then disposes the owned channels, the latest first, then the
connection, and with it every channel on it, yours included. Every step runs even when an earlier one fails:
one failure is rethrown as it is, several as an `AggregateException`. Later and concurrent calls get the
same outcome.

- Creating a channel after disposal has started throws `ObjectDisposedException`, also for a call that was
  still waiting its turn. A channel whose creation was already under way is disposed with the others.
- Stop your publishers and consumers first. No timeout here bounds your own code. The factory's
  `ContinuationTimeout` also covers the last step of closing the connection, which can take longer than the
  close timeout.
- Don't change the client's lifetime settings, such as a channel's `ContinuationTimeout`, while you rely on
  the session to clean up.
- Don't dispose the session from an event handler of the client: the close then waits for a timeout. Dispose
  it outside the handler, on a session without automatic recovery after `WaitForTerminalShutdownAsync`.

## Losing the broker

Whether the client reconnects is your choice, on the factory.

**With `AutomaticRecoveryEnabled`, the client's default,** RabbitMQ.Client recovers connections and topology
within its own limits, and the session only owns and disposes. `WaitForTerminalShutdownAsync` throws
`InvalidOperationException`, because a loss may be temporary.

**Without it,** the session observes its connection and every owned channel from the moment it opens.
`WaitForTerminalShutdownAsync` completes with the client's `ShutdownEventArgs` of the first unexpected loss,
also when that happened before the call. Nothing reopens the session: decide whether to stop the process.

- Any number of waits can run. After disposal has started, a new one throws `ObjectDisposedException`.
- Cancelling the token ends the wait cancelled, unless a loss has completed it already. A token that is
  cancelled at the call ends it cancelled even after a loss.
- Disposing the session is no loss, and ends every pending wait cancelled.
- Code after the wait may stop the host or dispose the session, because it doesn't run in the client's event
  handler.
- The logger passed to `OpenAsync` gets the first loss as an error, a blocked connection as a warning and
  its release as information, until disposal. No payload, URI or credential is logged.

A cancelled, timed out or closed publication may still have reached the broker, and a blocked connection
doesn't say that a message was refused. The outbox publishes such a message again with the same ID. A
receiver commits its [inbox intake](../docs/inbox.md#intake-before-acceptance) before it acknowledges.
