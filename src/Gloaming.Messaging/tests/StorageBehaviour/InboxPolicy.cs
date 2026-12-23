namespace Gloaming.Messaging.StorageBehaviour;

// Decides each inbox failure with a function, or dead-letters every one under a code.
public sealed class InboxPolicy<TStore>(Func<InboxFailure, InboxFailureDecision> decide)
    : IInboxFailurePolicy<TStore>
{
    public InboxPolicy(string deadLetterCode)
        : this(_ => new InboxFailureDecision.DeadLetter(deadLetterCode)) { }

    public InboxFailureDecision Decide(InboxFailure failure) => decide(failure);
}
