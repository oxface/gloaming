namespace Gloaming.Messaging.StorageBehaviour;

// Decides each outbox failure with a function, or dead-letters every one under a code.
public sealed class OutboxPolicy<TStore>(Func<OutboxFailure, FailureDecision> decide)
    : IOutboxFailurePolicy<TStore>
{
    public OutboxPolicy(string deadLetterCode)
        : this(_ => new FailureDecision.DeadLetter(deadLetterCode)) { }

    public FailureDecision Decide(OutboxFailure failure) => decide(failure);
}
