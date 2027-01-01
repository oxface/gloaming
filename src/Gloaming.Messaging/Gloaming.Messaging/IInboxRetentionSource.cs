namespace Gloaming.Messaging;

/// <summary>Lists the lanes whose processed receipts a worker deletes, each with its retention
/// period.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in an attempt's scope, lists the lanes at the
/// start of each round and then deletes one batch of each. A lane that the source adds or drops, or
/// whose period it changes, counts from the next round. Register a source of your own, scoped or as
/// a singleton, when the lanes change while the host runs, and
/// <see cref="MessagingServiceCollectionExtensions.AddInboxRetentionLanes{TStore}"/> when they
/// don't. Nothing of a lane that is never listed is deleted.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxRetentionSource<TStore>
{
    /// <summary>Lists the lanes of one round, in the order in which the worker takes
    /// them.</summary>
    /// <remarks>A lane that is listed more than once has one turn, at its first place, with the
    /// longest of its periods. An exception, also while the list is read, ends the attempt with
    /// nothing deleted: the worker logs it, waits and asks again.</remarks>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The lanes, empty when there is nothing to delete.</returns>
    Task<IReadOnlyList<InboxRetentionLane>> ListLanesAsync(CancellationToken cancellationToken);
}
