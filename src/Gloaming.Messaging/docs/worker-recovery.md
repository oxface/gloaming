# Process recovery

This guide is for the owner of the processes that dispatch, receive and process. It says what is safe when a
process stops or dies, how to stop when the broker is lost, and what your supervisor must do. The database
keeps the work; no recovery command is needed after a restart.

## What a stop leaves behind

| The process stops or dies | What remains | What happens next |
| --- | --- | --- |
| Before a claim is committed | The message, as it was | It is claimed again |
| During a publication | A claim without an outcome. The transport may have accepted the message | It is published again after the lease expires, with the same ID |
| After the publisher returned, before the completion is committed | The same | It is published a second time |
| Before intake is committed | Nothing in the inbox | The broker delivers an unacknowledged message again |
| After intake is committed, before the acknowledgement | The delivery in the inbox | The broker's repeat is recognized, as long as [the receipt is kept](inbox-retention.md#what-expiry-means) |
| During processing, before the commit | The delivery, eligible as before; the handler's local writes are rolled back | It is processed again. An effect outside the database can happen twice |

A dispatch claims and completes its messages together, so with a [batch size](outbox.md#the-batch-size) above
1 a stop can leave a whole batch claimed, and publish all of it again.

- **A publication that ends because you cancelled it records no failure**, and its claim expires. A
  publisher's own failure or timeout records one ([what is counted](outbox-recovery.md#what-is-counted)).
  Neither proves that the transport refused the message.
- Don't clear a lease or rewrite a message to get going sooner. A process that you believe is dead may still
  publish.
- Don't run migrations as part of recovery.

## When the broker is lost

Choose one of two ways, on the connection factory.

**Stop the process.** Turn automatic recovery off, and let the [session of the RabbitMQ
package](../Gloaming.Messaging.RabbitMQ/README.md#losing-the-broker) report the first unexpected loss of the
connection or a channel. Set a nonzero exit code and stop the host; a restarted process opens a new session.
The [Delivery sample](../samples/Delivery/README.md) does this for dispatch and receive, also while they are
idle. A retry in a new database scope can't repair a channel that is closed for good.

**Let the client reconnect.** RabbitMQ.Client recovers connections and topology within its own limits, and
the session then can't be asked to wait for a loss.
[Wholesale](../../../samples/Wholesale/Worker/Broker/README.md) does this. A channel that the broker closed
because of an error is still your concern.

A blocked connection, as under a broker's resource alarm, is not a loss. A publication may wait for it; give
it a deadline, and the outbox retries it.

## Restart and supervise

Run each role under a supervisor that restarts it, with a delay between restarts, and that restarts an
unexpected exit whatever its code.

- With `BackgroundServiceExceptionBehavior.StopHost`, the host stops when a hosted worker faults, and
  `RunAsync` rethrows the fault. The [Hosting
  README](../Gloaming.Messaging.Hosting/README.md#select-a-worker) shows how to exit with a nonzero code.
- With `Ignore`, a faulted worker stays stopped while the process runs on.
- A process that runs but gets nothing done needs an alert of your own. The
  [backlog](outbox-observability.md) shows messages that nobody dispatches.

## Stop in time

The host's stopping token reaches the publisher and the handler, and each decides how fast it ends. Nothing
here aborts code that ignores its token, or takes back an effect outside the database.

- Give each publication a deadline of its own, [well below the lease](outbox.md#the-time-a-publication-has).
- Closing a RabbitMQ session has a close timeout, and the factory's `ContinuationTimeout` bounds its last
  step ([disposal](../Gloaming.Messaging.RabbitMQ/README.md#disposal)). The sample sets both to five
  seconds.
- Your supervisor's grace period must cover the publication, the handler, closing the broker and flushing
  telemetry. After it, the supervisor kills the process, which can lose the last logs and spans. The table
  above then says what remains.
