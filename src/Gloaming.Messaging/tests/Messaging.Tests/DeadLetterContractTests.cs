namespace Gloaming.Messaging.Tests;

public sealed class DeadLetterContractTests
{
    [Fact]
    public void OutboxDeadLetter_PublicProperties_OmitPayloadTenantTraceCorrelationAndLeaseToken()
    {
        var names = typeof(OutboxDeadLetter).GetProperties().Select(property => property.Name);
        Assert.Empty(
            names.Intersect([
                "Payload",
                "TenantKey",
                "TraceParent",
                "TraceState",
                "CorrelationId",
                "CausationId",
                "LeaseToken",
                "Exception",
            ])
        );
    }
}
