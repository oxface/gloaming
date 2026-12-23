using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Samples.Wholesale.Sales.OrderAllowances;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.DraftOrders;

// Stages accepted rows with fixed identities. The caller owns the transaction, save and commit.
internal static class SalesStaging
{
    // Creates the draft and grants Edit to the scope's human actor, as the Sales command does.
    internal static void StageDraft(this IServiceProvider services, CreateDraftOrder request)
    {
        var database = services.GetRequiredService<SalesDbContext>();
        string organization = database.RequiredOrganizationKey;
        var draft = DraftOrderAggregate.Create(request);
        database.DraftOrders.Add(DraftOrderRow.Create(organization, draft));
        database.DraftOrderGrants.Add(
            new()
            {
                OrganizationKey = organization,
                OrderId = draft.Id,
                SubjectKind = ActorKind.Human,
                SubjectKey = services
                    .GetRequiredService<IActorContextAccessor>()
                    .Current.Actor.Id!.Value,
                Permission = Sales.Contracts.DraftOrderAction.Edit,
            }
        );
    }

    internal static void StageAllowance(
        this IServiceProvider services,
        Guid customerId,
        decimal ceiling
    )
    {
        var database = services.GetRequiredService<SalesDbContext>();
        database.OrderAllowances.Add(
            new OrderAllowanceRow
            {
                OrganizationKey = database.RequiredOrganizationKey,
                CustomerId = customerId,
                Currency = "EUR",
                Ceiling = ceiling,
                Reserved = 0,
                Version = 1,
            }
        );
    }
}
