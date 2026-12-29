namespace Gloaming.Messaging;

/// <summary>How many deliveries of one processing step have each outcome in the caller's
/// transaction.</summary>
/// <remarks>The caller's commit makes all outcomes durable together. An exception means no outcome
/// is known.</remarks>
/// <param name="Processed">Deliveries whose handler's effects and completion are written. A
/// business refusal can also be handled work.</param>
/// <param name="FailuresRecorded">Deliveries whose processing failed and whose failure is written.
/// After a handler or completion failure, the local effects are rolled back to the savepoint and
/// the failure policy's delayed retry or dead letter is written; without a policy the retry follows
/// the configured delay. A delivery whose envelope could not be rebuilt ran no handler and is
/// dead-lettered with <see cref="MessagingFailureCodes.MaterializationFailed"/>.</param>
public sealed record InboxProcessingResult(int Processed, int FailuresRecorded)
{
    /// <summary>All deliveries with an outcome; 0 means that the step found no eligible, unlocked
    /// delivery, and the backlog need not be empty.</summary>
    /// <remarks>The step can have locked more: a cancellation between two handlers leaves the rest,
    /// and a telemetry listener that throws can keep a delivery from its handler. Those stay
    /// eligible and are charged nothing.</remarks>
    public int Outcomes => Processed + FailuresRecorded;
}
