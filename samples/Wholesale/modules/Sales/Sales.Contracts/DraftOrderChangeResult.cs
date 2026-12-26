namespace Gloaming.Samples.Wholesale.Sales.Contracts;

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
