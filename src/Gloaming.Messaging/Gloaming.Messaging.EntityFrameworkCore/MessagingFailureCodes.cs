namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Failure codes that inbox processing and outbox dispatch record without a consumer decision.</summary>
/// <remarks>
/// They share the failure-code column with codes returned by consumer failure policies. A policy
/// should return one of these codes only for the condition it names, so that dead-letter queries
/// filtering by code stay unambiguous.
/// </remarks>
public static class MessagingFailureCodes
{
    /// <summary>
    /// A retained inbox or outbox envelope could not be rebuilt under current admission. Both
    /// dead-letter such a row with this fixed code; no failure policy is consulted.
    /// </summary>
    public const string MaterializationFailed = "materialization-failed";

    /// <summary>
    /// Inbox handling failed in the handler, its save or completion, and no failure policy is
    /// registered for the subscription.
    /// </summary>
    public const string ProcessingFailed = "processing-failed";

    /// <summary>Outbox publication failed and no failure policy is registered.</summary>
    public const string PublicationFailed = "publication-failed";
}
