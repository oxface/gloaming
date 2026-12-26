using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

public sealed class CoordinatedContext(
    DbContextOptions<CoordinatedContext> options,
    AdmittedPartition admitted
) : DbContext(options)
{
    public string Partition => admitted.Key ?? throw new NoPartitionAdmittedException();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAgentHistory("documents");
        modelBuilder.ConfigureAgentCheckpoints("documents");
        modelBuilder.ConfigureConversationTranscript("documents");
    }
}
