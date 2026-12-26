using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public sealed record DraftLinesEdit(
    long ExpectedVersion,
    DraftOrderLine[] Add,
    DraftOrderLineEdit[] Change,
    Guid[] Remove
);
