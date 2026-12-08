namespace Gloaming.Samples.Wholesale.Sales.Contracts;

// New Changed results are proposals; an equal receipted retry returns its original accepted result.
// The caller owns the native Sales transaction, save and commit.
public interface IDraftOrderCommands
{
    // Trusted native callers only: the caller selects the resource ID and code.
    // Do not expose this method through an endpoint that accepts untrusted input.
    Task<DraftOrderChangeResult> CreateAsync(
        CreateDraftOrder request,
        CancellationToken cancellationToken
    );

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

    // Required allowance handling occurs at save; Changed remains an uncommitted proposal.
    Task<DraftOrderChangeResult> SubmitAsync(
        SubmitDraftOrder request,
        CancellationToken cancellationToken
    );
}

// Reuse OperationId only for equal retries. Omission selects the original unreceipted command.
public sealed record SubmitDraftOrder(Guid Id, long ExpectedVersion, Guid? OperationId = null);

public sealed record CreateDraftOrder(
    Guid Id,
    Guid CustomerId,
    string Code,
    string Currency,
    decimal TotalLimit,
    IReadOnlyList<DraftOrderLine> Lines
);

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

    public sealed record LimitExceeded(decimal Limit, decimal Requested) : DraftOrderChangeResult;

    // A submitted draft's customer has no order allowance in the draft currency.
    public sealed record AllowanceUnavailable(string Currency) : DraftOrderChangeResult;

    // Sample validation policy, rejected before any draft, line or receipt change is staged.
    public sealed record LineLimitExceeded(int Maximum, int Requested) : DraftOrderChangeResult;
}
