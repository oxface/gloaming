using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore.SqlServer;

namespace Gloaming.EventSourcing.Tests;

// The errors that SQL Server itself raises are classified in its own suite.
public sealed class SqlServerUniqueViolationsTests
{
    [Fact]
    public void Exception_OfAnotherDriver_IsNotAUniqueViolation() =>
        Assert.False(new SqlServerUniqueViolations().IsUniqueViolation(new OtherDriverException()));

    private sealed class OtherDriverException() : DbException("duplicate key");
}
