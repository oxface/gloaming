namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

// Private accepted domain fact: neither an event-store record nor an integration contract.
internal sealed record DraftSubmitted(Guid OrderId, Guid CustomerId, long Version, Money Total);
