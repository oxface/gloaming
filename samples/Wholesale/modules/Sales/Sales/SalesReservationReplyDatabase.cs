using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Sales;

public static class SalesReservationReplyDatabase
{
    /// <summary>Selects the finite reservation-reply model; roles/policies and admitted scopes remain host-owned.</summary>
    public static IServiceCollection AddSalesReservationReplyDatabase(
        this IServiceCollection services,
        string connection
    ) =>
        SalesDatabase.AddRowSecurity<ReservationReplyRowSecurityModelCustomizer>(
            services,
            connection
        );
}

internal sealed class ReservationReplyRowSecurityModelCustomizer(
    ModelCustomizerDependencies dependencies
) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder
            .Entity<WorkflowInstanceRecord>()
            .HasTenantOwnership(
                row => row.TenantKey!,
                (SalesDbContext)context,
                sales => sales.RequiredOrganizationKey,
                "OrganizationScope"
            )
            .WithRls();
        // The inbox is not in the Sales model. The reply lane maps its tenant column read-only
        // here so the tenant policy is deployed and verified with the others.
        var inbox = modelBuilder.Entity<ReplyInboxTenantRow>();
        inbox.ToTable(SalesDbContext.Inbox.Name, SalesDbContext.Inbox.Schema, table =>
            table.ExcludeFromMigrations()
        );
        inbox.HasKey(r => new
        {
            r.SubscriptionKey,
            r.ProducerKey,
            r.MessageId,
        });
        inbox.Property(r => r.SubscriptionKey).HasColumnName("subscription_key");
        inbox.Property(r => r.ProducerKey).HasColumnName("producer_key");
        inbox.Property(r => r.MessageId).HasColumnName("message_id");
        inbox.Property(r => r.TenantKey).HasColumnName("tenant_key");
        inbox.WithRlsPolicy(nameof(ReplyInboxTenantRow.TenantKey));
        modelBuilder.HasRlsSetting(SalesRowSecurityPolicies.TenantSetting);
    }
}

// The tenant column of the Sales inbox, mapped only so row security can select its table. Nothing
// reads or writes it through EF.
internal sealed class ReplyInboxTenantRow
{
    public string SubscriptionKey { get; private set; } = null!;
    public string ProducerKey { get; private set; } = null!;
    public Guid MessageId { get; private set; }
    public string TenantKey { get; private set; } = null!;
}
