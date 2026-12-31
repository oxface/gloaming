using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Opens the workflow checkpoint stores of one operation on a consumer's context.</summary>
/// <remarks>
/// It holds the operation's context and context factory, and no other state. Register it with
/// <see cref="AgentCheckpointsServiceCollectionExtensions.AddAgentCheckpoints"/>, or
/// construct it where no container builds the context.
/// </remarks>
/// <typeparam name="TContext">The context whose model maps the checkpoints.</typeparam>
/// <param name="database">The caller-owned context that the opened stores read through; a write uses
/// its connection and current transaction.</param>
/// <param name="contexts">
/// Creates the context each write saves its one row in. Its contexts must be set to the same
/// partition as <paramref name="database"/>, so register the factory as scoped. A write refuses a
/// pooled factory.
/// </param>
public sealed class AgentCheckpoints<TContext>(
    TContext database,
    IDbContextFactory<TContext> contexts
)
    where TContext : DbContext
{
    /// <summary>Opens the checkpoint store of one conversation for one operation.</summary>
    /// <remarks>
    /// The keys grant no authority. MAF's store interface takes no cancellation token, so the store
    /// holds the operation's.
    /// </remarks>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="maxCheckpointBytes">
    /// The largest UTF-8 byte length of one checkpoint's JSON text. A larger checkpoint is
    /// refused with <see cref="AgentCheckpointTooLargeException"/> before it is staged.
    /// Defaults to 8 MiB.
    /// </param>
    /// <param name="timeProvider">Supplies the time recorded with each checkpoint; the system
    /// provider when null.</param>
    /// <param name="cancellationToken">Cancels this operation's store calls.</param>
    /// <returns>The store, for this operation only.</returns>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxCheckpointBytes"/> is not positive.
    /// </exception>
    public EfCheckpointStore<TContext> Open(
        string partitionKey,
        string conversationKey,
        int maxCheckpointBytes = 8 * 1024 * 1024,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    ) =>
        new(
            database,
            contexts,
            partitionKey,
            conversationKey,
            maxCheckpointBytes,
            timeProvider,
            cancellationToken
        );
}
