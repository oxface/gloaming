using Gloaming.Samples.Wholesale.IntegrationTests.Api;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

internal static class CommandReceiptProcess
{
    internal static async Task RunAsync(ApiHostLogins logins, bool commit, CancellationToken token)
    {
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        var result = await scope
            .ServiceProvider.GetRequiredService<DraftOrderStaging>()
            .SubmitAsync(
                new(
                    ReactionTests.First,
                    1,
                    Guid.Parse(
                        Environment.GetEnvironmentVariable("WHOLESALE_RECEIPT_OPERATION_ID")!
                    )
                ),
                token
            );
        if (result is not DraftOrderChangeResult.Changed)
            throw new InvalidOperationException(
                "The crash proof must reach an accepted submission."
            );

        await database.SaveChangesAsync(token);
        if (commit)
            await transaction.CommitAsync(token);

        Console.WriteLine("receipt-cut-ready");
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}
