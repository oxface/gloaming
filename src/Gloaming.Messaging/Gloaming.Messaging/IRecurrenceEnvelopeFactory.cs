namespace Gloaming.Messaging;

/// <summary>Creates the message of each occurrence that a recurring schedule stages.</summary>
/// <remarks>
/// <para>
/// <see cref="IRecurringIntents{TStore}.PlanAsync"/> calls it once for every occurrence that the
/// call stages, one after the other, the earliest first. An occurrence that the missed-occurrence
/// policy omits, or that an earlier call staged, gets no call.
/// </para>
/// <para>
/// It must be pure: build the message from the occurrence and from what is fixed for the schedule,
/// such as a route or the ID of a document. Do not read the clock or a database, and cause no
/// effect. The call runs inside the caller's open transaction, while the generation is locked, and
/// after a rollback the same occurrence can be planned again, with the same IDs.
/// </para>
/// <para>
/// One staged occurrence can still be in the future, and its message is stored now and released
/// unchanged. Leave to the receiver what can change until then.
/// </para>
/// <para>
/// Planning keeps no reference to the factory. When planning calls that run at the same time share
/// one, they call it at the same time.
/// </para>
/// </remarks>
public interface IRecurrenceEnvelopeFactory
{
    /// <summary>Creates the message of one occurrence.</summary>
    /// <remarks>An exception from it reaches the caller of
    /// <see cref="IRecurringIntents{TStore}.PlanAsync"/> unchanged. Occurrences that the call
    /// staged before are then already written, so roll the transaction back. Null or another
    /// message ID makes the planning throw <see cref="InvalidOperationException"/>.</remarks>
    /// <param name="occurrence">The occurrence's IDs and the instant at which it is due.</param>
    /// <returns>The complete message, with <see cref="RecurringOccurrence.MessageId"/> as its
    /// message ID.</returns>
    OutgoingMessage Create(RecurringOccurrence occurrence);
}
