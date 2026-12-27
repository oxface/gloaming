using Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// What the SQL Server mapping refuses, and the store admits.
public sealed class MappingRefusalTests
{
    // SQL Server makes such a table temporary, so a migration would leave no table. A schema's name
    // has no such meaning.
    [Fact]
    public void MappedTable_UnderATemporaryTableName_IsRejected()
    {
        Assert.All(["#results", "##results"], name =>
            Assert.Throws<ArgumentException>("table", () =>
                new ModelBuilder().ConfigureSqlServerCommandReceiptTable("app", name)
            )
        );
        new ModelBuilder().ConfigureSqlServerCommandReceiptTable("#app", "results#");
    }
}
