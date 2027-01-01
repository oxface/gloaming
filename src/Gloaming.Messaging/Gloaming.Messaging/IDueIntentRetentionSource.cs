namespace Gloaming.Messaging;

/// <summary>Lists the scopes whose released and suppressed due intents a worker deletes, each with
/// its retention period.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in an attempt's scope, lists the scopes at the
/// start of each round and then deletes one batch of each. A scope that the source adds or drops,
/// or whose period it changes, counts from the next round. Register a source of your own, scoped or
/// as a singleton, when the scopes change while the host runs, and
/// <see cref="MessagingServiceCollectionExtensions.AddDueIntentRetentionScopes{TStore}"/> when they
/// don't. Nothing of a scope that is never listed is deleted. The list is not the one of
/// <see cref="IDueIntentScopeSource{TStore}"/>: a scope that is no longer released can still hold
/// closed rows.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
public interface IDueIntentRetentionSource<TStore>
{
    /// <summary>Lists the scopes of one round, in the order in which the worker takes
    /// them.</summary>
    /// <remarks>A scope that is listed more than once has one turn, at its first place, with the
    /// longest of its periods. An exception, also while the list is read, ends the attempt with
    /// nothing deleted: the worker logs it, waits and asks again.</remarks>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The scopes, empty when there is nothing to delete.</returns>
    Task<IReadOnlyList<DueIntentRetentionScope>> ListScopesAsync(
        CancellationToken cancellationToken
    );
}
