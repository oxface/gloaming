namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

internal sealed class OrderLimitExceededException(decimal limit, decimal requested)
    : Exception("The complete draft total exceeds its limit.")
{
    internal decimal Limit { get; } = limit;
    internal decimal Requested { get; } = requested;
}
