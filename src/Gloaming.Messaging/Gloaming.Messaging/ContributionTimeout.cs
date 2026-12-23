namespace Gloaming.Messaging;

/// <summary>A contribution set's deadline: the signal to release at the due instant and the outcome
/// to enqueue if the set times out.</summary>
public sealed class ContributionTimeout
{
    /// <summary>Checks the instant and that the two messages have different identities.</summary>
    /// <param name="dueAt">The first instant the set can time out, in UTC at whole
    /// microseconds.</param>
    /// <param name="signal">Staged as a due intent when the set is registered. Its receiver calls
    /// <see cref="IContributionSets{TStore}.TimeoutAsync"/>.</param>
    /// <param name="outcome">Enqueued only if the set times out.</param>
    /// <exception cref="ArgumentException">The instant has an offset or a fraction of a microsecond,
    /// or the messages share an identity.</exception>
    public ContributionTimeout(
        DateTimeOffset dueAt,
        OutgoingMessage signal,
        OutgoingMessage outcome
    )
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(outcome);
        MessagingStorageRules.AdmitInstant(dueAt, nameof(dueAt));
        if (signal.MessageId == outcome.MessageId)
            throw new ArgumentException(
                "Use different delivery identities for the timeout signal and outcome.",
                nameof(outcome)
            );

        DueAt = dueAt;
        Signal = signal;
        Outcome = outcome;
    }

    /// <summary>The first instant the set can time out.</summary>
    public DateTimeOffset DueAt { get; }

    /// <summary>The message released at the due instant.</summary>
    public OutgoingMessage Signal { get; }

    /// <summary>The message enqueued if the set times out.</summary>
    public OutgoingMessage Outcome { get; }
}
