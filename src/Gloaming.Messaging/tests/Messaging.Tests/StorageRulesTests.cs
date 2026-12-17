namespace Gloaming.Messaging.Tests;

// The store option rules without a database: each database package's dispatcher, processor and
// retention suites prove the same rules through its own store.
public sealed class StorageRulesTests
{
    [Fact]
    public void DispatchOptionsAreCheckedAndTheirRouteSelectionCopied()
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
    public void ProcessingOptionsNeedANonnegativeRetryDelay()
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
    public void RetentionBatchesHoldOneThroughOneThousandRows(int batchSize, bool admitted)
    {
        var failure = Record.Exception(() =>
            MessagingStorageRules.AdmitRetentionBatchSize(batchSize)
        );
        Assert.Equal(admitted, failure is null);
        if (!admitted)
            Assert.IsType<ArgumentOutOfRangeException>(failure);
    }
}
