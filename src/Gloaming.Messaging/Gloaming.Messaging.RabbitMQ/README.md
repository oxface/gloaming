# RabbitMQ session and envelope mapping

Two parts for an application that publishes and receives through the native client, usable apart:

- `RabbitMqSession` owns a native connection and its channels, with safe acquired-resource cleanup
  and optional terminal-shutdown observation.
- `RabbitMqEnvelope` maps an outgoing message to AMQP properties, and a delivery to an incoming
  message.

The package depends on RabbitMQ.Client, native logging abstractions and
[Gloaming.Messaging](../Gloaming.Messaging/README.md), whose envelopes it maps. It has no EF,
Generic Host, DI, OTel SDK or business-contract dependency.

Reference Gloaming.Messaging.RabbitMQ and continue publishing/receiving through native IChannel:

```csharp
await using var session = await RabbitMqSession.OpenAsync(
    new ConnectionFactory
    {
        Uri = brokerUri,
        AutomaticRecoveryEnabled = false, // Choose fail-stop explicitly.
        ClientProvidedName = "exports-dispatch",
        ContinuationTimeout = TimeSpan.FromSeconds(5), // Native protocol RPC timeout.
        // Configure native TLS/credentials/handshake settings here when needed.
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

// A small BackgroundService in the host: fail-stop on unexpected loss.
protected override async Task ExecuteAsync(CancellationToken stoppingToken)
{
    try
    {
        await session.WaitForTerminalShutdownAsync(lifetime.ApplicationStopping);
    }
    catch (OperationCanceledException)
    {
        return; // Intentional stop.
    }

    Environment.ExitCode = 1; // Consumer process authority.
    lifetime.StopApplication();
}
```

Use `Gloaming.Messaging.RabbitMQ`, `RabbitMQ.Client` and the host's usual namespaces.
The complete executable examples are [standalone workers](../samples/Delivery/README.md) and the
[multi-channel workflow](../../../samples/Wholesale/Worker/Broker/README.md).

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

The properties are persistent with content type `application/json`; the body is the payload's JSON
text in UTF-8. An absent optional value writes no header, and the route key is never written. The
activity passed to `ToProperties` replaces the message's retained trace context as a whole.
RabbitMQ.Client's own instrumentation, when a listener is attached, then replaces it with the send
span. AMQP limits the `Type` and `CorrelationId` properties to 255 bytes of UTF-8, slightly less
than an envelope admits, and the client refuses a longer value on publish.

`Read` throws `MessageEnvelopeException`, which [Gloaming.Messaging](../Gloaming.Messaging/README.md)
declares for every transport, for a delivery that is not a valid envelope. Receiving it again cannot
succeed. Its `Reason` names the invalid part:

| Reason | The delivery |
| --- | --- |
| `InvalidMessageId` | has no `MessageId` property, or one that is not a GUID or is empty |
| `UnexpectedProducer` | has no `producer-module` header, one that is not UTF-8 text, or another producer's |
| `InvalidSchemaVersion` | has no `schema-version` header, or one that is not a positive AMQP 32-bit integer |
| `InvalidText` | has no `Type` property; or its name, tenant key, correlation ID or causation ID is not text that `IncomingMessage` admits, or one of those headers is not UTF-8 text |
| `InvalidPayload` | has a body that is not JSON that `IncomingMessage` admits |

A null header counts as absent; an empty one does not. Trace context that is not valid is dropped
instead.
Whether the message's name, version and tenant are acceptable here is your admission, after `Read`.
The producer header is a claim, not authentication: broker permissions decide who can publish.

Exchange, routing, topology, confirms, acknowledgement and dead-lettering stay with you.

## Ownership and native configuration

OpenAsync opens a connection from the caller's configured native factory and never changes it.
Every native setting, including `ContinuationTimeout` for protocol RPCs, stays with the caller.
The connection close timeout must be a positive finite value supported by .NET timers (at most
4,294,967,294 ms); an invalid value fails before connecting. Native minimum close windows still
apply: smaller positive values do not promise a smaller shutdown duration.

