namespace Gloaming.Messaging;

/// <summary>A batch ended, and the outcome of at least one of its messages was not
/// confirmed.</summary>
/// <remarks>
/// <see cref="CompletionFailures"/> and <see cref="AccountingFailures"/> name each such message and
/// mean what the same exceptions mean for a single dispatch: the write may have committed, so inspect
/// fresh storage. <see cref="Confirmed"/> counts the messages whose outcome is durable. A message
/// whose publication the caller's cancellation prevented or interrupted, or a telemetry listener's
/// exception prevented, is in none of the three, and its claim expires with its lease.
/// The <see cref="Exception.InnerException"/> is the first completion error, or the first
/// accounting error when every completion is confirmed.
/// </remarks>
public sealed class OutboxBatchNotConfirmedException : Exception
{
    /// <summary>Reports a batch of which not every outcome was confirmed.</summary>
    /// <param name="confirmed">The messages whose outcome is durable.</param>
    /// <param name="completionFailures">One exception for each accepted message whose completion was
    /// not confirmed.</param>
    /// <param name="accountingFailures">One exception for each failed message whose failure record was
    /// not confirmed.</param>
    public OutboxBatchNotConfirmedException(
        OutboxBatchResult confirmed,
        IReadOnlyList<OutboxCompletionException> completionFailures,
        IReadOnlyList<OutboxFailureAccountingException> accountingFailures
    )
        : base(
            "The outcome of at least one message of an outbox batch was not confirmed.",
            completionFailures.Count > 0 ? completionFailures[0].InnerException
                : accountingFailures.Count > 0 ? accountingFailures[0].AccountingFailure
                : null
        )
    {
        Confirmed = confirmed;
        CompletionFailures = [.. completionFailures];
        AccountingFailures = [.. accountingFailures];
    }

    /// <summary>The messages of the batch whose outcome is durable.</summary>
    public OutboxBatchResult Confirmed { get; }

    /// <summary>The messages that the publisher accepted and whose completion was not
    /// confirmed.</summary>
    public IReadOnlyList<OutboxCompletionException> CompletionFailures { get; }

    /// <summary>The messages whose publication or envelope rebuild failed and whose failure record was
    /// not confirmed.</summary>
    /// <remarks>Where <see cref="OutboxFailureAccountingException.RetainedEnvelopeUnreadable"/> is
    /// true, its text can quote a fragment of a stored value; the text of this exception leaves that
    /// error out.</remarks>
    public IReadOnlyList<OutboxFailureAccountingException> AccountingFailures { get; }

    /// <summary>Describes this exception and names each unconfirmed message with its errors, so a log
    /// keeps them.</summary>
    /// <returns>The base description followed by one line for each unconfirmed message. The error of an
    /// unreadable envelope appears by its type alone.</returns>
    public override string ToString()
    {
        List<string> lines = [base.ToString()];
        foreach (var failure in CompletionFailures)
            lines.Add(
                $"Completion not confirmed: {failure.MessageId}, "
                    + Describe(failure.InnerException!)
            );

        foreach (var failure in AccountingFailures)
        {
            string cause = failure.RetainedEnvelopeUnreadable
                ? failure.PublicationFailure.GetType().ToString()
                : Describe(failure.PublicationFailure);
            lines.Add(
                $"Failure record not confirmed: {failure.MessageId}, failed with {cause}, not recorded because of {Describe(failure.AccountingFailure)}"
            );
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string Describe(Exception failure) => $"{failure.GetType()}: {failure.Message}";
}
