namespace Gloaming.Samples.Wholesale.Sales;

// The required allowance reaction found no allowance in the draft currency. It fails closed;
// roll back and dispose the operation scope.
internal sealed class OrderAllowanceUnavailableException(Guid customerId, string currency)
    : InvalidOperationException("The customer has no order allowance in the draft currency.")
{
    public Guid CustomerId { get; } = customerId;
    public string Currency { get; } = currency;
}
