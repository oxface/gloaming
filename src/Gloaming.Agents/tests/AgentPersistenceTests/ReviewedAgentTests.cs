using ReviewedAgentConsumer;

namespace AgentPersistenceTests;

public sealed class ReviewedAgentTests
{
    [Fact]
    public Task ReconstructedReview_PreservesSelectedHistoryAndTerminalDecisions() =>
        ReviewedAgentJourney.ReviewAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task ProviderFailure_PropagatesWithoutSuccessfulReview() =>
        ReviewedAgentJourney.FailureAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task Cancellation_StopsNativeProviderWork() =>
        ReviewedAgentJourney.CancellationAsync(TestContext.Current.CancellationToken);
}
