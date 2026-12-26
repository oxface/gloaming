using Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

internal sealed class TestClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = FixtureHistories.FirstChangeAt;

    public override DateTimeOffset GetUtcNow() => Now;
}
