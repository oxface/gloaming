namespace Gloaming.Messaging.StorageBehaviour;

// Decides each inbox failure with a function, or dead-letters every one under a code.
public sealed class InboxPolicy<TStore>(Func<InboxFailure, FailureDecision> decide)
    : IInboxFailurePolicy<TStore>
{
    public InboxPolicy(string deadLetterCode)
        : this(_ => new FailureDecision.DeadLetter(deadLetterCode)) { }

    public FailureDecision Decide(InboxFailure failure) => decide(failure);
}
