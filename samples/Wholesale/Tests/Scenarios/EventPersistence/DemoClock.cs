namespace Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;

internal sealed class DemoClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = FixtureHistories.OpenedAt;

    public override DateTimeOffset GetUtcNow() => Now;
}
