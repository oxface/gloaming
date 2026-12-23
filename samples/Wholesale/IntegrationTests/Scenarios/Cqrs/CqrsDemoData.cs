using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.Cqrs;

public static class CqrsDemoData
{
    public static Guid LineId { get; } = Guid.Parse("c1000000-0000-0000-0000-000000000001");

    internal static CreateDraftOrder Draft(Guid id, decimal total, string currency = "EUR") =>
        new(
            id,
            SalesDemoSeed.AlphaCustomerId,
            id.ToString("N"),
            currency,
            100,
            [new(LineId, "DEMO-NOTEBOOK", 1, total)]
        );
}
