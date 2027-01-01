namespace Gloaming.Messaging;

/// <summary>Lists the routes whose dispatched messages a worker deletes, each with its retention
/// period.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in an attempt's scope, lists the routes at the
/// start of each round and then deletes one batch of each. A route that the source adds or drops,
/// or whose period it changes, counts from the next round. Register a source of your own, scoped or
/// as a singleton, when the routes change while the host runs, and
/// <see cref="MessagingServiceCollectionExtensions.AddOutboxRetentionRoutes{TStore}"/> when they
/// don't. Nothing of a route that is never listed is deleted.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public interface IOutboxRetentionSource<TStore>
{
    /// <summary>Lists the routes of one round, in the order in which the worker takes
    /// them.</summary>
    /// <remarks>A route that is listed more than once has one turn, at its first place, with the
    /// longest of its periods. An exception, also while the list is read, ends the attempt with
    /// nothing deleted: the worker logs it, waits and asks again.</remarks>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The routes, empty when there is nothing to delete.</returns>
    Task<IReadOnlyList<OutboxRetentionRoute>> ListRoutesAsync(CancellationToken cancellationToken);
}