CreateChannelAsync returns an owned native channel. Select confirmations/tracking and separate
channels for concurrent roles explicitly. The session tracks channels before exposing them;
all acquired channels are included in cleanup after partial consumer setup failure. Use them
directly but let the session dispose them. All owned channels share its lifetime; on a
nonrecovering session, closing any of them is session loss. Do not change native lifetime settings
while relying on the selected cleanup policy. No queue creation/check/deletion, routing or acknowledgement
is hidden here. Native automatic topology recovery, if enabled by native configuration,
still performs its own recovery of previously declared topology.

`Connection` is the session's native connection, for what the session does not wrap, such as
`UpdateSecretAsync`, `IsOpen`, server properties and your own event handlers. The session owns it:
on a nonrecovering session, closing or disposing it is session loss. Do not dispose the session from
a native event handler: the close then waits for a timeout. Dispose it outside the handler, on a
nonrecovering session after `WaitForTerminalShutdownAsync`. A channel you create on the connection
is yours. Dispose it yourself; the session does not observe it, so it can close without being
session loss. Use one for a short-lived task, such as a passive declare, after which the broker
closes the channel with 404 when the queue is missing:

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

Disposing the session closes the connection and with it every channel, yours included.

Acquisition and disposal share a lifecycle guard. New acquisition after disposal starts fails
with ObjectDisposedException; an already admitted native creation is included in cleanup.
Repeated/concurrent disposal observes one cleanup outcome. Publication/intake is not serialized
or pooled by this guard; native per-channel concurrency rules remain the caller's obligation.

DisposeAsync aborts the connection first, disposes channels in reverse acquisition order, then
the connection, attempting all acquired resources despite errors. A single cleanup failure
retains its exception/stack; multiple failures use the BCL AggregateException in attempt order.
Native startup/protocol errors keep their original types. No transport-rejection result is
invented. The factory's ContinuationTimeout also covers the internal channel-zero close
continuation, which can otherwise wait after the connection-abort window finishes.

## Terminal shutdown and recovery choice

Native automatic recovery is not changed. Native defaults enable it. Finite consumers may
use ownership/cleanup alone. Wholesale's WorkflowBroker keeps recovery enabled and owns
separate publisher channels and one intake channel per workflow route;
native connection recovery, topology recovery and their limits remain RabbitMQ.Client behavior.
The integration does not supply reconnect/session replacement or certify recovery from every
permanent channel/topology error.

A session whose factory disables automatic recovery observes its connection and every owned
channel, including later channels, from the moment it opens. WaitForTerminalShutdownAsync
completes with the original native ShutdownEventArgs of the first unexpected loss, including one
that happened before the call; later losses do not replace it. Any number of waits may run. On a
recovery-enabled session it throws InvalidOperationException, so adopting cleanup does not
silently turn recoverable native disconnects into fail-stop.

Cancelling the wait's token is the intentional stop: the wait ends cancelled unless a loss already
completed it, and a token already cancelled when the wait begins wins over a retained loss.
Disposing the session is intentional too: it stops observation before closing anything, so
teardown is never a loss, and it ends every pending wait cancelled. The wait continues off the
native callback thread, so code after it may stop the host or dispose the session. The library
never sets process exit status or invokes Generic Host itself.

The optional logger passed to OpenAsync records, on a nonrecovering session until disposal, the
first terminal loss as an error and native blocked/unblocked notifications. Resource blocking is
diagnostic, not terminal loss or confirmed publication rejection. No payload, URI or credential
is logged.

## Delivery and shutdown limits

Stop intended operations cooperatively before disposal. Neither the native continuation timeout
nor the close window wraps arbitrary publisher/handler code or promises a process wall-clock
bound. Publisher-confirm attempt timers,
native handshake/socket settings, protocol continuations and connection close are different
policies. External supervision still owns restart/backoff, grace and forced termination.

Cancellation, timeout or close does not establish transport rejection. Publication stays
outside the outbox transaction; identity, lease fencing and claim/failure accounting stay with
the store. This package does not release claims or replay messages. Intake commits before ack;
receipt retention controls duplicate suppression. See [recovery/shutdown](../docs/worker-recovery.md).
