namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

internal sealed class DraftLineLimitExceededException(int maximum, int requested)
    : Exception("A draft cannot contain more than its maximum number of lines.")
{
    internal int Maximum { get; } = maximum;
    internal int Requested { get; } = requested;
}
