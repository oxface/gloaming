namespace Gloaming.Messaging;

/// <summary>Failure codes that inbox processing and outbox dispatch record without a consumer decision.</summary>
/// <remarks>
/// They share the failure-code column with codes returned by consumer failure policies. A policy
/// should return one of these codes only for the condition it names, so that dead-letter queries
/// filtering by code stay unambiguous.
/// </remarks>
public static class MessagingFailureCodes
{
    /// <summary>A stored inbox or outbox row no longer forms an envelope.</summary>
    /// <remarks>Both roles dead-letter such a row with this code, without consulting a failure
    /// policy.</remarks>
    public const string MaterializationFailed = "materialization-failed";

    /// <summary>Inbox handling failed in the handler or its completion, and no inbox failure policy
    /// is registered for the store.</summary>
    public const string ProcessingFailed = "processing-failed";

    /// <summary>Outbox publication failed and no outbox failure policy is registered for the
    /// store.</summary>
    public const string PublicationFailed = "publication-failed";
}
