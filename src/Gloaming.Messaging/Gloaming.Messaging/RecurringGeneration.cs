namespace Gloaming.Messaging;

/// <summary>A registered generation of a recurring schedule, with what planning it needs.</summary>
/// <remarks>An <see cref="IRecurringGenerationSource{TStore}"/> lists it for a worker, which passes its
/// members to <see cref="IRecurringIntents{TStore}.PlanAsync"/>. Creating one doesn't register the
/// generation.</remarks>
public sealed class RecurringGeneration
{
    /// <summary>Describes a generation without contacting a database.</summary>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="calendar">The calendar the generation was registered with.</param>
    /// <param name="missed">The policy the generation was registered with.</param>
    /// <param name="envelopeFactory">Creates the message of each occurrence that planning
    /// stages.</param>
    public RecurringGeneration(
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        IRecurrenceEnvelopeFactory envelopeFactory
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(missed);
        ArgumentNullException.ThrowIfNull(envelopeFactory);

        Key = key;
        Calendar = calendar;
        Missed = missed;
        EnvelopeFactory = envelopeFactory;
    }

    /// <summary>The generation's complete identity.</summary>
    public RecurringIntentKey Key { get; }

    /// <summary>The calendar the generation was registered with.</summary>
    public IRecurrenceCalendar Calendar { get; }

    /// <summary>The policy the generation was registered with.</summary>
    public MissedOccurrences Missed { get; }

    /// <summary>Creates the message of each occurrence that planning stages.</summary>
    public IRecurrenceEnvelopeFactory EnvelopeFactory { get; }
}
