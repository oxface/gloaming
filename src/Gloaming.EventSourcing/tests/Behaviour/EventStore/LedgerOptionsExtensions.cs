using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public static class LedgerOptionsExtensions
{
    // Selects the database and records its harness for the ledger model's JSON mapping.
    public static DbContextOptionsBuilder UseLedger(
        this DbContextOptionsBuilder options,
        TestDatabase provider,
        string connection
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);

        provider.Use(options, connection);
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
            new LedgerOptions(provider)
        );
        return options;
    }

    public static DbContextOptionsBuilder<LedgerDatabase> UseLedger(
        this DbContextOptionsBuilder<LedgerDatabase> options,
        TestDatabase provider,
        string connection
    )
    {
        UseLedger((DbContextOptionsBuilder)options, provider, connection);
        return options;
    }
}
