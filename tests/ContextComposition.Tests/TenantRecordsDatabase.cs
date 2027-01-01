using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// Every table of Gloaming that an application saves through EF and keeps apart by a policy alone.
internal sealed class TenantRecordsDatabase(DbContextOptions<TenantRecordsDatabase> options)
    : DbContext(options)
{
    internal const string Schema = "records";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("app.tenant_key");
        modelBuilder.ConfigureAudit(Schema).HasRlsPolicy(nameof(AuditRecord.TenantKey));
        modelBuilder
            .ConfigureAgentHistory(Schema)
            .HasRlsPolicy(nameof(AgentHistorySnapshot.PartitionKey));
        modelBuilder
            .ConfigureAgentCheckpoints(Schema)
            .HasRlsPolicy(nameof(AgentCheckpoint.PartitionKey));
        modelBuilder
            .ConfigureConversationTranscript(Schema)
            .HasRlsPolicy(nameof(ConversationEntry.PartitionKey));
        modelBuilder
            .ConfigureConversationHeads(Schema)
            .HasRlsPolicy(nameof(ConversationHead.PartitionKey));
    }
}
