namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public sealed record DraftOrderLineEdit(Guid LineId, decimal Quantity, decimal UnitPrice);
