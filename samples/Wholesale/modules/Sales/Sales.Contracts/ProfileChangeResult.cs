namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public abstract record ProfileChangeResult
{
    public sealed record Updated(CustomerProfile Profile) : ProfileChangeResult;

    public sealed record NotFound : ProfileChangeResult;

    public sealed record Conflict : ProfileChangeResult;
}
