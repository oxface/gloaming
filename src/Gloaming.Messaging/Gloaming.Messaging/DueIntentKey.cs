namespace Gloaming.Messaging;

/// <summary>The complete identity of one due intent: the consumer's scope, schedule and
/// occurrence.</summary>
/// <remarks>None of them grants authority.</remarks>
public sealed record DueIntentKey
{
    /// <summary>Checks the identity without contacting a database.</summary>
    /// <param name="scopeKey">The scope one release call selects by, ordinal and independent of the
    /// envelope's tenant.</param>
    /// <param name="scheduleId">The consumer's schedule.</param>
    /// <param name="occurrenceId">The occurrence, never reused. A rescheduled message is another
    /// occurrence.</param>
    /// <exception cref="ArgumentException"><paramref name="scopeKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses, or an identity is empty.</exception>
    public DueIntentKey(string scopeKey, Guid scheduleId, Guid occurrenceId)
    {
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(scheduleId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(occurrenceId, Guid.Empty);

        ScopeKey = scopeKey;
        ScheduleId = scheduleId;
        OccurrenceId = occurrenceId;
    }

    /// <summary>The scope one release call selects by.</summary>
    public string ScopeKey { get; }

    /// <summary>The consumer's schedule.</summary>
    public Guid ScheduleId { get; }

    /// <summary>The occurrence within the schedule.</summary>
    public Guid OccurrenceId { get; }
}
