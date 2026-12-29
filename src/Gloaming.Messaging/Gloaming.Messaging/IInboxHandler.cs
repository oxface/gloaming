namespace Gloaming.Messaging;

/// <summary>Handles one delivery inside its processing step.</summary>
/// <remarks>Decoding, checks and the bounded local effects are the consumer's. Write only on the
/// delivery's transaction; do not commit, roll back or replace it, and perform no external effects.
/// Enqueue outgoing work instead. A step can give several deliveries to one instance, one after
/// another, so keep nothing from one for the next.</remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxHandler<TStore>
{
    /// <summary>Applies local effects on the delivery's transaction; normal return lets the step complete
    /// the delivery.</summary>
    /// <param name="delivery">The rebuilt message and the step's transaction.</param>
    /// <param name="cancellationToken">The step's token.</param>
    /// <returns>A task that completes when the local effects are written.</returns>
    Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken);
}
