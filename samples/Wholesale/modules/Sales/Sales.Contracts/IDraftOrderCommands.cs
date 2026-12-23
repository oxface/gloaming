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

// Reuse OperationId only for equal retries. Omission selects the original unreceipted command.
public sealed record SubmitDraftOrder(Guid Id, long ExpectedVersion, Guid? OperationId = null);

public sealed record CreateNewDraftOrder(
    Guid OperationId,
    Guid CustomerId,
    string Currency,
    decimal TotalLimit,
    IReadOnlyList<DraftOrderLine> Lines
);

public sealed record ChangeDraftOrderLines(
    Guid Id,
    long ExpectedVersion,
    IReadOnlyList<DraftOrderLineChange> Changes
);

public abstract record DraftOrderLineChange
{
    public sealed record Add(DraftOrderLine Line) : DraftOrderLineChange;

    public sealed record Change(Guid LineId, decimal Quantity, decimal UnitPrice)
        : DraftOrderLineChange;

    public sealed record Remove(Guid LineId) : DraftOrderLineChange;
}

public abstract record DraftOrderChangeResult
{
    public sealed record Changed(DraftOrder Proposed) : DraftOrderChangeResult;

    public sealed record NotFound : DraftOrderChangeResult;

    public sealed record Conflict : DraftOrderChangeResult;

    public sealed record AlreadySubmitted : DraftOrderChangeResult;

    public sealed record CustomerNotFound : DraftOrderChangeResult;

    public sealed record UnknownSku(string Sku) : DraftOrderChangeResult;

    // The requested draft or line changes break a draft rule, such as a quantity of zero or a
    // change to a line the draft does not have. Nothing was staged.
    public sealed record Invalid : DraftOrderChangeResult;

    public sealed record LimitExceeded(decimal Limit, decimal Requested) : DraftOrderChangeResult;

    // A submitted draft's customer has no order allowance in the draft currency.
    public sealed record AllowanceUnavailable(string Currency) : DraftOrderChangeResult;

    // Sample validation policy, rejected before any draft, line or receipt change is staged.
    public sealed record LineLimitExceeded(int Maximum, int Requested) : DraftOrderChangeResult;
}
