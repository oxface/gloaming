using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore.SqlServer;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The unique-violation rule that an application passes on each database: on SQL Server the shipped
// one, elsewhere one of its own.
public sealed class DatabaseUniqueViolations(TestDatabase provider) : IUniqueViolationClassifier
{
    private static readonly SqlServerUniqueViolations SqlServer = new();

    public bool IsUniqueViolation(DbException exception) =>
        provider.Provider == DatabaseProvider.SqlServer
            ? SqlServer.IsUniqueViolation(exception)
            : provider.IsUniqueViolation(exception);
}
