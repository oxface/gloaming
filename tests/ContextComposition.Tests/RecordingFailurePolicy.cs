using Gloaming.Messaging;

namespace Gloaming.ContextCompositionTests;

internal sealed class RecordingFailurePolicy(NoteHandling handling)
    : IInboxFailurePolicy<TenantInboxDatabase>
{
    public FailureDecision Decide(InboxFailure failure)
    {
        handling.Failures.Add(failure.Exception);
        return new FailureDecision.RetryAfter(TimeSpan.FromSeconds(30), "temporary");
    }
}
