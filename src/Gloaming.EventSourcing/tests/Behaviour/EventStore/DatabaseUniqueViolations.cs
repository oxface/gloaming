using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The database's unique-violation rule, as a consumer on that database writes it.
public sealed class DatabaseUniqueViolations(TestDatabase provider) : IUniqueViolationClassifier
{
    public bool IsUniqueViolation(DbException exception) => provider.IsUniqueViolation(exception);
}
