namespace Gloaming.Messaging.StorageBehaviour;

// Decides each outbox failure with a function, or dead-letters every one under a code.
public sealed class OutboxPolicy<TStore>(Func<OutboxFailure, OutboxFailureDecision> decide)
    : IOutboxFailurePolicy<TStore>
{
    public OutboxPolicy(string deadLetterCode)
        : this(_ => new OutboxFailureDecision.DeadLetter(deadLetterCode)) { }

    public OutboxFailureDecision Decide(OutboxFailure failure) => decide(failure);
}
