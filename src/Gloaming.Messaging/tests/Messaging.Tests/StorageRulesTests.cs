namespace Gloaming.Messaging.Tests;

// The store option rules without a database. Each database store calls them, and its suite
// proves once that it applies them before touching storage.
public sealed class StorageRulesTests
{
    [Fact]
    public void DispatchOptions_OnAdmission_RejectInvalidValuesAndCopyTheRouteSelection()
    {
        List<string> routes = ["billing.invoiced"];
        var admitted = MessagingStorageRules.AdmitDispatchOptions(
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero) { RouteKeys = routes }
        );
        routes.Add("billing.refunded");
        Assert.Equal(["billing.invoiced"], admitted.RouteKeys!);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(new(TimeSpan.Zero, TimeSpan.Zero))
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(-1))
            )
        );
        Assert.Throws<ArgumentException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new(TimeSpan.FromSeconds(1), TimeSpan.Zero) { RouteKeys = [] }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new(TimeSpan.FromSeconds(1), TimeSpan.Zero) { RouteKeys = [" "] }
            )
        );
    }

    [Fact]
    public void RetryDelay_InProcessingOptions_IsAdmittedOnlyIfNotNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MessagingStorageRules.AdmitProcessingOptions(new(TimeSpan.FromTicks(-1)))
        );
        MessagingStorageRules.AdmitProcessingOptions(new(TimeSpan.Zero));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void RetentionBatchSize_AtOrOutsideTheLimits_IsAdmittedOnlyFromOneThroughOneThousand(
        int batchSize,
        bool admitted
    )
    {
        var failure = Record.Exception(() =>
            MessagingStorageRules.AdmitRetentionBatchSize(batchSize)
        );
        Assert.Equal(admitted, failure is null);
        if (!admitted)
            Assert.IsType<ArgumentOutOfRangeException>(failure);
    }
}
