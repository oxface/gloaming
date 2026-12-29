namespace Gloaming.Messaging.Tests;

// The store option rules without a database. Each database store calls them, and its suite
// proves once that it applies them before touching storage.
public sealed class StorageRulesTests
{
    [Fact]
    public void DispatchOptions_LeftUnset_LeaseForThirtySecondsRetryAfterFiveAndSelectEveryRoute()
    {
        var options = new OutboxDispatchOptions();

        MessagingStorageRules.AdmitDispatchOptions(options);
        Assert.Equal(TimeSpan.FromSeconds(30), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), options.RetryDelay);
        Assert.IsType<OutboxRoutes.Every>(options.Routes);
    }

    [Fact]
    public void DispatchOptions_WithAnInvalidValue_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>("options", () =>
            MessagingStorageRules.AdmitDispatchOptions(new() { LeaseDuration = TimeSpan.Zero })
        );
        Assert.Throws<ArgumentOutOfRangeException>("options", () =>
            MessagingStorageRules.AdmitDispatchOptions(
                new() { RetryDelay = TimeSpan.FromSeconds(-1) }
            )
        );
        Assert.Throws<ArgumentException>("options", () =>
            MessagingStorageRules.AdmitDispatchOptions(new() { Routes = null! })
        );
        Assert.Throws<ArgumentException>("options", () =>
            MessagingStorageRules.AdmitDispatchOptions(new() { Routes = new UnknownRoutes() })
        );
    }

    [Fact]
    public void Lease_AtOrAboveTheLongest_IsAdmittedOnlyUpToIt()
    {
        var longest = TimeSpan.FromDays(30);

        MessagingStorageRules.AdmitDispatchOptions(new() { LeaseDuration = longest });
        Assert.Throws<ArgumentOutOfRangeException>("options", () =>
            MessagingStorageRules.AdmitDispatchOptions(
                new() { LeaseDuration = longest + TimeSpan.FromTicks(1) }
            )
        );
    }

    // A list that came out empty by mistake must not claim every route. KeyRuleTests has the keys
    // that the text rule refuses.
    [Fact]
    public void RouteSelection_WithoutAKeyOrWithANullKey_IsRejected()
    {
        Assert.Throws<ArgumentNullException>("routeKeys", () => new OutboxRoutes.Only(null!));
        Assert.Throws<ArgumentException>("routeKeys", () => new OutboxRoutes.Only([]));
        Assert.Throws<ArgumentException>("routeKeys", () =>
            new OutboxRoutes.Only(["billing.invoiced", null!])
        );
    }

    [Fact]
    public void RouteSelection_WhoseListChangesLater_KeepsItsKeys()
    {
        List<string> keys = ["billing.invoiced", "billing.refunded"];
        var selection = new OutboxRoutes.Only(keys);

        keys.Clear();

        Assert.Equal(["billing.invoiced", "billing.refunded"], selection.RouteKeys);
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

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void DispatchBatchSize_AtOrOutsideTheLimits_IsAdmittedOnlyFromOneThroughOneThousand(
        int batchSize,
        bool admitted
    )
    {
        var failure = Record.Exception(() =>
            MessagingStorageRules.AdmitDispatchBatchSize(batchSize)
        );
        Assert.Equal(admitted, failure is null);
        if (!admitted)
            Assert.IsType<ArgumentOutOfRangeException>(failure);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void ProcessingBatchSize_AtOrOutsideTheLimits_IsAdmittedOnlyFromOneThroughOneHundred(
        int batchSize,
        bool admitted
    )
    {
        var failure = Record.Exception(() =>
            MessagingStorageRules.AdmitProcessingBatchSize(batchSize)
        );
        Assert.Equal(admitted, failure is null);
        if (!admitted)
            Assert.IsType<ArgumentOutOfRangeException>(failure);
    }

    // What another assembly can write although the constructor without arguments is closed to it.
    private sealed record UnknownRoutes() : OutboxRoutes(new Every());
}
