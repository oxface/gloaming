using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Opens the conversation transcripts of one operation on a consumer's context.</summary>
/// <remarks>
/// It holds the operation's context and context factory, and no other state. Register it with
/// <see cref="ConversationTranscriptServiceCollectionExtensions.AddConversationTranscript"/>, or
/// construct it where no container builds the context.
/// </remarks>
/// <typeparam name="TContext">The context whose model maps the transcript.</typeparam>
/// <param name="database">The caller-owned context that the opened stores read through; a write uses
/// its connection and current transaction.</param>
/// <param name="contexts">
/// Creates the context each write saves its one row in. Its contexts must be set to the same
/// partition as <paramref name="database"/>, so register the factory as scoped. A write refuses a
/// pooled factory.
/// </param>
public sealed class ConversationTranscripts<TContext>(
    TContext database,
    IDbContextFactory<TContext> contexts
)
    where TContext : DbContext
{
    /// <summary>Opens the transcript of one conversation in one partition.</summary>
    /// <remarks>
    /// The keys grant no authority. The caller serializes the writes to one conversation.
    /// </remarks>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="maxPayloadBytes">
    /// The largest UTF-8 byte length of one entry's JSON text. An append with a larger payload is
    /// refused with <see cref="JsonException"/> before it queries or saves anything. Defaults to
    /// 1 MiB.
    /// </param>
    /// <returns>The transcript, to append to and read.</returns>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxPayloadBytes"/> is not positive.
    /// </exception>
    public EfConversationTranscript<TContext> Open(
        string partitionKey,
        string conversationKey,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    ) => new(database, contexts, partitionKey, conversationKey, maxPayloadBytes);
}
