namespace Gloaming.Messaging;

/// <summary>Lists the generations of recurring schedules that a worker plans.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in an attempt's scope, lists the generations at the
/// start of each round and then plans each of them once. A generation that the source adds or drops
/// counts from the next round. Register a source of your own, scoped or as a singleton, when the
/// generations change while the host runs, and
/// <see cref="MessagingServiceCollectionExtensions.AddRecurringGenerations{TStore}"/> when they don't.
/// A generation that is never listed is never planned. Listing one doesn't register it: call
/// <see cref="IRecurringIntents{TStore}.RegisterAsync"/> once before. Dropping one doesn't stop it: what
/// is already staged stays pending until <see cref="IRecurringIntents{TStore}.StopAsync"/> suppresses it.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's recurring-intent registration.</typeparam>
public interface IRecurringGenerationSource<TStore>
{
    /// <summary>Lists the generations of one round, in the order in which the worker takes
    /// them.</summary>
    /// <remarks>A generation whose key is listed more than once has one turn, as it is at its first
    /// place. An exception, also while the list is read, ends the attempt: the worker logs it, waits and
    /// asks again.</remarks>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The generations, empty when there is nothing to plan.</returns>
    Task<IReadOnlyList<RecurringGeneration>> ListGenerationsAsync(
        CancellationToken cancellationToken
    );
}
