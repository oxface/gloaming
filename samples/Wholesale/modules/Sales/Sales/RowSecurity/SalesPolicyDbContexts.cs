using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity;

// Each optional Sales policy set has its own migration history, so only a deployment that selects
// it applies it. The contexts map no tables: the ordinary Sales migrations own the schema.
internal sealed class SalesHttpPolicyDbContext(DbContextOptions<SalesHttpPolicyDbContext> options)
    : DbContext(options)
{
    internal static DbContextOptions<SalesHttpPolicyDbContext> Options(string connection) =>
        SalesPolicyOptions.Create<SalesHttpPolicyDbContext>(
            connection,
            "__EFHttpPolicyMigrationsHistory"
        );
}

internal sealed class SalesReplyPolicyDbContext(DbContextOptions<SalesReplyPolicyDbContext> options)
    : DbContext(options)
{
    internal static DbContextOptions<SalesReplyPolicyDbContext> Options(string connection) =>
        SalesPolicyOptions.Create<SalesReplyPolicyDbContext>(
            connection,
            "__EFReplyPolicyMigrationsHistory"
        );
}

internal static class SalesPolicyOptions
{
    // Design-time tools never open this connection.
    internal const string DesignTimeConnection =
        "Host=localhost;Database=not_opened;Username=not_used;Password=***";

    internal static DbContextOptions<TContext> Create<TContext>(
        string connection,
        string historyTable
    )
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(connection, postgres =>
                postgres.MigrationsHistoryTable(historyTable, "sales")
            )
            .Options;
}

internal sealed class SalesHttpPolicyDesignTimeFactory
    : IDesignTimeDbContextFactory<SalesHttpPolicyDbContext>
{
    public SalesHttpPolicyDbContext CreateDbContext(string[] args) =>
        new(SalesHttpPolicyDbContext.Options(SalesPolicyOptions.DesignTimeConnection));
}

internal sealed class SalesReplyPolicyDesignTimeFactory
    : IDesignTimeDbContextFactory<SalesReplyPolicyDbContext>
{
    public SalesReplyPolicyDbContext CreateDbContext(string[] args) =>
        new(SalesReplyPolicyDbContext.Options(SalesPolicyOptions.DesignTimeConnection));
}
