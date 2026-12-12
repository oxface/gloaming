using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Subscription-specific consumer classification and retry/stop policy.</summary>
/// <remarks>Decide synchronously without I/O or business mutation. Invalid decisions/errors abort accounting.</remarks>
public interface IInboxFailurePolicy<TDbContext>
    where TDbContext : DbContext
{
    /// <summary>Select retry eligibility or dead-letter state after local work has rolled back.</summary>
    InboxFailureDecision Decide(InboxFailure failure);

    /// <summary>Select retry or dead-letter state when no delivery can be built from the retained row.</summary>
    /// <remarks>The default stops automatic processing with <see cref="MessagingFailureCodes.MaterializationFailed"/>.</remarks>
    InboxFailureDecision DecideMaterializationFailure(InboxMaterializationFailure failure) =>
        new InboxFailureDecision.DeadLetter(MessagingFailureCodes.MaterializationFailed);
}
