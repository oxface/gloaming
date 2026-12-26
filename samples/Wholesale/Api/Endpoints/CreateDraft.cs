using System.Text.Json.Serialization;
using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Api.Endpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreateDraft(
    Guid OperationId,
    Guid CustomerId,
    string Currency,
    decimal TotalLimit,
    DraftOrderLine[] Lines
);
