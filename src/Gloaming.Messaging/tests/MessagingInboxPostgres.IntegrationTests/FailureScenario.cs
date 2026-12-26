namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

// The failure policy a test supplies: retries twice, then dead-letters, unless replaced.
public sealed class FailureScenario
{
    public Func<InboxFailure, FailureDecision> Decide { get; set; } =
        failure =>
            failure.FailuresSinceRedrive < 2
                ? new FailureDecision.RetryAfter(TimeSpan.FromSeconds(10), "temporary")
                : new FailureDecision.DeadLetter("review");
}
