namespace Gloaming.Samples.Wholesale.Sales.Contracts;

// Each command owns its Sales transaction: Changed is committed, and any other result changed
// nothing. An equal receipted retry returns its original accepted result. Call without a current
// Sales transaction, and use a fresh operation scope after a rejected command.
public interface IDraftOrderCommands
{
    // Sales assigns the resource ID and code. OperationId is scoped to the admitted creator
    // and Organization; returning the original result requires a current Edit grant.
    Task<DraftOrderChangeResult> CreateNewAsync(
        CreateNewDraftOrder request,
        CancellationToken cancellationToken
    );

    Task<DraftOrderChangeResult> ChangeLinesAsync(
        ChangeDraftOrderLines request,
        CancellationToken cancellationToken
    );

    // Submission reserves the customer's allowance in the same transaction.
    Task<DraftOrderChangeResult> SubmitAsync(
        SubmitDraftOrder request,
        CancellationToken cancellationToken
    );
}
