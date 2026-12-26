namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class ScenarioPolicy(FailureScenario scenario) : IInboxFailurePolicy<InboxConsumer>
{
    public FailureDecision Decide(InboxFailure failure) => scenario.Decide(failure);
}
