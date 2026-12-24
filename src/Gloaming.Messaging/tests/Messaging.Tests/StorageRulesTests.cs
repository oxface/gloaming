namespace Gloaming.Messaging.Tests;

// The store option rules without a database. Each database store calls them, and its suite
// proves once that it applies them before touching storage.
public sealed class StorageRulesTests
{
    [Fact]
    public void DispatchOptions_LeftUnset_LeaseForThirtySecondsRetryAfterFiveAndSelectEveryRoute()
    {
        var options = MessagingStorageRules.AdmitDispatchOptions(new());

        Assert.Equal(TimeSpan.FromSeconds(30), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), options.RetryDelay);
        Assert.Null(options.RouteKeys);
    }

    [Fact]
    public void DispatchOptions_OnAdmission_RejectInvalidValuesAndCopyTheRouteSelection()
    {
        List<string> routes = ["billing.invoiced"];
        var admitted = MessagingStorageRules.AdmitDispatchOptions(
            new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                RouteKeys = routes,
            }
        );
        routes.Add("billing.refunded");
        Assert.Equal(["billing.invoiced"], admitted.RouteKeys!);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new() { LeaseDuration = TimeSpan.Zero, RetryDelay = TimeSpan.Zero }
            )
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(1),
                    RetryDelay = TimeSpan.FromSeconds(-1),
                }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(1),
                    RetryDelay = TimeSpan.Zero,
                    RouteKeys = [],
                }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(1),
                    RetryDelay = TimeSpan.Zero,
                    RouteKeys = [" "],
                }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            MessagingStorageRules.AdmitDispatchOptions(
                new()
                {
                    LeaseDuration = TimeSpan.FromSeconds(1),
                    RetryDelay = TimeSpan.Zero,
                    RouteKeys = [null!],
                }
            )
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("in\0box")]
    public void TableIdentity_WithANullBlankOrNulName_IsRejected(string? name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new StorageTable(name!, "inbox"));
        Assert.ThrowsAny<ArgumentException>(() => new StorageTable("fixed", name!));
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
