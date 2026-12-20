namespace Gloaming.Messaging;

/// <summary>The inbox store's consumer classification and retry/stop policy.</summary>
/// <remarks>
/// A store has one policy for all its subscriptions; a store with several subscriptions branches on
/// <see cref="InboxFailure.SubscriptionKey"/>. Decide synchronously without I/O or business mutation.
/// Invalid decisions/errors abort accounting.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxFailurePolicy<TStore>
{
    /// <summary>Select retry eligibility or dead-letter state after local work has rolled back.</summary>
    /// <param name="failure">The failed delivery and its proposed counts.</param>
    /// <returns>The decision to record.</returns>
    InboxFailureDecision Decide(InboxFailure failure);
}
