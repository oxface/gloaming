namespace Gloaming.Messaging.TestSupport;

// The envelope factory of a recurring plan written as a lambda, for a plan that one test needs.
public sealed class EnvelopeFactory(Func<RecurringOccurrence, OutgoingMessage> create)
    : IRecurrenceEnvelopeFactory
{
    public OutgoingMessage Create(RecurringOccurrence occurrence) => create(occurrence);
}
