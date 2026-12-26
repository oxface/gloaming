namespace Gloaming.Messaging;

/// <summary>How a <see cref="MessagingAttempt"/> finished when it was neither cancelled nor failed.</summary>
internal enum MessagingCompletion
{
    /// <summary>A dispatch published the message and recorded it as dispatched. Result <c>published</c>.</summary>
    Published = 1,

    /// <summary>
    /// A dispatch published the message but no longer held its claim, so another dispatcher may
    /// publish it again. Result <c>claim_lost</c>, with an error span status.
    /// </summary>
    ClaimLost = 2,

    /// <summary>Processing handled the message and wrote its completion in the caller's
    /// transaction. Result <c>processed</c>.</summary>
    Processed = 3,
}
