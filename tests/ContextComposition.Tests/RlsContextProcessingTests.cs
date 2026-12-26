using Gloaming.Messaging;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The PostgreSQL inbox processor on a tenant (UseRls) context. EF begins the step's transaction,
// so UseRls sets the operation's tenant before the processor reads a delivery, and the setting has
// to survive the step's own savepoint. The policies are the ones ApplyAsync deploys from the
// context's model, and the login holds the processor grants of docs/inbox-recovery.md.
public sealed class RlsContextProcessingTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProcessingStep_UnderUseRls_CompletesOnlyItsTenantsDelivery()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        Assert.Equal(InboxProcessingResult.Processed, await inbox.ProcessNextAsync("alpha", Token));
        Assert.Equal(InboxProcessingResult.NoWork, await inbox.ProcessNextAsync("alpha", Token));

        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha"], await inbox.TenantsAsync("note", Token));
        Assert.Equal(["alpha"], await inbox.TenantsAsync("outbox", Token));
    }

    // The loop of the store README's "Tenancy and row security" section, one tenant after the other.
    [Fact]
    public async Task Deliveries_OfTwoTenantsInALoopUnderUseRls_AreProcessedOnlyUnderTheirOwnTenant()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        Assert.Equal(
            [InboxProcessingResult.Processed, InboxProcessingResult.NoWork],
            await inbox.ProcessUntilNoWorkAsync("alpha", Token)
        );
        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );

        Assert.Equal(
            [InboxProcessingResult.Processed, InboxProcessingResult.NoWork],
            await inbox.ProcessUntilNoWorkAsync("beta", Token)
        );
        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", true, 0, 1)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha", "beta"], await inbox.TenantsAsync("note", Token));
        Assert.Equal(["alpha", "beta"], await inbox.TenantsAsync("outbox", Token));
    }

    [Fact]
    public async Task StagedRow_OfADeliveryThatFailsInTheLoopUnderUseRls_IsNotStored()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);
        await inbox.AddDeliveryAsync("alpha", Token);
        inbox.Handling.NextUnsavedFailure = new IOException("failed with its note staged");

        Assert.Equal(
            [
                InboxProcessingResult.FailureRecorded,
                InboxProcessingResult.Processed,
                InboxProcessingResult.NoWork,
            ],
            await inbox.ProcessUntilNoWorkAsync("alpha", Token)
        );

        bool[] stored = await inbox.NoteDeliveriesProcessedAsync(Token);
        Assert.Equal([true], stored);
    }

    [Fact]
    public async Task HandlerFailure_UnderUseRls_RollsBackItsWritesAndIsRecordedForItsTenant()
    {
        var failure = new IOException("handler failed after its writes");
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token, failure);

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await inbox.ProcessNextAsync("alpha", Token)
        );
        Assert.Equal(InboxProcessingResult.NoWork, await inbox.ProcessNextAsync("alpha", Token));

        Assert.Same(failure, Assert.Single(inbox.Handling.Failures));
        Assert.Equal(
            [new("alpha", false, 1, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Empty(await inbox.TenantsAsync("note", Token));
        Assert.Empty(await inbox.TenantsAsync("outbox", Token));
    }

    [Fact]
    public async Task ProcessingStep_UnderUseRlsWithoutATenant_IsRejectedAndLeavesEveryDelivery()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            inbox.ProcessNextAsync(tenant: null, Token)
        );

        Assert.Equal(
            [new("alpha", false, 0, 0), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
    }
}
