using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Samples.Wholesale.Sales.OrderAllowances;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Samples.Wholesale.Sales;

// A finite consumer composition. EF caches this model separately from ordinary Sales options;
// this singleton captures no tenant or scoped service. Existing mappings/filters stay intact.
internal sealed class SalesRowSecurityModelCustomizer(ModelCustomizerDependencies dependencies)
    : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder.HasRlsSetting(SalesRowSecurityPolicies.TenantSetting);
        modelBuilder.Entity<CustomerRow>().WithRls();
        modelBuilder.Entity<AddressRow>().WithRls();
        modelBuilder.Entity<DraftOrderRow>().WithRls();
        modelBuilder.Entity<DraftOrderLineRow>().WithRls();
        modelBuilder.Entity<DraftOrderGrantRow>().WithRls();
        modelBuilder.Entity<OrderAllowanceRow>().WithRls();
        modelBuilder.Entity<AuditRecord>().WithRls();
        modelBuilder.Entity<CommandReceiptRecord>().WithRls();
    }
}
