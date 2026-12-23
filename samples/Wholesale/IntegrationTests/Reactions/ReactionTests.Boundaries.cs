using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: EventReactions with Tenancy ownership validation.
// Protects: the limits of reaction coverage and allowance ownership.
public sealed partial class ReactionTests
{
    [Fact]
    public async Task AnotherOrganizationCannotLoadTheProducerOrReserveItsAllowance()
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await using var scope = DomainEventComposition.CreateScope(provider, "wholesale-beta");
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.NotFound>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        Assert.False(await database.OrderAllowances.AnyAsync(Token));
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(provider, First, false, 0, 1);
    }
}
