using System.Security.Cryptography;
using System.Text;

namespace Gloaming.Messaging;

/// <summary>The complete identity of one recurring generation: the consumer's scope, schedule and
/// generation.</summary>
/// <remarks>None of them grants authority.</remarks>
public sealed record RecurringIntentKey
{
    /// <summary>Checks the identity without contacting a database.</summary>
    /// <param name="scopeKey">The scope its occurrences are released by, ordinal and independent of
    /// the envelope's tenant.</param>
    /// <param name="scheduleId">The consumer's schedule.</param>
    /// <param name="generationId">The generation, never reused. A changed calendar is another
    /// generation.</param>
    /// <exception cref="ArgumentException"><paramref name="scopeKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scheduleId"/> or
    /// <paramref name="generationId"/> is empty.</exception>
    public RecurringIntentKey(string scopeKey, Guid scheduleId, Guid generationId)
    {
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(scheduleId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(generationId, Guid.Empty);

        ScopeKey = scopeKey;
        ScheduleId = scheduleId;
        GenerationId = generationId;
    }

    /// <summary>The scope its occurrences are released by.</summary>
    public string ScopeKey { get; }

    /// <summary>The consumer's schedule.</summary>
    public Guid ScheduleId { get; }

    /// <summary>The generation within the schedule.</summary>
    public Guid GenerationId { get; }

    // The due intents' schedule, which holds this generation's occurrences and no others.
    internal Guid Schedule => Identity("finite-schedule");

    internal RecurringOccurrence Occurrence(DateTimeOffset dueAt) =>
        new(Identity("delivery", dueAt), Identity("occurrence", dueAt), dueAt);

    private Guid Identity(string purpose, DateTimeOffset? nominal = null)
    {
        // Length framing avoids scope/delimiter ambiguity. Hex GUIDs and invariant ticks
        // are stored protocol v1; never replace this with a process hash or random ID.
        string text = FormattableString.Invariant(
            $"gloaming.recurrence.v1|{Encoding.UTF8.GetByteCount(ScopeKey)}:{ScopeKey}|{ScheduleId:N}|{GenerationId:N}|{purpose}|{nominal?.Ticks}"
        );
        return new Guid(
            SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16),
            bigEndian: true
        );
    }
}
