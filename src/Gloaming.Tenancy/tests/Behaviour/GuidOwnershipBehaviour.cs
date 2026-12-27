using Gloaming.Tests.Infrastructure;
using GuidOwnershipConsumer;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Behaviour;

// The Guid ownership consumer on each database; each database suite derives it once.
public abstract class GuidOwnershipBehaviour(TestDatabase provider)
{
    private static readonly Guid Alpha = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Beta = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid AlphaRow = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid BetaRow = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task SharedModel_AcrossTwoWorkspaces_FiltersEachContextAndComposesFilters()
    {
        DbContextOptions options = await SeedAsync();
        await using var alpha = new GuidConsumerContext(options, Alpha);
        await using var beta = new GuidConsumerContext(options, Beta);
        Assert.Same(alpha.Model, beta.Model);
        Task<string[]> alphaRead = alpha.Accounts.Select(row => row.Label).ToArrayAsync(Token);
        Task<string[]> betaRead = beta.Accounts.Select(row => row.Label).ToArrayAsync(Token);
        await Task.WhenAll(alphaRead, betaRead);
        Assert.Equal(["alpha"], await alphaRead);
        Assert.Equal(["beta"], await betaRead);
        Assert.Equal(
            ["alpha", "archived-alpha"],
            await alpha
                .Accounts.IgnoreQueryFilters(["Archived"])
                .OrderBy(row => row.Label)
                .Select(row => row.Label)
                .ToArrayAsync(Token)
        );
        Assert.Null(await alpha.Accounts.SingleOrDefaultAsync(row => row.Id == BetaRow, Token));
    }

    // The declaring type queries first here. EF runs a compiled query only for the context type
    // that compiled it and types derived from that, so it refuses the opposite order.
    [Fact]
    public async Task SharedModel_QueriedByTheDeclaringThenADerivedType_ReadsEachContextsWorkspace()
    {
        DbContextOptions options = ShareNewModel(await SeedAsync());
        await using var alpha = new GuidConsumerContext(options, Alpha);
        await using var beta = new GuidConsumerContext(options, Beta);
        await using var derivedBeta = new DerivedConsumerContext(options, Beta);
        await using var derivedAlpha = new DerivedConsumerContext(options, Alpha);
        Assert.Same(alpha.Model, derivedBeta.Model);
        Assert.Equal(["alpha"], await LabelsAsync(alpha));
        Assert.Equal(["beta"], await LabelsAsync(beta));
        Assert.Equal(["beta"], await LabelsAsync(derivedBeta));
        Assert.Equal(["alpha"], await LabelsAsync(derivedAlpha));
    }

