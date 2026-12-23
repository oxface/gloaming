using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Stages accepted drafts with fixed identities on an owner context. The caller saves.
internal static class SalesStaging
{
    internal static Guid LineId { get; } = Guid.Parse("c1000000-0000-0000-0000-000000000001");

    // One line, for the Alpha customer and with a limit of 100.
    internal static CreateDraftOrder Draft(Guid id, decimal total, string currency = "EUR") =>
        new(
            id,
            SalesDemoSeed.AlphaCustomerId,
            id.ToString("N"),
            currency,
            100,
            [new(LineId, "DEMO-NOTEBOOK", 1, total)]
        );

    // Also grants Edit to the composition's human actor, as the Sales command does for its caller.
    internal static void StageDraft(this SalesDbContext database, CreateDraftOrder request)
    {
        string organization = database.RequiredOrganizationKey;
        var draft = DraftOrderAggregate.Create(request);
        database.DraftOrders.Add(DraftOrderRow.Create(organization, draft));
        database.DraftOrderGrants.Add(
            new()
            {
                OrganizationKey = organization,
                OrderId = draft.Id,
                SubjectKind = ActorKind.Human,
                SubjectKey = SalesComposition.Human,
                Permission = Sales.Contracts.DraftOrderAction.Edit,
            }
        );
    }
}
