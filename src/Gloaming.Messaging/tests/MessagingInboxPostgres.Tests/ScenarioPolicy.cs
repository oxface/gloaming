namespace Gloaming.Messaging.InboxPostgres.Tests;

public sealed class ScenarioPolicy(FailureScenario scenario) : IInboxFailurePolicy<InboxConsumer>
{
    public FailureDecision Decide(InboxFailure failure) => scenario.Decide(failure);
}
