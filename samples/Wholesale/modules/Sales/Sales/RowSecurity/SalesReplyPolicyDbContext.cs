using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity;

// The reservation-reply deployment's command-specific outbox policies are not tenant policies,
// so they are a hand-written migration with their own history, applied only by a deployment
// that selects them. The context maps no tables: the ordinary Sales migrations own the schema.
internal sealed class SalesReplyPolicyDbContext(DbContextOptions<SalesReplyPolicyDbContext> options)
    : DbContext(options)
{
    // Design-time tools never open this connection.
    internal const string DesignTimeConnection =
        "Host=localhost;Database=not_opened;Username=not_used;Password=not_used";

    internal static DbContextOptions<SalesReplyPolicyDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<SalesReplyPolicyDbContext>()
            .UseNpgsql(connection, postgres =>
                postgres.MigrationsHistoryTable("__EFReplyPolicyMigrationsHistory", "sales")
            )
            .Options;
}

internal sealed class SalesReplyPolicyDesignTimeFactory
    : IDesignTimeDbContextFactory<SalesReplyPolicyDbContext>
{
    public SalesReplyPolicyDbContext CreateDbContext(string[] args) =>
        new(SalesReplyPolicyDbContext.Options(SalesReplyPolicyDbContext.DesignTimeConnection));
}
