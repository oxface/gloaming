namespace Gloaming.Messaging;

/// <summary>Lists the scopes whose due intents a worker releases.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in an attempt's scope, lists the scopes at the
/// start of each round and then releases one batch of each. A scope that the source adds or drops
/// counts from the next round. Register a source of your own, scoped or as a singleton, when the
/// scopes change while the host runs, and
/// <see cref="MessagingServiceCollectionExtensions.AddDueIntentScopes{TStore}"/> when they don't.
/// A scope that is never listed is never released.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
public interface IDueIntentScopeSource<TStore>
{
    /// <summary>Lists the scopes of one round, in the order in which the worker takes them.</summary>
    /// <remarks>A scope that is listed more than once has one turn, at its first place. An
    /// exception, also while the list is read, ends the attempt: the worker logs it, waits and asks
    /// again.</remarks>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The scope keys, empty when there is nothing to release. Each is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> admits.</returns>
    Task<IReadOnlyList<string>> ListScopesAsync(CancellationToken cancellationToken);
}
