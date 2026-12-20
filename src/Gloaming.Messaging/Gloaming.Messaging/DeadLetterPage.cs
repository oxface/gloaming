namespace Gloaming.Messaging;

/// <summary>One page of dead letters that <see cref="DeadLetterPageRequest.Page{TItem}"/> cut from
/// the rows a store read.</summary>
/// <typeparam name="TItem">The store's dead-letter item.</typeparam>
/// <param name="Items">At most the requested page size, in dead-letter time then message id
/// order.</param>
/// <param name="NextCursor">The continuation after the last item, or null when no further row was
/// read.</param>
public sealed record DeadLetterPage<TItem>(IReadOnlyList<TItem> Items, string? NextCursor)
    where TItem : IDeadLetter;
