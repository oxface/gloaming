namespace Gloaming.Messaging;

/// <summary>A detached live page of dead-letter metadata.</summary>
/// <remarks><see cref="StorageAuthoring.DeadLetterPageRequest.Page{TItem}"/> cuts it from the rows
/// a store read.</remarks>
/// <typeparam name="TItem"><see cref="InboxDeadLetter"/> or
/// <see cref="OutboxDeadLetter"/>.</typeparam>
/// <param name="Items">At most the requested page size, in dead-letter time then message id
/// order.</param>
/// <param name="NextCursor">The continuation after the last item, or null when no further row was
/// read.</param>
public sealed record DeadLetterPage<TItem>(IReadOnlyList<TItem> Items, string? NextCursor)
    where TItem : IDeadLetter;
