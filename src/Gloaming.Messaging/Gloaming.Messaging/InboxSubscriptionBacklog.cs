namespace Gloaming.Messaging;

/// <summary>Counts of one subscription's unfinished inbox work in an
/// <see cref="InboxBacklogSnapshot"/>.</summary>
/// <param name="SubscriptionKey">The subscription.</param>
/// <param name="Waiting">Unprocessed deliveries that are not dead-lettered, available or
/// not.</param>
/// <param name="Overdue">Waiting deliveries that are already available, so that a worker could have
/// taken them. A delivery is available from its intake, and again when the delay after a failure has
/// passed.</param>
/// <param name="DeadLetters">Dead-lettered deliveries, which are not waiting.</param>
/// <param name="OldestWaitingAge">The time since the oldest waiting delivery was received, or null
/// when none is waiting. A negative age, as after the database's clock was set back, reads as
/// zero.</param>
public sealed record InboxSubscriptionBacklog(
    string SubscriptionKey,
    long Waiting,
    long Overdue,
    long DeadLetters,
    TimeSpan? OldestWaitingAge
)
{
    /// <summary>The time since the oldest waiting delivery was received, never negative, or null when
    /// none is waiting.</summary>
    public TimeSpan? OldestWaitingAge
    {
        get;
        init => field = BacklogAge.NotNegative(value);
    } = BacklogAge.NotNegative(OldestWaitingAge);
}