    // Native UseModel can give the model to a context type that doesn't declare the workspace
    // the filter reads. No workspace applies to it, least of all the building context's. EF
    // compiles a query once per model for every context type, so the order of queries matters.
    [Fact]
    public async Task UnrelatedContextType_QueryingASharedModelFirst_IsRejectedByEfCore()
    {
        await using var unrelated = new UnrelatedContext(ShareNewModel(await SeedAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LabelsAsync(unrelated));
    }

    [Fact]
    public async Task UnrelatedContextType_QueryingASharedModelLast_IsRejectedByEfCore()
    {
        DbContextOptions options = ShareNewModel(await SeedAsync());
        await using var beta = new GuidConsumerContext(options, Beta);
        Assert.Equal(["beta"], await LabelsAsync(beta));
        await using var unrelated = new UnrelatedContext(options);
        await Assert.ThrowsAsync<InvalidCastException>(() => LabelsAsync(unrelated));
    }

    [Fact]
    public async Task SharedModel_AfterAnUnrelatedContextTypeQueriedIt_ReadsTheContextsWorkspace()
    {
        DbContextOptions options = ShareNewModel(await SeedAsync());
        await using (var unrelated = new UnrelatedContext(options))
            await Record.ExceptionAsync(() => LabelsAsync(unrelated));

        await using var beta = new GuidConsumerContext(options, Beta);
        Assert.Equal(["beta"], await LabelsAsync(beta));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedForeignId_WithForgedCurrentWorkspace_FailsNativeConcurrency(
        bool delete
    )
    {
        DbContextOptions options = await SeedAsync();
        await using (var alpha = new GuidConsumerContext(options, Alpha))
        {
            var forged = new AccountReference
            {
                Id = BetaRow,
                WorkspaceKey = Alpha,
                Label = "forged",
            };
            if (delete)
                alpha.Remove(forged);
            else
                alpha.Update(forged);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                alpha.SaveChangesAsync(Token)
            );
        }

        await using var beta = new GuidConsumerContext(options, Beta);
        Assert.Equal("beta", (await beta.Accounts.SingleAsync(Token)).Label);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedRow_OfTheSameWorkspace_IsUpdatedOrDeletedNatively(bool delete)
    {
        DbContextOptions options = await SeedAsync();
        await using (var alpha = new GuidConsumerContext(options, Alpha))
        {
            var detached = new AccountReference
            {
                Id = AlphaRow,
                WorkspaceKey = Alpha,
                Label = "changed",
            };
            if (delete)
                alpha.Remove(detached);
            else
                alpha.Update(detached);
            await alpha.SaveChangesAsync(Token);
        }

        await using var fresh = new GuidConsumerContext(options, Alpha);
        AccountReference? result = await fresh.Accounts.SingleOrDefaultAsync(
            row => row.Id == AlphaRow,
            Token
        );
        if (delete)
            Assert.Null(result);
        else
            Assert.Equal("changed", result!.Label);
    }

    [Fact]
    public async Task GlobalOnlySave_WithoutAWorkspace_IsSavedWithoutReadingTheWorkspaceKey()
    {
        DbContextOptions options = await SeedAsync();
        await using (var global = new GuidConsumerContext(options, null))
        {
            global.Lookups.Add(new GlobalLookup { Id = Guid.NewGuid(), Label = "global" });
            await global.SaveChangesAsync(Token);
            Assert.Equal(0, global.KeyReads);
        }

        await using var fresh = new GuidConsumerContext(options, null);
        Assert.Equal("global", (await fresh.Lookups.SingleAsync(Token)).Label);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            fresh.Accounts.ToArrayAsync(Token)
        );
    }

    private static Task<string[]> LabelsAsync(DbContext context) =>
        context.Set<AccountReference>().Select(row => row.Label).ToArrayAsync(Token);

    // A model of its own, built by a disposed context of the alpha workspace, so no other test
    // has compiled a query for it.
    private static DbContextOptions ShareNewModel(DbContextOptions options)
    {
        using var building = new GuidConsumerContext(
            new DbContextOptionsBuilder(options).EnableServiceProviderCaching(false).Options,
            Alpha
        );
        return new DbContextOptionsBuilder(options).UseModel(building.Model).Options;
    }

    private async Task<DbContextOptions> SeedAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        DbContextOptions options = provider.Use(new DbContextOptionsBuilder(), connection).Options;
        await using (var alpha = new GuidConsumerContext(options, Alpha))
        {
            await alpha.Database.EnsureCreatedAsync(Token);
            alpha.Accounts.AddRange(
                new AccountReference
                {
                    Id = AlphaRow,
                    WorkspaceKey = Alpha,
                    Label = "alpha",
                },
                new AccountReference
                {
                    Id = Guid.NewGuid(),
                    WorkspaceKey = Alpha,
                    Label = "archived-alpha",
                    Archived = true,
                }
            );
            await alpha.SaveChangesAsync(Token);
        }

        await using (var beta = new GuidConsumerContext(options, Beta))
        {
            beta.Accounts.Add(
                new AccountReference
                {
                    Id = BetaRow,
                    WorkspaceKey = Beta,
                    Label = "beta",
                }
            );
            await beta.SaveChangesAsync(Token);
        }

        return options;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class DerivedConsumerContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace);

    private sealed class UnrelatedContext(DbContextOptions options) : DbContext(options);
}
