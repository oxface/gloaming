namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record SearchDraftOrders(
    string? CustomerNameContains = null,
    string? Currency = null,
    decimal? MinimumTotal = null,
    int Offset = 0,
    int Limit = 20
)
{
    // The bounds a search accepts; SearchAsync throws outside them.
    public bool IsValid =>
        Offset >= 0
        && Limit is >= 1 and <= 100
        && MinimumTotal is not < 0
        && (CustomerNameContains is null || !string.IsNullOrWhiteSpace(CustomerNameContains))
        && (Currency is null || !string.IsNullOrWhiteSpace(Currency));
}
