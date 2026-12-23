using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.TestSupport;

// A context that EF can pool: its options are its only constructor parameter.
public sealed class PooledContext(DbContextOptions<PooledContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAgentHistory("documents");
        modelBuilder.ConfigureAgentCheckpoints("documents");
        modelBuilder.ConfigureConversationTranscript("documents");
    }
}
