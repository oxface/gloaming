namespace Gloaming.Messaging;

/// <summary>Publishes the outbox's messages to the consumer's transport.</summary>
public interface IMessagePublisher
{
    /// <summary>Publishes one message and completes only after the transport accepts it.</summary>
    /// <remarks>
    /// The implementation owns destination mapping, transport configuration and what acceptance
    /// means. Throw when acceptance fails or is not confirmed. Acceptance does not mean the
    /// receiver has done its business work. The dispatcher may call again with the same message
    /// after an uncertain outcome, so honor cancellation.
    /// With a batch size above 1, <see cref="IOutboxDispatcher{TStore}.DispatchAsync"/> calls this
    /// method for a message while calls for others are still running, in claim order and each without
    /// waiting for the last. Use such a size only with an implementation that allows this and that
    /// doesn't use the dispatcher's connection: one that shares an EF context between calls doesn't.
    /// </remarks>
    /// <param name="message">The message to publish, with the same message ID on every
    /// retry.</param>
    /// <param name="cancellationToken">Cancels the publication, also when three quarters of the
    /// dispatcher's lease have passed.</param>
    /// <returns>A task that completes when the transport has accepted the message.</returns>
    Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken);
}
