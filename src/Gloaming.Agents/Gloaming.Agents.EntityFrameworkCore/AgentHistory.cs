using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Opens the chat history providers of one operation on a consumer's context.</summary>
/// <remarks>
/// It holds the operation's context and context factory, and no other state. Register it with
/// <see cref="AgentHistoryServiceCollectionExtensions.AddAgentHistory"/>, or
/// construct it where no container builds the context.
/// </remarks>
/// <typeparam name="TContext">The context whose model maps the history snapshots.</typeparam>
/// <param name="database">The caller-owned context that the opened stores read through; a write uses
/// its connection and current transaction.</param>
/// <param name="contexts">
/// Creates the context each write saves its one row in. Its contexts must be set to the same
/// partition as <paramref name="database"/>, so register the factory as scoped. A write refuses a
/// pooled factory.
/// </param>
public sealed class AgentHistory<TContext>(TContext database, IDbContextFactory<TContext> contexts)
    where TContext : DbContext
{
    /// <summary>Opens the provider of one agent in one conversation.</summary>
    /// <remarks>
    /// The keys grant no authority. The caller serializes the turns of one conversation.
    /// </remarks>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="agentKey">
    /// The agent's key, which also names its state in the agent session.
    /// </param>
    /// <param name="reducer">
    /// An optional <see cref="IChatReducer"/> applied to each new snapshot before it is measured.
    /// </param>
    /// <param name="serializerOptions">
    /// Optional serializer options for the messages, copied and frozen; the Microsoft Agent
    /// Framework's defaults when null.
    /// </param>
    /// <param name="maxSnapshotBytes">
    /// The largest UTF-8 byte length of one snapshot's serialized messages, measured after
    /// reduction. A larger snapshot is refused with
    /// <see cref="AgentHistorySnapshotTooLargeException"/> before it is staged. Defaults to 8 MiB.
    /// </param>
    /// <param name="timeProvider">Supplies the time recorded with each snapshot; the system provider
    /// when null.</param>
    /// <returns>The provider, for the agent's options.</returns>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxSnapshotBytes"/> is not positive.
    /// </exception>
    public EfChatHistoryProvider<TContext> Open(
        string partitionKey,
        string conversationKey,
        string agentKey,
        IChatReducer? reducer = null,
        JsonSerializerOptions? serializerOptions = null,
        int maxSnapshotBytes = 8 * 1024 * 1024,
        TimeProvider? timeProvider = null
    ) =>
        new(
            database,
            contexts,
            partitionKey,
            conversationKey,
            agentKey,
            reducer,
            serializerOptions,
            maxSnapshotBytes,
            timeProvider
        );
}
