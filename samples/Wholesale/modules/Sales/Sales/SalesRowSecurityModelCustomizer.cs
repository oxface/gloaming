using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Samples.Wholesale.Sales.OrderAllowances;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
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
        modelBuilder.Entity<CustomerRow>().HasRls();
        modelBuilder.Entity<AddressRow>().HasRls();
        modelBuilder.Entity<DraftOrderRow>().HasRls();
        modelBuilder.Entity<DraftOrderLineRow>().HasRls();
        modelBuilder.Entity<DraftOrderGrantRow>().HasRls();
        modelBuilder.Entity<OrderAllowanceRow>().HasRls();
        modelBuilder.Entity<AuditRecord>().HasRls();
        modelBuilder
            .Entity("Gloaming.CommandReceipt:sales.command_receipts")
            .HasRlsPolicy("ScopeKey");
    }
}
