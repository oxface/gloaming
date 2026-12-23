using System.Collections.ObjectModel;

namespace Gloaming.Messaging;

/// <summary>Who may contribute to a set, how many contributions complete it, and the notices to
/// enqueue. Stored when the set is registered and never changed.</summary>
public sealed class ContributionSetDefinition
{
    /// <summary>Checks the definition and copies the contributors in ordinal order.</summary>
    /// <param name="expected">At least one contributor, ordinally distinct and each admitted by
    /// <see cref="MessagingStorageRules.AdmitKey"/>. The store that registers the set bounds their
    /// number.</param>
    /// <param name="required">How many distinct contributions complete the set, at most the number
    /// expected.</param>
    /// <param name="completion">Enqueued when the required count is reached.</param>
    /// <param name="timeout">The deadline, or null for none.</param>
    /// <exception cref="ArgumentException">A contributor is refused or repeated, the count is out of
    /// range, or two messages share an identity.</exception>
    public ContributionSetDefinition(
        IEnumerable<string> expected,
        int required,
        OutgoingMessage completion,
        ContributionTimeout? timeout
    )
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(completion);

        string[] contributors = expected.ToArray();
        if (contributors.Length == 0)
            throw new ArgumentException("Expect at least one contributor.", nameof(expected));

        foreach (string contributor in contributors)
            MessagingStorageRules.AdmitKey(contributor, nameof(expected));

        if (contributors.Distinct(StringComparer.Ordinal).Count() != contributors.Length)
            throw new ArgumentException(
                "Expected contributors must be ordinally distinct.",
                nameof(expected)
            );

        ArgumentOutOfRangeException.ThrowIfLessThan(required, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(required, contributors.Length);

        if (
            timeout is not null
            && (
                completion.MessageId == timeout.Signal.MessageId
                || completion.MessageId == timeout.Outcome.MessageId
            )
        )
            throw new ArgumentException(
                "Use different delivery identities for the completion notice, timeout signal and timeout outcome.",
                nameof(timeout)
            );

        Array.Sort(contributors, StringComparer.Ordinal);
        Expected = Array.AsReadOnly(contributors);
        Required = required;
        Completion = completion;
        Timeout = timeout;
    }

    /// <summary>The contributors, in ordinal order.</summary>
    public ReadOnlyCollection<string> Expected { get; }

    /// <summary>How many distinct contributions complete the set.</summary>
    public int Required { get; }

    /// <summary>The message enqueued when the required count is reached.</summary>
    public OutgoingMessage Completion { get; }

    /// <summary>The deadline, or null for none.</summary>
    public ContributionTimeout? Timeout { get; }
}
