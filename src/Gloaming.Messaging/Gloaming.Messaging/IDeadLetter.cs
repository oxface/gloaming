namespace Gloaming.Messaging;

/// <summary>The keyset position every dead letter has: dead-letter pages are ordered by
/// <see cref="DeadLetteredAt"/>, then <see cref="MessageId"/>.</summary>
/// <remarks><see cref="InboxDeadLetter"/> and <see cref="OutboxDeadLetter"/> implement it, so
/// <see cref="StorageAuthoring.DeadLetterPageRequest.Page{TItem}"/> reads the position of a page's
/// last item itself.</remarks>
public interface IDeadLetter
{
    /// <summary>The database time automatic processing stopped.</summary>
    DateTimeOffset DeadLetteredAt { get; }

    /// <summary>The message's identity.</summary>
    Guid MessageId { get; }
}
