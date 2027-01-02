using Gloaming.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

// Owns each command's Sales transaction, save and commit, and turns what a save rejects into the
// Contract's results.
internal sealed class DraftOrderCommands(SalesDbContext database, DraftOrderStaging staging)
    : IDraftOrderCommands
{
    public Task<DraftOrderChangeResult> CreateNewAsync(
        CreateNewDraftOrder request,
        CancellationToken cancellationToken
    ) => SaveAsync(() => staging.CreateNewAsync(request, cancellationToken), cancellationToken);

    public Task<DraftOrderChangeResult> ChangeLinesAsync(
        ChangeDraftOrderLines request,
        CancellationToken cancellationToken
    ) => SaveAsync(() => staging.ChangeLinesAsync(request, cancellationToken), cancellationToken);

    public Task<DraftOrderChangeResult> SubmitAsync(
        SubmitDraftOrder request,
        CancellationToken cancellationToken
    ) => SaveAsync(() => staging.SubmitAsync(request, cancellationToken), cancellationToken);

    private async Task<DraftOrderChangeResult> SaveAsync(
        Func<Task<DraftOrderChangeResult>> stage,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        try
        {
            var result = await stage();
            if (result is not DraftOrderChangeResult.Changed)
                return result;

            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (DbUpdateConcurrencyException failure)
            when (!DatabaseFailures.IsSerializationFailureOrDeadlock(failure))
        {
            return new DraftOrderChangeResult.Conflict();
        }
        catch (CommandReceiptConflictException)
        {
            return new DraftOrderChangeResult.Conflict();
        }
        catch (OrderAllowanceExceededException failure)
        {
            return new DraftOrderChangeResult.LimitExceeded(failure.Ceiling, failure.Requested);
        }
        catch (OrderAllowanceUnavailableException failure)
        {
            return new DraftOrderChangeResult.AllowanceUnavailable(failure.Currency);
        }
    }
}
